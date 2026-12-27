using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

internal sealed class VaultMergeReviewWindow : Window
{
    private const int MaxBatchQuestions = 16;
    private sealed record Option(VaultMergeChoice Choice, string Label);
    private static readonly Option[] Options =
    [
        new(VaultMergeChoice.KeepLocal, "Keep local"),
        new(VaultMergeChoice.UseImported, "Use imported")
    ];

    private readonly Func<IReadOnlyList<VaultMergeQuestion>, CancellationToken, Task<IReadOnlyDictionary<string, VaultMergeChoice>>>? recommend;
    private readonly VaultMergePlan plan;
    private readonly Dictionary<string, VaultMergeChoice> choices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ListBoxItem> conflictRows = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource reviewLifetime = new();
    private readonly ListBox conflicts = new();
    private readonly ComboBox resolution = new()
    {
        ItemsSource = Options, DisplayMemberPath = nameof(Option.Label), Width = 146, Margin = new Thickness(0, 0, 6, 6)
    };
    private readonly Button chooseOne = new() { Content = "Agent choose this", Margin = new Thickness(0, 0, 6, 6) };
    private readonly Button chooseAll = new()
    {
        Content = "Agent choose all", Margin = new Thickness(0, 0, 6, 0),
        ToolTip = "Uses one low-cost agent call per batch of up to 16 unresolved text conflicts."
    };
    private readonly Button keepRemaining = new() { Content = "Keep remaining local", Margin = new Thickness(0, 0, 6, 6) };
    private readonly Button importRemaining = new() { Content = "Use remaining imported", Margin = new Thickness(0, 0, 6, 6) };
    private readonly Button apply = new() { Content = "Apply merge", IsDefault = true, Margin = new Thickness(6, 0, 0, 0) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock reason = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 7) };
    private readonly TextBlock localPath = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) };
    private readonly TextBlock importedPath = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) };
    private readonly TextBox localText = PreviewBox("Local conflict preview");
    private readonly TextBox importedText = PreviewBox("Imported conflict preview");
    private bool changingSelection;
    private bool asking;

    public IReadOnlyDictionary<string, VaultMergeChoice> Choices => choices;

    public VaultMergeReviewWindow(Window owner, VaultMergePlan plan,
        Func<IReadOnlyList<VaultMergeQuestion>, CancellationToken, Task<IReadOnlyDictionary<string, VaultMergeChoice>>>? recommend)
    {
        this.plan = plan;
        this.recommend = recommend;
        Owner = owner;
        Title = "Review Vault merge";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 960;
        Height = 630;
        MinWidth = 640;
        MinHeight = 410;
        ShowInTaskbar = false;
        var layout = new DockPanel { Margin = new Thickness(14, 9, 14, 14) };
        WorkbenchDialogChrome.SetContent(this, layout);
        var headings = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        headings.Children.Add(new TextBlock
        {
            Text = $"{plan.Additions.Count(addition => !addition.IsBranch)} new files · " +
                $"{plan.Additions.Count(addition => addition.IsBranch)} new branches · {plan.Identical} already present",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        });
        headings.Children.Add(new TextBlock
        {
            Text = "Imported managed notes need local promotion before they are treated as curated.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.FindResource("Muted"),
            Margin = new Thickness(0, 4, 0, 0)
        });
        DockPanel.SetDock(headings, Dock.Top);
        layout.Children.Add(headings);

        var footer = new DockPanel { Margin = new Thickness(0, 9, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(chooseAll);
        buttons.Children.Add(apply);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        footer.Children.Add(status);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        var tabs = new TabControl();
        if (plan.Conflicts.Count > 0)
            tabs.Items.Add(new TabItem { Header = $"Conflicts ({plan.Conflicts.Count})", Content = BuildConflicts() });
        var proposed = new ListBox
        {
            ItemsSource = plan.Additions.Select(item =>
            {
                if (item.IsBranch) return $"Branch · {item.DestinationPath}";
                return item.ImportedPath == item.DestinationPath ? item.DestinationPath
                    : $"{item.ImportedPath} → {item.DestinationPath}";
            }).ToArray()
        };
        var additions = (UIElement)proposed;
        if (plan.Additions.Count == 0)
            additions = new TextBlock { Text = "No new branches or files.", Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
        tabs.Items.Add(new TabItem { Header = $"Additions ({plan.Additions.Count})", Content = additions });
        tabs.SelectedIndex = 0;
        layout.Children.Add(tabs);

        chooseOne.Click += async (_, _) =>
        {
            if (Current?.Question is { } question) await Ask([question]);
        };
        chooseAll.Click += async (_, _) =>
            await Ask(plan.Conflicts.Where(item => item.Question is not null && !choices.ContainsKey(item.Id))
                .Select(item => item.Question!).ToArray());
        keepRemaining.Click += (_, _) => ResolveRemaining(VaultMergeChoice.KeepLocal);
        importRemaining.Click += (_, _) => ResolveRemaining(VaultMergeChoice.UseImported);
        apply.Click += (_, _) => DialogResult = true;
        Closed += (_, _) =>
        {
            reviewLifetime.Cancel();
            reviewLifetime.Dispose();
        };
        chooseAll.Visibility = VisibilityForAgent();
        if (plan.Conflicts.Count > 0) conflicts.SelectedIndex = 0;
        UpdateActions();
    }

    private VaultMergeConflict? Current => (conflicts.SelectedItem as ListBoxItem)?.Tag as VaultMergeConflict;

    private Grid BuildConflicts()
    {
        var layout = new Grid { Margin = new Thickness(4) };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AutomationProperties.SetName(conflicts, "Vault conflicts");
        conflicts.Margin = new Thickness(0, 0, 8, 0);
        foreach (var conflict in plan.Conflicts)
        {
            var row = new ListBoxItem { Tag = conflict, ToolTip = conflict.ImportedPath };
            conflictRows.Add(conflict.Id, row);
            SetRowLabel(conflict);
            conflicts.Items.Add(row);
        }
        conflicts.SelectionChanged += (_, _) => ShowConflict();
        layout.Children.Add(conflicts);

        var right = new DockPanel();
        Grid.SetColumn(right, 1);
        layout.Children.Add(right);
        var header = new StackPanel();
        header.Children.Add(reason);
        var actions = new WrapPanel();
        AutomationProperties.SetName(resolution, "Conflict resolution");
        resolution.SelectionChanged += (_, _) =>
        {
            if (!changingSelection && Current is { } conflict && resolution.SelectedItem is Option option)
            {
                choices[conflict.Id] = option.Choice;
                SetRowLabel(conflict);
                UpdateActions();
            }
        };
        var label = new Label { Content = "_Resolution", Target = resolution, Padding = new Thickness(0, 5, 5, 0) };
        actions.Children.Add(label);
        actions.Children.Add(resolution);
        actions.Children.Add(chooseOne);
        actions.Children.Add(keepRemaining);
        actions.Children.Add(importRemaining);
        chooseOne.Visibility = VisibilityForAgent();
        header.Children.Add(actions);
        DockPanel.SetDock(header, Dock.Top);
        right.Children.Add(header);

        var panes = new Grid();
        panes.ColumnDefinitions.Add(new ColumnDefinition());
        panes.ColumnDefinitions.Add(new ColumnDefinition());
        panes.Children.Add(Preview("Local", localPath, localText));
        var incoming = Preview("Imported", importedPath, importedText);
        incoming.Margin = new Thickness(7, 0, 0, 0);
        Grid.SetColumn(incoming, 1);
        panes.Children.Add(incoming);
        right.Children.Add(panes);
        return layout;
    }

    private static DockPanel Preview(string side, TextBlock path, TextBox text)
    {
        var block = new DockPanel();
        var title = new StackPanel();
        title.Children.Add(new TextBlock { Text = side, FontWeight = FontWeights.SemiBold });
        title.Children.Add(path);
        DockPanel.SetDock(title, Dock.Top);
        block.Children.Add(title);
        block.Children.Add(text);
        return block;
    }

    private void ShowConflict()
    {
        if (Current is not { } conflict) return;
        reason.Text = conflict.SameTopic ? "Managed notes with the same title in this branch." : "Different contents at the same destination.";
        localPath.Text = FileHeading(conflict.LocalPath, conflict.LocalTitle);
        importedPath.Text = FileHeading(conflict.ImportedPath, conflict.ImportedTitle);
        localText.Text = conflict.Question?.LocalText ?? "Text preview unavailable.";
        importedText.Text = conflict.Question?.ImportedText ?? "Text preview unavailable.";
        changingSelection = true;
        try
        {
            resolution.SelectedItem = choices.TryGetValue(conflict.Id, out var selected)
                ? Options.First(option => option.Choice == selected)
                : null;
        }
        finally { changingSelection = false; }
        UpdateActions();
    }

    private static string FileHeading(string path, string? title) => title is null ? path : title + "\n" + path;

    private void SetRowLabel(VaultMergeConflict conflict)
    {
        var name = conflict.ImportedTitle ?? conflict.ImportedPath;
        var suffix = choices.TryGetValue(conflict.Id, out var selected)
            ? selected == VaultMergeChoice.KeepLocal ? "  ·  Keep local" : "  ·  Use imported"
            : "";
        conflictRows[conflict.Id].Content = new TextBlock
        {
            Text = name + suffix, TextTrimming = TextTrimming.CharacterEllipsis
        };
    }

    private void UpdateActions(string? message = null)
    {
        apply.IsEnabled = !asking && choices.Count == plan.Conflicts.Count;
        resolution.IsEnabled = !asking && Current is not null;
        chooseOne.IsEnabled = !asking && Current?.Question is not null;
        chooseAll.IsEnabled = !asking && plan.Conflicts.Any(item => item.Question is not null && !choices.ContainsKey(item.Id));
        keepRemaining.IsEnabled = importRemaining.IsEnabled = !asking && choices.Count < plan.Conflicts.Count;
        status.Text = message ?? (asking ? "Waiting for the agent…" :
            plan.Conflicts.Count == 0 ? "No conflicts to resolve." : $"{choices.Count} of {plan.Conflicts.Count} conflicts resolved");
    }

    private void ResolveRemaining(VaultMergeChoice choice)
    {
        if (asking) return;
        foreach (var conflict in plan.Conflicts.Where(item => !choices.ContainsKey(item.Id)))
        {
            choices.Add(conflict.Id, choice);
            SetRowLabel(conflict);
        }
        ShowConflict();
        UpdateActions("Review the choices, then apply the merge.");
    }

    private Visibility VisibilityForAgent() => recommend is not null && plan.Conflicts.Any(item => item.Question is not null)
        ? Visibility.Visible : Visibility.Collapsed;

    private async Task Ask(IReadOnlyList<VaultMergeQuestion> questions)
    {
        if (recommend is null || questions.Count == 0 || asking) return;
        asking = true;
        UpdateActions();
        var token = reviewLifetime.Token;
        int applied = 0;
        int batchNumber = 0;
        string? unavailable = null;
        var batches = questions.Chunk(MaxBatchQuestions).ToArray();
        try
        {
            foreach (var batch in batches)
            {
                if (token.IsCancellationRequested) return;
                batchNumber++;
                if (batches.Length > 1) UpdateActions($"Waiting for the agent · call {batchNumber} of {batches.Length}");
                IReadOnlyDictionary<string, VaultMergeChoice> suggestions;
                try { suggestions = await recommend(batch, token); }
                catch (Exception) when (token.IsCancellationRequested) { return; }
                catch (InvalidOperationException error)
                {
                    unavailable = SessionExporter.Redact(error.Message);
                    break;
                }
                catch (Exception) { continue; }
                if (token.IsCancellationRequested) return;
                foreach (var question in batch)
                {
                    if (!suggestions.TryGetValue(question.Id, out var choice) ||
                        choice is not (VaultMergeChoice.KeepLocal or VaultMergeChoice.UseImported)) continue;
                    choices[question.Id] = choice;
                    SetRowLabel((VaultMergeConflict)conflictRows[question.Id].Tag);
                    applied++;
                }
            }
        }
        finally { asking = false; }
        var outcome = applied == 0 ? "The agent returned no usable choices. You can resolve these conflicts manually."
            : $"Agent suggested {applied} of {questions.Count}. You can change any choice before applying.";
        ShowConflict();
        UpdateActions(unavailable is null ? outcome : $"{outcome} {unavailable}");
    }

    private static TextBox PreviewBox(string name)
    {
        var box = new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            AcceptsReturn = true, Background = (Brush)Application.Current.FindResource("Canvas"),
            Foreground = (Brush)Application.Current.FindResource("Ink")
        };
        AutomationProperties.SetName(box, name);
        return box;
    }
}
