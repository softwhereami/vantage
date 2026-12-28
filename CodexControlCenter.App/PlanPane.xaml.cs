using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class PlanPane : UserControl
{
    private readonly LocalTaskPlanStore _store;
    private List<LocalPlanItem> _items = [];
    private string? _planKey;
    private Guid? _editing;
    private Guid? _returnTo;
    private bool _updating;

    private sealed record Choice(Guid Id, string Title, string Summary, Thickness Indent)
    {
        public string AccessibleName => $"{Title}, {Summary}";
    }

    public event Action<string>? CurrentGoalChanged;

    public PlanPane() : this(new LocalTaskPlanStore(Path.Combine(CodexPaths.AppData, "task-plans.json"))) { }

    internal PlanPane(LocalTaskPlanStore store)
    {
        _store = store;
        InitializeComponent();
        UpdateEmptyState();
        SetStatus("");
    }

    public void SelectSession(string? id)
    {
        var key = string.IsNullOrWhiteSpace(id) ? null : id;
        if (key == _planKey) return;
        _planKey = key;
        _items = [];
        _editing = _returnTo = null;
        HideEditor();
        try
        {
            if (key is not null) _items = _store.Load(key);
            SetStatus("");
        }
        catch (Exception ex)
        {
            _planKey = null;
            _items = [];
            SetStatus($"Could not load the plan. {ex.Message}", isError: true);
        }
        RefreshList();
        NotifyCurrentGoal();
    }

    internal void RefreshPlan(string id, List<LocalPlanItem> items)
    {
        if (_planKey != id) return;
        var previous = _items.FirstOrDefault(item => item.Id == _editing);
        _items = items;
        RefreshList();
        if (Editor.Visibility == Visibility.Visible)
        {
            if (previous is not null && Completed.IsChecked == previous.Completed &&
                _items.FirstOrDefault(item => item.Id == previous.Id) is { } latest)
                Completed.IsChecked = latest.Completed;
            RefreshChoices((ParentChoice.SelectedItem as Choice)?.Id,
                Dependencies.SelectedItems.Cast<Choice>().Select(choice => choice.Id).ToArray());
        }
        NotifyCurrentGoal();
    }

    private void RefreshList(Guid? reveal = null)
    {
        var choices = new List<Choice>(_items.Count);
        var children = _items.ToLookup(item => item.ParentId);
        var included = new HashSet<Guid>();
        foreach (var goal in children[null])
        {
            if (!Add(goal, 0)) continue;
            foreach (var task in children[goal.Id])
            {
                if (!Add(task, 1)) continue;
                foreach (var subtask in children[task.Id]) Add(subtask, 2);
            }
        }
        foreach (var item in _items) Add(item, 0);

        Items.ItemsSource = choices;
        if (choices.FirstOrDefault(choice => choice.Id == reveal) is { } saved)
            Items.ScrollIntoView(saved);
        UpdateEmptyState();

        bool Add(LocalPlanItem item, int depth)
        {
            if (!included.Add(item.Id)) return false;
            choices.Add(MakeChoice(item, depth));
            return true;
        }
    }

    private Choice MakeChoice(LocalPlanItem item, int depth = 0)
    {
        var summary = item.Kind;
        if (item.Completed) summary += " · Completed";
        else if (LocalTaskPlanStore.IsBlocked(item, _items)) summary += " · Blocked";
        if (!string.IsNullOrWhiteSpace(item.Assignee)) summary += $" · {item.Assignee}";
        return new Choice(item.Id, item.Title, summary, new Thickness(depth * 17, 0, 0, 0));
    }

    private void UpdateEmptyState()
    {
        EmptyItems.Text = _planKey is null ? "Choose a project or chat to start a plan." : "No goals yet";
        EmptyItems.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Items.Visibility = _items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        NewGoal.IsEnabled = _planKey is not null;
        var completed = _items.Count(item => item.Completed);
        CompletionLabel.Text = $"{completed} of {_items.Count} complete";
        CompletionMeter.Maximum = Math.Max(1, _items.Count);
        CompletionMeter.Value = completed;
        OverviewProgress.Visibility = _items.Count > 0 && Editor.Visibility != Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowEditor()
    {
        OverviewItems.Visibility = OverviewProgress.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        EditorScroll.ScrollToTop();
        if (SystemParameters.ClientAreaAnimation && TryFindResource("AllowMotion") is not false)
            Editor.BeginAnimation(OpacityProperty, new DoubleAnimation(.4, 1, TimeSpan.FromMilliseconds(130)));
    }

    private void HideEditor()
    {
        Editor.Visibility = Visibility.Collapsed;
        OverviewItems.Visibility = Visibility.Visible;
        OverviewProgress.Visibility = _items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (SystemParameters.ClientAreaAnimation && TryFindResource("AllowMotion") is not false && sender is Button button)
        {
            button.RenderTransformOrigin = new Point(.5, .5);
            var scale = new ScaleTransform(1, 1);
            button.RenderTransform = scale;
            var pulse = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(180) };
            pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            pulse.KeyFrames.Add(new EasingDoubleKeyFrame(.97, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(70))));
            pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180))));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse.Clone());
        }
        OpenDraft(0);
    }

    private void AddChild_Click(object sender, RoutedEventArgs e)
    {
        var parent = _items.FirstOrDefault(item => item.Id == _editing);
        if (parent?.Kind is "Goal" or "Task") OpenDraft(parent.Kind == "Goal" ? 1 : 2, parent.Id);
    }

    private void OpenDraft(int kind, Guid? parent = null)
    {
        if (_planKey is null) return;
        _returnTo = (Items.SelectedItem as Choice)?.Id ?? _editing;
        Items.SelectedItem = null;
        _editing = null;
        _updating = true;
        Kind.SelectedIndex = kind;
        TitleBox.Clear();
        Assignee.Clear();
        Completed.IsChecked = false;
        _updating = false;
        RefreshChoices(parent, []);
        Details.IsExpanded = false;
        EditorHeading.Text = $"New {KindName().ToLowerInvariant()}";
        AddChildButton.Visibility = DeleteButton.Visibility = Visibility.Collapsed;
        SetStatus("");
        ShowEditor();
        TitleBox.Focus();
    }

    private void Items_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Items.SelectedItem is not Choice choice) return;
        var item = _items.FirstOrDefault(candidate => candidate.Id == choice.Id);
        if (item is not null) Edit(item);
    }

    private void Edit(LocalPlanItem item)
    {
        _editing = item.Id;
        _returnTo = null;
        _updating = true;
        Kind.SelectedIndex = item.Kind switch { "Goal" => 0, "Task" => 1, "Subtask" => 2, _ => -1 };
        TitleBox.Text = item.Title;
        Assignee.Text = item.Assignee;
        Completed.IsChecked = item.Completed;
        _updating = false;
        RefreshChoices(item.ParentId, item.DependsOn);
        Details.IsExpanded = false;
        EditorHeading.Text = $"Edit {item.Kind.ToLowerInvariant()}";
        AddChildButton.Content = item.Kind == "Goal" ? "Add task" : "Add subtask";
        AddChildButton.Visibility = item.Kind is "Goal" or "Task" ? Visibility.Visible : Visibility.Collapsed;
        DeleteButton.Visibility = Visibility.Visible;
        SetStatus("");
        ShowEditor();
    }

    private void Kind_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || ParentChoice is null) return;
        var currentParent = (ParentChoice.SelectedItem as Choice)?.Id;
        RefreshChoices(currentParent, Dependencies.SelectedItems.Cast<Choice>().Select(choice => choice.Id).ToArray());
        if (_editing is null) EditorHeading.Text = $"New {KindName().ToLowerInvariant()}";
    }

    private string KindName() => (Kind.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Item";

    private void RefreshChoices(Guid? parent, IReadOnlyCollection<Guid> dependsOn)
    {
        var parentKind = Kind.SelectedIndex switch { 1 => "Goal", 2 => "Task", _ => "" };
        var parents = _items.Where(item => item.Kind == parentKind && item.Id != _editing).Select(item => MakeChoice(item)).ToArray();
        ParentField.Visibility = parentKind.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ParentChoice.ItemsSource = parents;
        ParentChoice.SelectedItem = parents.FirstOrDefault(choice => choice.Id == parent);

        var dependencies = _items.Where(item => item.Id != _editing).Select(item => MakeChoice(item)).ToArray();
        Dependencies.ItemsSource = dependencies;
        foreach (var choice in dependencies)
            if (dependsOn.Contains(choice.Id)) Dependencies.SelectedItems.Add(choice);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_planKey is null) return;
        var title = TitleBox.Text.Trim();
        if (title.Length == 0)
        {
            SetStatus("Enter a title.", isError: true);
            TitleBox.Focus();
            return;
        }

        var kind = KindName();
        var parent = (ParentChoice.SelectedItem as Choice)?.Id;
        if (kind is "Task" or "Subtask" && parent is null)
        {
            Details.IsExpanded = true;
            SetStatus(kind == "Task" ? "Choose a goal for this task." : "Choose a task for this subtask.", isError: true);
            ParentChoice.Focus();
            return;
        }

        var item = new LocalPlanItem(_editing ?? Guid.NewGuid(), title, kind, parent, Assignee.Text.Trim(),
            Completed.IsChecked == true, Dependencies.SelectedItems.Cast<Choice>().Select(choice => choice.Id).ToList());
        try
        {
            _items = _store.Update(_planKey, items =>
            {
                var index = items.FindIndex(previous => previous.Id == item.Id);
                if (index < 0 && _editing is not null)
                    throw new InvalidOperationException("This item is no longer in the plan.");
                if (index < 0) items.Add(item);
                else items[index] = item;
                return items;
            });
            _editing = _returnTo = null;
            HideEditor();
            RefreshList(item.Id);
            SetStatus("Saved.");
            Items.Focus();
            NotifyCurrentGoal();
        }
        catch (Exception ex) { SetStatus($"Could not save. {ex.Message}", isError: true); }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_returnTo is { } id && _items.FirstOrDefault(item => item.Id == id) is { } item)
        {
            if (Items.SelectedItem is Choice choice && choice.Id == id) Edit(item);
            else Items.SelectedItem = Items.Items.OfType<Choice>().FirstOrDefault(candidate => candidate.Id == id);
        }
        else
        {
            _editing = _returnTo = null;
            Items.SelectedItem = null;
            HideEditor();
            SetStatus("");
            if (_items.Count > 0) Items.Focus();
            else NewGoal.Focus();
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_planKey is null || _items.FirstOrDefault(item => item.Id == _editing) is not { } selected) return;
        if (_items.Any(item => item.ParentId == selected.Id || item.DependsOn.Contains(selected.Id)))
        {
            SetStatus("Move child items and remove prerequisites that reference this item before deleting it.", isError: true);
            return;
        }

        if (!WorkbenchDialogChrome.Confirm(Window.GetWindow(this), "Goals and tasks", $"Delete “{selected.Title}”?", "Delete")) return;
        try
        {
            _items = _store.Update(_planKey, items => items.Where(item => item.Id != selected.Id).ToList());
            _editing = _returnTo = null;
            HideEditor();
            RefreshList();
            SetStatus("Deleted.");
            NotifyCurrentGoal();
        }
        catch (Exception ex) { SetStatus($"Could not delete. {ex.Message}", isError: true); }
    }

    private void SetStatus(string text, bool isError = false)
    {
        Status.Text = text;
        Status.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Status.SetResourceReference(TextBlock.ForegroundProperty, isError ? "Danger" : "Muted");
    }

    private void NotifyCurrentGoal() =>
        CurrentGoalChanged?.Invoke(_items.FirstOrDefault(item => item.Kind == "Goal" && !item.Completed)?.Title ?? "");
}
