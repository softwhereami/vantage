using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private sealed record SavedWidget(Guid Id, string? Manifest, bool Hidden, bool IsManual);
    internal sealed record PendingWidget(Guid Id, SessionActionWidget Widget, bool IsManual)
    {
        public string ReviewLabel => Widget.Kind == "question" ? "Draft answer…" : "Review…";
        public string Category => WidgetKindLabel(Widget.Kind).ToUpperInvariant();
        public string Summary => Widget.Paths.Count > 0 ? string.Join(" · ", Widget.Paths)
            : Widget.Choices.Count > 0 ? string.Join(" · ", Widget.Choices)
            : !string.IsNullOrWhiteSpace(Widget.Text) ? Widget.Text : Widget.Target.Length > 0 ? Widget.Target : "Open for review";
        public string Label => $"{(IsManual ? "Your widget" : "Codex proposal")} · {WidgetDetails(Widget)}";
    }

    private static readonly LocalTaskPlanStore WidgetPlanStore =
        new(Path.Combine(CodexPaths.AppData, "task-plans.json"));
    private readonly Dictionary<Guid, SavedWidget> _widgetChanges = [];
    private readonly HashSet<Guid> _reviewingWidgets = [];
    private IReadOnlyList<PendingWidget> _renderedWidgets = [];
    private string? _widgetChat;
    private bool _widgetsHidden;

    private void RefreshSessionWidgets()
    {
        var chat = _viewModel.SelectedSession?.Id;
        if (_widgetChat != chat)
        {
            SessionWidgetButtons.ItemsSource = null;
            SessionWidgetScroll.ScrollToHorizontalOffset(0);
            _renderedWidgets = [];
            _conversation.SetInlineWidgets([]);
            _widgetChanges.Clear();
            PinnedWidgets.Children.Clear();
            _widgetChat = chat;
            UpdateWidgetStripVisibility();
            if (chat is not null) LoadSavedWidgets(chat);
        }
        if (chat is null) return;
        if (PinnedWidgets.Children.Count == 0) DrawPinnedWidgets();

        var pending = _widgetChanges.Values.Reverse().Where(saved => !saved.Hidden)
            .Select(saved => DecodeSavedWidget(saved)).OfType<PendingWidget>().ToList();
        var existing = pending.Select(item => item.Id).ToHashSet();
        var sources = new Dictionary<Guid,(string Thread,string Event)>();
        foreach (var entry in _viewModel.ChatEvents.Reverse().Where(entry => entry.Kind == "AgentMessage"
                     && _viewModel.IsThreadInSelectedChat(entry.SessionId)).Take(40))
        {
            foreach (var (index, proposal) in SessionActionWidget.ParseMessage(entry.Detail))
            {
                var id = WidgetId(chat, entry.Id, index);
                sources[id] = (entry.SessionId,entry.Id);
                if (!existing.Add(id)) continue;
                if (_widgetChanges.TryGetValue(id, out var saved))
                {
                    if (!saved.Hidden && DecodeSavedWidget(saved) is { } edited) pending.Add(edited);
                }
                else pending.Add(new(id, proposal, IsManual: false));
            }
        }

        if (pending.Count == _renderedWidgets.Count &&
            pending.Zip(_renderedWidgets).All(pair => SameWidget(pair.First, pair.Second))) return;
        _renderedWidgets = pending;
        _conversation.SetInlineWidgets(pending.Where(x => sources.ContainsKey(x.Id))
            .GroupBy(x => sources[x.Id]).ToDictionary(g => g.Key, g => g.ToArray()));
        SessionWidgetButtons.ItemsSource = pending;
        DrawPinnedWidgets();
        UpdateWidgetStripVisibility();
    }

    private static bool SameWidget(PendingWidget left, PendingWidget right)
    {
        var a = left.Widget;
        var b = right.Widget;
        return left.Id == right.Id && left.IsManual == right.IsManual &&
            a.Kind == b.Kind && a.Title == b.Title && a.Target == b.Target && a.Text == b.Text && a.Policy == b.Policy &&
            a.Choices.SequenceEqual(b.Choices) && a.Paths.SequenceEqual(b.Paths);
    }

    private void UpdateWidgetStripVisibility()
    {
        var count = _renderedWidgets.Count;
        ToggleSessionWidgetsButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToggleSessionWidgetsButton.Content = _widgetsHidden ? $"Widgets ({count})" : "Hide widgets";
        ToggleSessionWidgetsButton.ToolTip = _widgetsHidden ? "Show session widgets" : "Hide session widgets";
        SessionWidgetsHost.Visibility = SessionWidgetScroll.Visibility = count > 0 && !_widgetsHidden ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleSessionWidgets_Click(object sender, RoutedEventArgs e)
    {
        _widgetsHidden = !_widgetsHidden;
        _conversation.ShowInlineWidgets(!_widgetsHidden);
        UpdateWidgetStripVisibility();
    }

    private void SessionWidgetScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (SessionWidgetScroll.ScrollableWidth <= 0) return;
        SessionWidgetScroll.ScrollToHorizontalOffset(SessionWidgetScroll.HorizontalOffset - e.Delta * 0.75);
        e.Handled = true;
    }

    private void AddSessionWidget_Click(object sender, RoutedEventArgs e)
    {
        if (_widgetChat is { } chat && _viewModel.SelectedSession?.Id == chat) EditSessionWidget(chat, null);
    }

    private async void ReviewSessionWidget_Click(object sender, RoutedEventArgs e)
    {
        if (_widgetChat is { } chat && ActiveWidget(sender) is { } widget) await ReviewSessionWidgetAsync(chat, widget);
    }

    private void EditSessionWidget_Click(object sender, RoutedEventArgs e)
    {
        if (_widgetChat is { } chat && ActiveWidget(sender) is { } widget)
            EditSessionWidget(chat, widget);
    }

    private void RemoveSessionWidget_Click(object sender, RoutedEventArgs e)
    {
        if (_widgetChat is { } chat && ActiveWidget(sender) is { } widget) HideSessionWidget(chat, widget);
    }

    private PendingWidget? ActiveWidget(object sender) =>
        _widgetChat == _viewModel.SelectedSession?.Id &&
        sender is FrameworkElement { DataContext: PendingWidget candidate } &&
        _renderedWidgets.Any(widget => ReferenceEquals(widget, candidate)) ? candidate : null;

    private async Task ReviewSessionWidgetAsync(string chat, PendingWidget pending)
    {
        if (_viewModel.SelectedSession?.Id != chat || !_reviewingWidgets.Add(pending.Id)) return;
        var widget = pending.Widget;
        var savedBeforeReview = _widgetChanges.GetValueOrDefault(pending.Id);
        try
        {
            bool Confirm(string details, string action) =>
                ConfirmSessionWidget(WidgetKindLabel(widget.Kind), details, action) &&
                _viewModel.SelectedSession?.Id == chat;

            List<LocalPlanItem>? updatedPlan = null;
            switch (widget.Kind)
            {
                case "question":
                    if (ShowWidgetQuestion(widget) is not { } answer || _viewModel.SelectedSession?.Id != chat) return;
                    var reply = $"Answer to “{widget.Title}”\n{answer}";
                    _viewModel.PromptText = string.IsNullOrWhiteSpace(_viewModel.PromptText)
                        ? reply : _viewModel.PromptText.TrimEnd() + "\n\n" + reply;
                    PromptField.Focus();
                    PromptField.CaretIndex = PromptField.Text.Length;
                    break;
                case "create-goal":
                    if (!Confirm($"Add “{widget.Title}” as a goal in this chat?", "Add goal")) return;
                    updatedPlan = WidgetPlanStore.CreateItem(chat, pending.Id, widget.Title, null);
                    break;
                case "create-task":
                    var parent = FindWidgetPlanItem(chat, widget.Target, goalOnly: true);
                    if (!Confirm($"Add “{widget.Title}” to goal “{parent.Title}” in this chat?", "Add task")) return;
                    updatedPlan = WidgetPlanStore.CreateItem(chat, pending.Id, widget.Title, parent.Id);
                    break;
                case "complete-item":
                    var item = FindWidgetPlanItem(chat, widget.Target, goalOnly: false);
                    var completed = widget.Policy == "completed";
                    var itemDescription = $"{item.Kind.ToLowerInvariant()} “{item.Title}”";
                    var completionPrompt = completed ? $"Mark {itemDescription} complete in this chat?"
                        : $"Reopen {itemDescription} in this chat?";
                    if (!Confirm(completionPrompt, completed ? "Mark complete" : "Reopen item")) return;
                    updatedPlan = WidgetPlanStore.SetCompleted(chat, item.Id, completed);
                    break;
                case "skill-policy":
                    if (_viewModel.ProjectDirectory is not { } directory)
                        throw new InvalidOperationException("Open a project folder before changing skill policy.");
                    var catalog = await _viewModel.LoadSessionResourcesAsync(chat, directory);
                    if (_viewModel.SelectedSession?.Id != chat || _viewModel.ProjectDirectory != directory ||
                        _widgetChanges.GetValueOrDefault(pending.Id) != savedBeforeReview) return;
                    var skill = catalog.Resources.SingleOrDefault(resource => resource.Kind == "skill" && resource.Id == widget.Target)
                        ?? throw new InvalidOperationException("The requested skill is unavailable in the current catalog.");
                    var policy = widget.Policy switch
                    {
                        "once" => ResourcePolicy.Once,
                        "always" => ResourcePolicy.Always,
                        "when-needed" => ResourcePolicy.WhenNeeded,
                        "off" => ResourcePolicy.Off,
                        _ => throw new InvalidOperationException("Unknown skill policy.")
                    };
                    var label = policy == ResourcePolicy.WhenNeeded ? "When needed" : PolicyLabel(policy);
                    if (!Confirm($"Set skill “{skill.Name}” to “{label}” in this chat?\n\n{skill.Id}", "Save skill policy")
                        || _viewModel.ProjectDirectory != directory || !_viewModel.SetChatResourcePolicy(chat, skill, policy)) return;
                    BindSessionResources();
                    _viewModel.ReportStatus($"{skill.Name} · {label}");
                    break;
                default:
                    if (!Confirm(WidgetDetails(widget), WidgetKindLabel(widget.Kind)) || !await ApplySessionWidgetActionAsync(widget)) return;
                    break;
            }

            if (updatedPlan is not null)
            {
                InitializePlan();
                if (ModuleContent(PlanTab) is PlanPane plan) plan.RefreshPlan(chat, updatedPlan);
                _viewModel.ReportStatus("Chat plan updated.");
            }
            if (widget.Kind is "question" or "create-goal" or "create-task" or "complete-item" or "skill-policy" or "checkpoint")
                HideSessionWidget(chat, pending);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                      or InvalidOperationException or JsonException)
        {
            _viewModel.ReportStatus($"Widget could not be applied. {error.Message}");
        }
        finally { _reviewingWidgets.Remove(pending.Id); }
    }

    private static LocalPlanItem FindWidgetPlanItem(string chat, string target, bool goalOnly)
    {
        var items = WidgetPlanStore.Load(chat).Where(item => !goalOnly || item.Kind == "Goal");
        var matches = (Guid.TryParse(target, out var id)
            ? items.Where(item => item.Id == id)
            : items.Where(item => item.Title.Equals(target, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : throw new InvalidOperationException(matches.Length == 0
            ? "The requested item is unavailable in the chat plan."
            : "Multiple items share that title. Edit the widget to use the item's ID or give it a unique title.");
    }

    private static string WidgetDetails(SessionActionWidget widget) =>
        string.Join("\n\n", new[] { widget.Title, widget.Target, widget.Text,
            string.Join("\n", widget.Choices), string.Join("\n", widget.Paths) }.Where(part => part.Length > 0));

    private static string WidgetKindLabel(string kind) => kind switch
    {
        "create-goal" => "Add goal",
        "create-task" => "Add task",
        "complete-item" => "Change item completion",
        "skill-policy" => "Set skill policy",
        "question" => "Question",
        "check-files" => "Check files",
        "open-files" => "Open files",
        "artifact-locations" => "Find artifacts",
        "checkpoint" => "Review checkpoint",
        "measurement" => "Save measurement",
        "test-reference" => "View recorded test",
        "review-filter" => "Filter review",
        "checklist" => "Review checklist",
        "reproduction" => "Review test reproduction",
        _ => "Review widget"
    };

    private void HideSessionWidget(string chat, PendingWidget pending)
    {
        if (_viewModel.SelectedSession?.Id != chat) return;
        SaveWidgetChanges(chat, new(pending.Id, null, Hidden: true, pending.IsManual));
    }

    private static PendingWidget? DecodeSavedWidget(SavedWidget saved) =>
        saved.Manifest is not null && SessionActionWidget.TryParse(saved.Manifest, out var widget)
            ? new(saved.Id, widget!, saved.IsManual) : null;

    private static Guid WidgetId(string chat, string activity, int index) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{chat}\n{activity}\n{index}")).AsSpan(0, 16));

    private static string WidgetChangesPath(string chat) =>
        Path.Combine(CodexPaths.AppData, "widgets", WidgetId(chat, "", 0).ToString("N") + ".json");

    private void LoadSavedWidgets(string chat)
    {
        try
        {
            var path = WidgetChangesPath(chat);
            if (!File.Exists(path) || new FileInfo(path).Length > 4_000_000) return;
            foreach (var entry in (JsonSerializer.Deserialize<SavedWidget[]>(File.ReadAllText(path)) ?? []).TakeLast(300))
                if (entry is not null) _widgetChanges[entry.Id] = entry;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { _viewModel.ReportStatus($"Could not read saved widgets. {error.Message}"); }
    }

    private void SaveWidgetChanges(string chat, SavedWidget change)
    {
        _widgetChanges.Remove(change.Id);
        _widgetChanges.Add(change.Id, change);
        while (_widgetChanges.Count > 300) _widgetChanges.Remove(_widgetChanges.Keys.First());
        var path = WidgetChangesPath(chat);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(_widgetChanges.Values));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _viewModel.ReportStatus($"Could not save the widget change. {error.Message}"); }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        RefreshSessionWidgets();
    }
}
