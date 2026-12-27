using System.ComponentModel;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class AgentProfilesPane : UserControl
{
    private static readonly (string Key, string Label, Func<AgentProfile, string> Read)[] AdvancedFields =
    [
        (nameof(AgentProfile.Model), "Model", profile => profile.Model),
        (nameof(AgentProfile.Effort), "Reasoning effort", profile => profile.Effort),
        (nameof(AgentProfile.Scope), "Scope", profile => profile.Scope),
        (nameof(AgentProfile.Vault), "Vault notes", profile => profile.Vault),
        (nameof(AgentProfile.Tools), "Tools", profile => profile.Tools),
        (nameof(AgentProfile.Budget), "Budget", profile => profile.Budget),
        (nameof(AgentProfile.Environment), "Environment", profile => profile.Environment),
        (nameof(AgentProfile.Lifetime), "Lifetime", profile => profile.Lifetime)
    ];

    private readonly AgentProfileStore _store = new(AgentProfileStore.DefaultPath);
    private readonly ObservedAgentOverrideStore _observedStore = new(ObservedAgentOverrideStore.DefaultDirectory);
    private readonly Dictionary<string, TextBox> _fields = [];
    private readonly Dictionary<string, ComboBox> _policies = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (ObservedAgentOverride Value, string? Error)> _observedDetails = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ObservedAgentOverride> _observedDrafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ObservedAgentOverride> _observedBaselines = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _checkedIds = [];
    private List<AgentProfile> _profiles = [];
    private AgentProfile? _draft;
    private ObservedChoice[] _observedRows = [];
    private readonly ObservableCollection<ObservedChoice> _observedItems = [];
    private ObservedChoice? _observedAgent;
    private bool _updatingObserved;

    public event Action? OperationsRequested;
    private void Operations_Click(object sender, RoutedEventArgs e) => OperationsRequested?.Invoke();
    public event Action<AgentProfile>? ProfileRequested;
    public event Func<IReadOnlyList<AgentProfile>,bool>? ProfilesRequested;
    public event Action<string>? InspectRequested;
    public Func<string,CancellationToken,Task<string>>? ReadActivity { get; set; }
    private CancellationTokenSource? _inspection;
    private void ResetInspection()
    {
        _inspection?.Cancel(); _inspection?.Dispose(); _inspection = null;
        WorkSummary.Text = "";
        WorkSummary.Visibility = Visibility.Collapsed;
    }
    private void OpenTranscript_Click(object sender,RoutedEventArgs e)
    {
        if (_observedAgent is { } agent) InspectRequested?.Invoke(agent.Id);
    }
    private async void InspectWork_Click(object sender,RoutedEventArgs e)
    {
        if (_observedAgent is not { } agent || ReadActivity is null) return;
        ResetInspection();
        _inspection = new();
        var token = _inspection.Token;
        WorkSummary.Visibility = Visibility.Visible;
        WorkSummary.Text = "Reading local history…";
        try
        {
            var text = await ReadActivity(agent.Id,token);
            if (!token.IsCancellationRequested && _observedAgent?.Id == agent.Id) WorkSummary.Text = text;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!token.IsCancellationRequested) WorkSummary.Text = "Recorded work unavailable."; }
    }
    public event Action<ObservedAgentChange>? ObservedChangeRequested;
    public AgentProfile? SelectedProfile => (Profiles.SelectedItem as TemplateChoice)?.Profile;

    public AgentProfilesPane()
    {
        InitializeComponent();
        InitializeDashboard();
        Unloaded += (_,_) => ResetInspection();
        ObservedAgents.ItemsSource = _observedItems;
        ObservedAlias.MaxLength = ObservedAgentOverride.MaxAliasLength;
        ObservedNotes.MaxLength = ObservedAgentOverride.MaxNotesLength;
        foreach (var field in AdvancedFields)
        {
            Fields.Children.Add(new TextBlock { Text = field.Label, Margin = new Thickness(0, 6, 0, 2) });
            var box = new TextBox();
            AutomationProperties.SetName(box, field.Label);
            Fields.Children.Add(box);
            _fields.Add(field.Key, box);
        }

        _profiles = _store.Load();
        Refresh(null);
        DrawHierarchy();
        Status.Text = _store.LoadError is { } error ? $"Could not read saved templates. {error}" : "";
    }

    public void SetObservedAgents(IEnumerable<SessionInfo> agents, IReadOnlyDictionary<string, string>? statuses = null)
    {
        var rows = agents.Where(agent => agent.IsSubagent).DistinctBy(agent => agent.Id, StringComparer.Ordinal)
            .Select(agent => new ObservedChoice(agent.Id, agent.ParentThreadId, agent.AgentNickname ?? agent.Name,
                agent.AgentPath, agent.AgentRole, ObservedDetails(agent.Id).Value.Alias, agent.LastActivityAt,
                statuses?.GetValueOrDefault(agent.Id), MonitorFor(agent.Id)))
            .ToArray();
        if (_observedRows.SequenceEqual(rows)) return;

        var selectedId = _observedAgent?.Id;
        _observedRows = rows;
        SyncDashboard();
        ReplaceObservedRows(selectedId);
        if (selectedId is not null)
        {
            if (ObservedAgents.SelectedItem is ObservedChoice updated)
            {
                _observedAgent = updated;
                ShowObservedIdentity(updated);
            }
            else
            {
                OpenDashboard(false);
            }
        }
        UpdateLayoutState();
    }

    private (ObservedAgentOverride Value, string? Error) ObservedDetails(string agentId)
    {
        if (_observedDetails.TryGetValue(agentId, out var detail)) return detail;
        try { detail = (_observedStore.Load(agentId), null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { detail = (new(), ex.Message); }
        _observedDetails.Add(agentId, detail);
        return detail;
    }

    private void ReplaceObservedRows(string? selectedId)
    {
        _updatingObserved = true;
        try
        {
            for (var i = 0; i < _observedRows.Length; i++)
            {
                var row = _observedRows[i];
                var index = -1;
                for (var j = i; j < _observedItems.Count; j++)
                    if (_observedItems[j].Id == row.Id) { index = j; break; }
                if (index < 0) _observedItems.Insert(i, row);
                else
                {
                    if (index != i) _observedItems.Move(index, i);
                    if (_observedItems[i] != row) _observedItems[i] = row;
                }
            }
            while (_observedItems.Count > _observedRows.Length) _observedItems.RemoveAt(_observedItems.Count - 1);
            ObservedAgents.SelectedItem = _observedRows.FirstOrDefault(row => row.Id == selectedId);
        }
        finally { _updatingObserved = false; }
    }

    private void ObservedAgents_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingObserved || ObservedAgents.SelectedItem is not ObservedChoice agent) return;
        ResetInspection();
        _observedAgent = agent;
        Profiles.SelectedIndex = -1;
        var (value, error) = ObservedDetails(agent.Id);
        _observedBaselines.TryAdd(agent.Id, value);
        var draft = _observedDrafts.GetValueOrDefault(agent.Id, value);
        _updatingObserved = true;
        try
        {
            ObservedAlias.Text = draft.Alias;
            ObservedNotes.Text = draft.Notes;
        }
        finally { _updatingObserved = false; }
        ShowObservedIdentity(agent);
        UpdateLayoutState();
        ObservedEditor.ScrollToTop();
        if (_nodes.TryGetValue(agent.Id, out var node)) node.BringIntoView();
        RefreshReports();
        Status.Text = error is null ? "" : $"Could not read saved agent details. {error}";
    }

    private void ShowObservedIdentity(ObservedChoice agent)
    {
        ObservedTitle.Text = agent.DisplayName;
        ActivityPanel.DataContext = agent.Monitor;
        HighlightAgent(agent.Id);
        ObservedIdentity.Text = agent.Identity;
        ObservedActivity.Text = string.IsNullOrWhiteSpace(agent.Status)
            ? $"Last recorded activity · {agent.LastActivityAt.LocalDateTime:g}"
            : $"{agent.Status}\nLast recorded activity · {agent.LastActivityAt.LocalDateTime:g}";
        UpdateObservedActions();
    }

    private ObservedAgentOverride EditedObservedDetails() => new(ObservedAlias.Text.Trim(), ObservedNotes.Text);

    private void ObservedFields_Changed(object sender, TextChangedEventArgs e)
    {
        if (_updatingObserved || _observedAgent is not { } agent) return;
        _observedDrafts[agent.Id] = EditedObservedDetails();
        UpdateObservedActions();
    }

    private void UpdateObservedActions()
    {
        if (_observedAgent is not { } agent) return;
        var current = EditedObservedDetails();
        var (saved, error) = ObservedDetails(agent.Id);
        SaveObservedButton.IsEnabled = error is null && current != saved;
        StageObservedButton.IsEnabled = error is null && agent.ParentThreadId is { Length: > 0 }
            && ObservedChangeRequested is not null && current != _observedBaselines.GetValueOrDefault(agent.Id);
    }

    private void SaveObserved_Click(object sender, RoutedEventArgs e)
    {
        if (_observedAgent is not { } agent) return;
        var current = EditedObservedDetails();
        try
        {
            _observedStore.Save(agent.Id, current);
            _observedDetails[agent.Id] = (current, null);
            _observedDrafts.Remove(agent.Id);
            var updated = agent with { Alias = current.Alias };
            _observedAgent = updated;
            _observedRows = _observedRows.Select(row => row.Id == updated.Id ? updated : row).ToArray();
            ReplaceObservedRows(updated.Id);
            DrawHierarchy();
            ShowObservedIdentity(updated);
            Status.Text = "Agent details saved locally.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { Status.Text = $"Could not save agent details. {ex.Message}"; }
    }

    private void StageObserved_Click(object sender, RoutedEventArgs e)
    {
        if (_observedAgent is not { ParentThreadId: { Length: > 0 } parent } agent || ObservedChangeRequested is not { } stage)
            return;
        var current = EditedObservedDetails();
        var original = _observedBaselines.GetValueOrDefault(agent.Id) ?? new ObservedAgentOverride();
        var change = ObservedAgentChange.Between(agent.Id, parent, agent.RuntimeName, agent.AgentPath, original, current);
        if (change is null) return;
        stage(change);
        _observedBaselines[agent.Id] = current;
        UpdateObservedActions();
        Status.Text = "Changes staged for the next parent message.";
    }

    private void SaveObservedTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (_observedAgent is not { } agent) return;
        var observed = EditedObservedDetails();
        var baseName = observed.Alias.Length == 0 ? agent.RuntimeName : observed.Alias;
        var name = baseName;
        for (var number = 2; _profiles.Any(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); number++)
            name = $"{baseName} ({number})";
        if (SaveProfile(new AgentProfile { Name = name, Role = agent.Role ?? "", Persona = observed.Notes }))
        {
            NameField.Focus();
            NameField.SelectAll();
        }
    }

    private void Refresh(Guid? select)
    {
        var choices = _profiles.Select(profile => new TemplateChoice(profile, _checkedIds.Contains(profile.Id), SetChecked))
            .ToArray();
        Profiles.ItemsSource = choices;
        Profiles.SelectedItem = choices.FirstOrDefault(choice => choice.Profile.Id == select);
        UpdateLayoutState();
        UpdateCheckedCount();
    }

    private void ShowDraft(AgentProfile profile)
    {
        _draft = profile;
        var isSaved = _profiles.Any(item => item.Id == profile.Id);
        EditorTitle.Text = isSaved ? profile.Name : "New sub-agent";
        DeleteButton.Visibility = isSaved ? Visibility.Visible : Visibility.Collapsed;
        NameField.Text = profile.Name;
        RoleField.Text = profile.Role;
        InstructionsField.Text = profile.Persona;
        foreach (var field in AdvancedFields) _fields[field.Key].Text = field.Read(profile);
        var resources = profile.Resources ?? new Dictionary<string, ResourcePolicy>();
        ResourceNames.Text = string.Join(", ", resources.Keys);
        BuildPolicies(resources);
        Advanced.IsExpanded = false;
        UpdateLayoutState();
        Editor.ScrollToTop();
    }

    private void UpdateLayoutState()
    {
        var showTemplates = _profiles.Count > 0;
        var showObserved = _observedRows.Length > 0;
        bool editing = _draft is not null && _observedAgent is null;
        bool overview = !editing && _observedAgent is null;
        AgentLists.Visibility = editing && !showTemplates && !showObserved ? Visibility.Collapsed : Visibility.Visible;
        ListColumn.Width = new GridLength(AgentLists.Visibility == Visibility.Collapsed ? 0 : Math.Clamp(ActualWidth * .33, 136, 268));
        ObservedRow.Height = showObserved ? new GridLength(1.45, GridUnitType.Star) : GridLength.Auto;
        ObservedSection.Visibility = showObserved ? Visibility.Visible : Visibility.Collapsed;
        StarterRoles.Visibility = showTemplates ? Visibility.Collapsed : Visibility.Visible;
        TemplateLabel.Visibility = Profiles.Visibility = AssignmentActions.Visibility =
            showTemplates ? Visibility.Visible : Visibility.Collapsed;
        Editor.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        ObservedEditor.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        ParentHeader.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
        ChildActions.Visibility = ChildHeading.Visibility = _observedAgent is null ? Visibility.Collapsed : Visibility.Visible;
        RequestHeading.Text = overview ? "LATEST PARENT REQUEST" : "LATEST TASK";
        if (overview) ShowParentReport();
        else if (editing) ActivityPanel.DataContext = null;
        UpdateOverview();
    }

    private void UpdateCheckedCount()
    {
        var count = _checkedIds.Count;
        CheckedCount.Text = count switch { 0 => "No templates checked", 1 => "1 template checked", _ => $"{count} templates checked" };
        ApplyButton.IsEnabled = count > 0;
        ClearChoices.IsEnabled = count > 0;
        CheckedCount.ToolTip = string.Join(", ", _profiles.Where(p => _checkedIds.Contains(p.Id)).Select(p => p.Name));
    }

    private void SetChecked(Guid id, bool selected)
    {
        if (selected) _checkedIds.Add(id);
        else _checkedIds.Remove(id);
        UpdateCheckedCount();
    }

    private void BuildPolicies(IReadOnlyDictionary<string, ResourcePolicy> values)
    {
        Policies.Children.Clear();
        _policies.Clear();
        foreach (var (name, policy) in values)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
            var combo = new ComboBox { ItemsSource = Enum.GetValues<ResourcePolicy>(), SelectedItem = policy, Width = 114 };
            AutomationProperties.SetName(combo, $"Policy for {name}");
            DockPanel.SetDock(combo, Dock.Right);
            row.Children.Add(combo);
            row.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            Policies.Children.Add(row);
            _policies[name] = combo;
        }
    }

    private Dictionary<string, ResourcePolicy> ReadPolicies() =>
        ResourceNames.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(name => name, name => _policies.TryGetValue(name, out var choice) &&
                choice.SelectedItem is ResourcePolicy saved ? saved : ResourcePolicy.Ask, StringComparer.OrdinalIgnoreCase);

    private void UpdateResources_Click(object sender, RoutedEventArgs e) => BuildPolicies(ReadPolicies());

    private void Profiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedProfile is not { } profile) return;
        var returning = _observedAgent is not null && _draft?.Id == profile.Id;
        ResetInspection();
        _observedAgent = null;
        ObservedAgents.SelectedIndex = -1;
        if (returning) UpdateLayoutState();
        else ShowDraft(profile);
        Status.Text = "";
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        var number = Enumerable.Range(1, _profiles.Count + 1).First(candidate =>
            _profiles.All(profile => !profile.Name.Equals($"Subagent {candidate}", StringComparison.OrdinalIgnoreCase)));
        StartTemplate(new AgentProfile { Name = $"Subagent {number}" });
    }

    private void Save_Click(object sender, RoutedEventArgs e) => SaveEditor();

    private bool SaveEditor(bool copy = false)
    {
        if (_draft is null) return false;
        var name = NameField.Text.Trim();
        if (name.Length == 0)
        {
            Status.Text = "Enter a template name.";
            NameField.Focus();
            return false;
        }

        if (copy)
        {
            string basis = name + " copy";
            name = basis;
            for (int i = 2; _profiles.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); i++)
                name = $"{basis} {i}";
        }
        string Read(string key) => _fields[key].Text.Trim();
        var lifetime = Read(nameof(AgentProfile.Lifetime));
        var updated = _draft with
        {
            Id = copy ? Guid.NewGuid() : _draft.Id,
            Name = name,
            Role = RoleField.Text.Trim(),
            Persona = InstructionsField.Text.Trim(),
            Model = Read(nameof(AgentProfile.Model)),
            Effort = Read(nameof(AgentProfile.Effort)),
            Scope = Read(nameof(AgentProfile.Scope)),
            Vault = Read(nameof(AgentProfile.Vault)),
            Tools = Read(nameof(AgentProfile.Tools)),
            Budget = Read(nameof(AgentProfile.Budget)),
            Environment = Read(nameof(AgentProfile.Environment)),
            Lifetime = lifetime.Length == 0 ? "One task" : lifetime,
            Resources = ReadPolicies()
        };
        return SaveProfile(updated);
    }

    private bool SaveProfile(AgentProfile updated)
    {
        var next = _profiles.ToList();
        var index = next.FindIndex(profile => profile.Id == updated.Id);
        if (index < 0) next.Add(updated);
        else next[index] = updated;
        try
        {
            _store.Save(next);
            _profiles = next;
            Refresh(updated.Id);
            Status.Text = "Template saved.";
            return true;
        }
        catch (Exception ex) { Status.Text = $"Could not save the template. {ex.Message}"; return false; }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } profile) return;
        if (!WorkbenchDialogChrome.Confirm(Window.GetWindow(this), "Agent Studio", $"Delete the template “{profile.Name}”?", "Delete")) return;

        var next = _profiles.Where(item => item.Id != profile.Id).ToList();
        try
        {
            _store.Save(next);
            _profiles = next;
            _checkedIds.Remove(profile.Id);
            _draft = null;
            Refresh(_profiles.FirstOrDefault()?.Id);
            Status.Text = "Template deleted.";
        }
        catch (Exception ex) { Status.Text = $"Could not delete the template. {ex.Message}"; }
    }

    private void Use_Click(object sender, RoutedEventArgs e)
    {
        var selected = _profiles.Where(profile => _checkedIds.Contains(profile.Id)).ToArray();
        if (selected.Length == 0) return;
        if (ProfilesRequested is { } apply) { if (!apply(selected)) return; }
        else if (selected.Length == 1 && ProfileRequested is { } applySingle) applySingle(selected[0]);
        else
        {
            Status.Text = "Open a session to apply these templates.";
            return;
        }

        Status.Text = selected.Length == 1
            ? $"“{selected[0].Name}” selected for the next prompt."
            : $"{selected.Length} templates selected for the next prompt.";
    }

    private sealed class TemplateChoice(AgentProfile profile, bool isChecked, Action<Guid, bool> onChecked) : INotifyPropertyChanged
    {
        private bool _isChecked = isChecked;
        public AgentProfile Profile { get; } = profile;
        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                onChecked(Profile.Id, value);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed record ObservedChoice(string Id, string? ParentThreadId, string RuntimeName, string? AgentPath,
        string? Role, string Alias, DateTimeOffset LastActivityAt, string? Status, AgentMonitor Monitor)
    {
        public string DisplayName => Alias.Length == 0 ? RuntimeName : Alias;
        public string RoleLabel => string.IsNullOrWhiteSpace(Role) ? "Subagent" : Role;
        public bool Pending => Status?.Contains("pending", StringComparison.OrdinalIgnoreCase) == true;
        public string Context => Status ?? Role ?? AgentPath ?? Id[..Math.Min(Id.Length, 8)];
        public string Identity => string.Join("  ·  ", new[] { Role, Alias.Length > 0 ? RuntimeName : null,
            AgentPath, $"Thread {Id}" }.OfType<string>());
    }
}
