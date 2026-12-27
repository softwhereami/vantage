using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private readonly ProjectCodeSearch _codeSearch = new();
    private ICollectionView? _activityView;
    private bool _followScheduled;
    private bool _followingSelection;
    private LocalDictation? _microphone;
    private TextBox? _dictationTarget;
    private string? _dictationSession;
    private bool _dictationEnding;
    private bool _dictationTranscribing;
    private readonly System.Text.StringBuilder _spokenText = new();
    private readonly HashSet<string> _reviewingSubmissions = new(StringComparer.Ordinal);
    private CheckBox FollowFiles => EditorPaneControl.FollowToggle;
    private UIElement? _projectSearchPane;
    private TextBox? _projectSearchInput;

    private void InitializeWorkspaceControls()
    {
        _activityView = CollectionViewSource.GetDefaultView(_viewModel.ActivityFeed);
        ActivityList.ItemsSource = _activityView;
        ActivitySourceFilter.ItemsSource = new[] { "All actions", "Code and files", "Vault", "Git and GitHub", "Tools and tests", "Agents", "Attention" };
        ActivitySourceFilter.SelectedIndex = 0;
        _viewModel.AttentionEvents.CollectionChanged += (_, _) => UpdateAttentionCount();
        _viewModel.ActivityFeed.CollectionChanged += (_, _) => ScheduleFollow();
        FollowActivity.Checked += (_, _) =>
        {
            FollowActivity.Content = "Follow latest";
            if (OwnerDock(DetailTab) != OwnerDock(ActivityTab)) ShowTool(DetailTab);
            ScheduleFollow();
        };
        ActivityList.MouseDoubleClick += (_, _) =>
        {
            if (ActivityList.SelectedItem is ActivityEvent) ShowTool(DetailTab);
        };
        ConfigureFollowSources();
        ContextWorkspace.PendingCountChanged += count => UpdateAttachmentsLabel(count);
        ContextWorkspace.IsVisibleChanged += (_, _) => { if (ContextWorkspace.IsVisible) ContextWorkspace.RefreshPreview(); };
        EditorPaneControl.SelectionAttached += (source, text) => AttachExcerpt(source, text, "Selected in the manual editor");
        EditorPaneControl.FileActivity += (kind, title) => _viewModel.RecordLocal(kind, title);
        EditorPaneControl.LocationChanged += (path, line) =>
        {
            if (EditorTab.IsSelected && DevelopmentView.IsVisible && _viewModel.SelectedSession is { } chat
                && TryProjectFile(path, chat.WorkingDirectory, out _))
                _viewModel.StoreEditorLocation(chat.Id, path, line);
        };
        _viewModel.ReviewRollover = (id, brief) =>
        {
            if (!IsActive || _viewModel.SelectedSession?.Id != id) return null;
            var preview = new TextBox { Text = brief.TrimEnd(), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                MaxLength = 8000, MaxHeight = Math.Clamp(ActualHeight-360,100,250), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            System.Windows.Automation.AutomationProperties.SetName(preview,"Handoff text sent before this draft");
            var info = new TextBlock { TextWrapping = TextWrapping.Wrap, Text =
                $"{CodexPaths.ProfileName} · {_viewModel.SelectedSession.Name} · {_viewModel.AccessMode}\n" +
                "This handoff precedes your reviewed message in the continuation thread. Edit decisions, unfinished tasks and references here. Cancel keeps your draft." };
            if (LocalDialog("Review thread handoff", "Continue and send", new StackPanel { Children = { info,preview } }).ShowDialog() != true ||
                _viewModel.SelectedSession?.Id != id || string.IsNullOrWhiteSpace(preview.Text)) return null;
            return preview.Text.TrimEnd() + "\n\n";
        };
        _viewModel.WorkspaceActionRequested += ShowRequestedWorkspace;
        _viewModel.ControlledFollowFinished += FinishControlledFollow;
        _viewModel.ChatEvents.CollectionChanged += (_, _) => QueueSessionWidgets();
        QueueSessionWidgets();
        FollowFiles.Checked += (_, _) => { _lastFollowedChange = null; ScheduleEditorFollow(); };
        _viewModel.FileEvents.CollectionChanged += (_, _) => ScheduleEditorFollow();
    }

    private async Task OpenConversationFileFromChangesAsync(string file)
    {
        if (!TryProjectFile(file, _viewModel.ProjectDirectory, out var path))
        {
            _viewModel.ReportStatus("This file is unavailable in the selected project.");
            return;
        }
        FollowFiles.IsChecked = false;
        ShowTool(EditorTab);
        await EditorPaneControl.OpenFileAsync(path);
    }

    private void ConfigureFollowSources()
    {
        var sources = new (string Label, Func<ActivityEvent, bool> Matches)[]
        {
            ("Recorded code reads and edits", item => item.Kind is "FileChange" or "FileRead"),
            ("Other observed file changes", item => item.Kind is "Editor" or "Filesystem"),
            ("Vault searches and retrieval", item => item.Kind == "Vault" &&
                (item.Title is "Vault search" or "Vault note opened" or "Vault excerpt attached")),
            ("Vault changes", item => item.Kind == "Vault" && (item.Title is "Vault note saved" or "Vault note promoted")),
            ("Git", item => item.Kind == "Git"),
            ("GitHub", item => item.Kind == "GitHub"),
            ("Commands", item => item.Kind is "CommandExecution" or "Terminal"),
            ("Tools and browser", item => item.Kind is "Tool" or "ToolCall" or "WebSearch" or "Browser"),
            ("Subagents", item => item.Kind == "SubAgentActivity"),
            ("Context and usage", item => item.Kind is "Context" or "ContextCompaction" or "Usage" or "Profile"),
            ("Tests, errors and approvals", item => item.Kind is "Test" or "Error" or "Conflict" or "Permission" or "Question"),
            ("Conversation", item => item.Kind is "UserMessage" or "AgentMessage" or "Reasoning")
        };
        var menu = new ContextMenu();
        foreach (var (label, matches) in sources)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = true, StaysOpenOnClick = true, Tag = matches };
            item.Click += (_, _) => ScheduleFollow();
            menu.Items.Add(item);
        }
        var other = new MenuItem { Header = "Other recorded events", IsCheckable = true, IsChecked = true, StaysOpenOnClick = true,
            Tag = (Func<ActivityEvent, bool>)(item => !sources.Any(source => source.Matches(item))) };
        other.Click += (_, _) => ScheduleFollow();
        menu.Items.Add(other);
        FollowSources.ContextMenu = menu;
        FollowSources.Click += (_, _) =>
        {
            menu.PlacementTarget = FollowSources;
            menu.IsOpen = true;
        };
    }

    private void ScheduleFollow()
    {
        if (_followScheduled || FollowActivity.IsChecked != true || !ShowingActivity()) return;
        _followScheduled = true;
        Dispatcher.InvokeAsync(() =>
        {
            _followScheduled = false;
            if (FollowActivity.IsChecked != true || !ShowingActivity()) return;
            var enabled = FollowSources.ContextMenu.Items.OfType<MenuItem>().Where(x => x.IsChecked)
                .Select(x => (Func<ActivityEvent, bool>)x.Tag).ToArray();
            if (enabled.Length == 0) return;
            var latest = ActivityList.Items.OfType<ActivityEvent>().FirstOrDefault(item => enabled.Any(match => match(item)));
            if (latest is null || Equals(latest, ActivityList.SelectedItem)) return;
            _followingSelection = true;
            try
            {
                ActivityList.SelectedItem = latest;
                ActivityList.ScrollIntoView(latest);
            }
            finally { _followingSelection = false; }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private bool ShowingActivity()
    {
        if (!ActivityTab.IsSelected || ActivityTab.Visibility != Visibility.Visible ||
            OwnerDock(ActivityTab) is not { Visibility: Visibility.Visible } dock ||
            (dock == InspectorTabs && UsageColumn.Width.Value == 0)) return false;
        var host = Window.GetWindow(dock) ?? this;
        return host.Visibility == Visibility.Visible && host.WindowState != WindowState.Minimized;
    }

    private void PauseFollowing()
    {
        if (_followingSelection || FollowActivity.IsChecked != true) return;
        FollowActivity.IsChecked = false;
        FollowActivity.Content = "Resume following";
    }

    private void CloseDetail_Click(object sender, RoutedEventArgs e) => CloseModule(DetailTab);

    private void OpenRecordedFile_Click(object sender, RoutedEventArgs e)
    {
        var selected = (sender as Button)?.Tag as ActivityEvent ?? _viewModel.SelectedEvent;
        if (selected is not { Kind: "FileChange" } item ||
            !_viewModel.IsThreadInSelectedChat(item.SessionId)) return;
        if (item.TryGetEditedFile(out var file, out var line)) OpenConversationFile(file, line);
    }

    private void ActivityFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_activityView is null) return;
        var filter = ActivitySourceFilter.SelectedIndex;
        _activityView.Filter = row => row is ActivityEvent activity && (filter switch
        {
            1 => activity.Kind is "FileChange" or "Editor",
            2 => activity.Kind == "Vault",
            3 => activity.Kind is "Git" or "GitHub",
            4 => activity.Kind is "McpToolCall" or "CommandExecution" or "Terminal" or "Tool" or "ToolCall" or "Test" or "Browser" or "WebSearch",
            5 => activity.Kind == "SubAgentActivity",
            6 => activity.Kind is "Error" or "Conflict" or "Permission" or "Question",
            _ => true
        });
        ScheduleFollow();
    }

    private void ShowTool(TabItem tab) => ShowDockedModule(tab);

    private void OpenContext_Click(object sender, RoutedEventArgs e) => ShowAttachmentMenu();

    private void AttachEvent_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedEvent is not { } item || !_viewModel.IsThreadInSelectedChat(item.SessionId)) return;
        AttachExcerpt(item.Title, item.Detail, $"Selected recorded {item.Kind} excerpt");
    }

    private void AttachExcerpt(string label, string text, string reason)
    {
        if (ContextWorkspace.Attach(label, text, reason)) _viewModel.ReportStatus("Attached to your next message.");
        else _viewModel.ReportStatus("Select a session and an excerpt under 24,000 characters.");
    }

    private async Task ReviewSubmissionAsync(bool steer)
    {
        if (_viewModel.SelectedSession is not { } session || !_reviewingSubmissions.Add(session.Id)) return;
        try { await ReviewSubmissionCoreAsync(steer); }
        finally { _reviewingSubmissions.Remove(session.Id); }
    }

    private async Task ReviewSubmissionCoreAsync(bool steer)
    {
        if (_viewModel.SelectedSession is not { } session) return;
        var reviewedAccount = _viewModel.AccountRevision;
        var reviewedModel = _viewModel.PromptModel?.Id;
        var reviewedEffort = _viewModel.PromptEffort;
        var reviewedAccess = _viewModel.AccessMode;
        var reviewedRoot = _viewModel.ProjectDirectory;
        var images = DraftImages(session.Id);
        if (string.IsNullOrWhiteSpace(_viewModel.PromptText) && images.Length == 0) return;
        var draft = _viewModel.PromptText;
        var intent = WorkspaceIntent.FromPrompt(draft);
        if (intent.NavigationOnly && images.Length == 0)
        {
            _viewModel.PromptText = "";
            _viewModel.ShowRequestedWorkspace(intent.Action);
            return;
        }
        if (_viewModel.MonitorOnly) { _viewModel.ReportStatus("Turn off Monitor only to send."); return; }
        if (_viewModel.ReadPendingDelivery(session.Id) != null) { ReviewUncertainDelivery(); return; }
        if (!steer && _viewModel.AccessMode == "Full access"
            && !Confirm("Run this turn with unrestricted file and command access?")) return;
        var applied = steer ? [] : TemplatesForSelectedChat();
        var reviewedAgentPlan = steer ? null : CurrentAgentPlan;
        var observed = steer ? [] : ObservedForSelectedChat();
        var options = steer ? null : _nextTurnAgentOptions.GetValueOrDefault(session.Id);
        var outbound = DraftWithAgents(draft, applied, observed, options);
        if (outbound.Length - draft.Length > 16_000)
        {
            _viewModel.ReportStatus("Select fewer subagents or shorten their instructions.");
            return;
        }
        var preview = ContextWorkspace.Prepare(outbound);
        if (_paneCount > 1 || ContextWorkspace.DraftEntries.Any(x => x.Video is not null) || images.Length > 0 || applied.Length > 0 || observed.Length > 0 || options is not null || (ContextWorkspace.DraftEntries.Count > 0 ||
             !steer && _viewModel.OutgoingResources(session.Id, intent.Action).Count > 0) &&
            (_preferences.ReviewAttachments ||
             preview.Decisions.Any(item => !item.Included && item.Entry.Policy is ContextPolicy.Pin or ContextPolicy.Once
                 && item.Reason != "Duplicate text")))
        {
            if (!ShowMessageReview(outbound, sending: true, out preview, includeResources: !steer)) return;
        }
        if (_viewModel.SelectedSession?.Id != session.Id || reviewedAccess != _viewModel.AccessMode ||
            _viewModel.ProjectDirectory != reviewedRoot || draft != _viewModel.PromptText ||
            reviewedModel != _viewModel.PromptModel?.Id || reviewedEffort != _viewModel.PromptEffort)
        { _viewModel.ReportStatus("Chat, draft, model or access changed during review. Review again before sending."); return; }
        var videos = preview.Decisions.Where(x => x.Included && x.Entry.Video is not null)
            .Select(x => x.Entry.Video!).ToArray();
        if (videos.Length > 0)
        {
            var reviewedEntries = ContextWorkspace.DraftEntries.ToArray();
            var reviewedImages = images;
            _viewModel.ReportStatus("Checking referenced videos…");
            foreach (var video in videos)
                if (!await VideoUnchangedAsync(video))
                {
                    _viewModel.ReportStatus("A referenced video changed, is unavailable, or needs verification. Edit or attach it again.");
                    return;
                }
            if (_viewModel.SelectedSession?.Id != session.Id || reviewedAccess != _viewModel.AccessMode ||
                _viewModel.ProjectDirectory != reviewedRoot || draft != _viewModel.PromptText ||
                reviewedModel != _viewModel.PromptModel?.Id || reviewedEffort != _viewModel.PromptEffort ||
                !ContextWorkspace.DraftEntries.SequenceEqual(reviewedEntries) || !DraftImages(session.Id).SequenceEqual(reviewedImages))
            { _viewModel.ReportStatus("Chat, draft or attachments changed during video verification. Review again before sending."); return; }
        }
        if (reviewedAccount!=_viewModel.AccountRevision || !DraftImages(session.Id).SequenceEqual(images))
        { _viewModel.ReportStatus("Account or images changed. Review this message again.");return; }
        if (images.Length > 0 && (steer || _viewModel.PromptModel is not { SupportsImages: true }))
        {
            _viewModel.ReportStatus(steer ? "Wait for the active turn to finish before sending images."
                : "Use Load models and choose a model that advertises image input. Your images are still in the draft.");
            return;
        }
        if (images.Length == 0 && string.IsNullOrWhiteSpace(draft)) return;
        if (!steer && !ReferenceEquals(reviewedAgentPlan,CurrentAgentPlan))
        { _viewModel.ReportStatus("Agent assignments changed during review. Review the message again."); return; }
        if (reviewedAgentPlan?.PlanItems is { Count: > 0 })
        {
            try
            {
                if (reviewedAgentPlan.AssignmentBlocker(WidgetPlanStore.Load(session.Id)) is { } blocker)
                { _viewModel.ReportStatus(blocker); return; }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
            { _viewModel.ReportStatus($"Could not check the local task plan. {error.Message}"); return; }
        }
        bool accepted;
        if (images.Length > 0) _sendingImages.Add(session.Id);
        try
        {
            accepted = steer
                ? await _viewModel.SteerTurnAsync(session.Id, draft, preview.OutboundText, intent.Action)
                : await _viewModel.SendPromptAsync(session.Id, draft, preview.OutboundText, intent.Action, images);
        }
        finally
        {
            if (_sendingImages.Remove(session.Id)) RefreshDraftImages(session.Id);
        }
        if (!accepted) return;
        if (!steer)
        {
            var labels = preview.Decisions.Where(x => x.Included).Select(x => x.Entry.Source)
                .Concat(images.Select(x => x.Name)).ToArray();
            _viewModel.RecordSubmissionReceipt(session.Id, labels, applied);
        }
        ContextWorkspace.Consume(session.Id, preview.Decisions);
        if (!steer)
        {
            if (ReferenceEquals(_nextTurnAgentOptions.GetValueOrDefault(session.Id), options))
                _nextTurnAgentOptions.Remove(session.Id);
            if (ReferenceEquals(_viewModel.ResumeFor(session.Id).Agents?.Profiles, applied)) _viewModel.SetAgentPlan(session.Id,null);
            foreach (var change in observed)
            {
                if (_queuedObserved.GetValueOrDefault(change.AgentId) == change) _queuedObserved.Remove(change.AgentId);
            }
            UpdateAttachmentsLabel();
            UpdateDraftPreview();
        }
    }

    private string DraftWithAgents(string draft, IReadOnlyList<AgentProfile> agents,
        IReadOnlyList<ObservedAgentChange> observed, NextTurnAgentOptions? options = null)
    {
        if (options is not null)
        {
            draft += "\n\nAgent options for this turn";
            if (options.Name.Length > 0) draft += "\nMain agent: refer to yourself as " + options.Name + ".";
            if (options.RetireStale)
                draft += "\nBefore starting, close unused or stale subagent instances belonging to this chat using the available agent tools. Leave active agents, agents needed for the task, saved profiles, and other chats alone. Skip already closed or missing instances.";
        }
        if (agents.Count == 0 && observed.Count == 0) return draft;
        var updates = observed.Select(agent => $"Existing subagent: {agent.RuntimeName} ({agent.AgentId})"
            + (agent.Alias is null ? "" : $"\nLocal alias: {(agent.Alias.Length == 0 ? "cleared" : agent.Alias)}")
            + (agent.Notes is null ? "" : $"\nNotes: {(agent.Notes.Length == 0 ? "cleared" : agent.Notes)}"));
        return draft + "\n\nSubagents selected for this task\nUse these changes when coordinating the named subagents. Follow permissions and models available in the runtime.\n\n"
            + Operations.AgentInstructions(agents,CurrentAgentPlan) + "\n" + string.Join("\n\n", updates);
    }

    private void ShowVault()
    {
        ShowTool(VaultTab);
        if (VaultTab.IsSelected && CenterTabs.Items.Contains(VaultTab)) ShowNavigation(true);
    }

    private void InitializeVault()
    {
        if (VaultTab.Content is null)
        {
            var pane = new VaultPane
            {
                RecommendMergeChoices = RecommendVaultMergeAsync,
                GitHubStore = FindGitHubCli() is { } gh ? new GitHubVaultStore(gh) : null
            };
            pane.AttachExcerptRequested += text => AttachExcerpt("Vault excerpt", $"Vantage Vault root: {VaultStore.Default().RootDirectory}\n\n{text}", "Selected in Vault");
            pane.ActivityRecorded += (name, detail) => _viewModel.RecordLocal("Vault", name, detail);
            pane.BindActivity(_viewModel.ActivityFeed);
            VaultTab.Content = pane;
        }
    }

    private void ShowProfiles() => ShowTool(ProfilesTab);

    private void OpenAgentStation(string action)
    {
        if (Application.Current is App app) app.RestoreWindow();
        if (action == "execution") { OpenOperations("Execution"); return; }
        ShowProfiles();
        if (ModuleContent(ProfilesTab) is AgentProfilesPane pane)
            pane.OpenDashboard(action == "new");
    }

    private void InitializeProfiles()
    {
        if (ProfilesTab.Content is null)
        {
            var pane = new AgentProfilesPane { SessionModel = _viewModel };
            pane.OperationsRequested += () => OpenOperations("Execution");
            pane.ProfilesRequested += PrepareAgents;
            pane.InspectRequested += id =>
            {
                if (_viewModel.ChildAgents.FirstOrDefault(agent => agent.Id == id) is { } agent)
                    OpenChildAgent_Click(new Button { Tag = agent },new RoutedEventArgs());
            };
            pane.ReadActivity = ReadAgentEvidenceAsync;
            pane.ObservedChangeRequested += change =>
            {
                if (_queuedObserved.TryGetValue(change.AgentId, out var previous))
                    change = change with { Alias = change.Alias ?? previous.Alias, Notes = change.Notes ?? previous.Notes };
                _queuedObserved[change.AgentId] = change;
                UpdateAttachmentsLabel();
                UpdateDraftPreview();
                ShowTool(ConversationTab);
                _viewModel.ReportStatus($"Changes for {change.RuntimeName} are ready to review.");
            };
            pane.SetObservedAgents(_viewModel.ChildAgents, _viewModel.ChildAgentActivity.ToDictionary(row => row.Session.Id, row => row.Status));
            ProfilesTab.Content = pane;
        }
    }

    private void ShowPlan() => ShowTool(PlanTab);

    private void InitializePlan()
    {
        if (PlanTab.Content is null)
        {
            var pane = new PlanPane();
            pane.CurrentGoalChanged += title =>
            {
                CurrentGoalLabel.Text = string.IsNullOrWhiteSpace(title)
                    ? _viewModel.SelectedSession?.Name ?? "Select a session" : title;
                ContextWorkspace.CapsuleGoal = title;
            };
            pane.SelectSession(PlanKey);
            PlanTab.Content = pane;
        }
    }

    private void Palette_Click(object sender, RoutedEventArgs e) => ShowPalette();
    private async void QuickOpen_Click(object sender, RoutedEventArgs e) => await QuickOpenAsync();

    private sealed record PaletteEntry(string Name, Func<Task> Run, string Shortcut = "", string Detail = "")
    {
        public override string ToString() => Name;
    }

    private PaletteEntry[] LocalCommands()
    {
        PaletteEntry Cmd(string title, Action action, string shortcut = "") =>
            new(title, () => { action(); return Task.CompletedTask; }, shortcut);
        PaletteEntry Tab(string title, TabItem tab) => Cmd(title, () => ShowTool(tab));
        return [
            Cmd("Settings", () => Settings_Click(this, new RoutedEventArgs()), "F8"),
            Cmd("Jimmy · ChatGPT Dot", ShowJimmy),
            Cmd("Party · host or join a private session", ShowParty),
            Cmd("Connect account panes", ShowAccountBridge),
            Cmd("Prompt queue and recipes", ShowPromptQueue),
            Cmd("Project preset and tasks", ShowProjectPreset),
            new("Copy recent local evidence into protected history", async () =>
            {
                var days = _viewModel.EvidenceDays;
                if (days == 0)
                {
                    _viewModel.ReportStatus("Enable In-memory session index and choose Protected local evidence days in Settings, then restart.");
                    return;
                }
                if (Confirm($"Copy up to 2,000 local build, test, Git, review, conflict and checkpoint summaries from the past {days} days for {CodexPaths.ProfileName}? This includes all projects in this profile. Summaries may contain sensitive text. Windows protects the copies. Original disk history is unchanged."))
                    await _viewModel.RestoreEvidenceAsync(true);
            }),
            Cmd("Operations and evidence", () => OpenOperations("Timeline")),
            Cmd("Execution map", () => OpenOperations("Execution")),
            Cmd("Context radar", () => OpenOperations("Context")),
            Cmd("One conversation pane · single chat", () => { SetPaneCount(1); ShowTool(ConversationTab); }),
            Cmd("Two conversation panes", () => { SetPaneCount(2); ShowTool(ConversationTab); }),
            Cmd("Three conversation panes", () => { SetPaneCount(3); ShowTool(ConversationTab); }),
            Cmd("Four conversation panes", () => { SetPaneCount(4); ShowTool(ConversationTab); }),
            Cmd("System instruments", ShowSystem),
            Cmd("Channels", () => Channels_Click(this, new RoutedEventArgs())),
            Cmd("File tree", () => Tree_Click(this, new RoutedEventArgs())),
            Cmd("Toggle menu", () => Menu_Click(this, new RoutedEventArgs())),
            Cmd("Toggle telemetry", ToggleInspectorRack),
            Cmd("Toggle lower instruments", ToggleDeck),
            Cmd("Toggle sidebar", () => SetNavigationWidth(ExplorerColumn.Width.Value > 0 ? 0 : _navigationWidth)),
            Cmd("Toggle bottom dock", () => SetBottomHeight(BottomDockRow.Height.Value > 0 ? 0 : _bottomHeight)),
            Cmd("New chat", () => NewSession_Click(this, new RoutedEventArgs())),
            new("New shell", NewShellCommandAsync),
            Cmd("Default layout", () => ApplyPreset("development")),
            Tab("Conversation", ConversationTab), Tab("Manual editor", EditorTab), Tab("Activity", ActivityTab),
            Tab("Context Engine", ContextTab), Cmd("Vault and notes", ShowVault),
            Cmd("Agent profiles and resource policies", ShowProfiles), Cmd("Goals and tasks", ShowPlan),
            Tab("All sessions", SessionsTab), Tab("Agent events", AgentsTab),
            Tab("Source control", GitTab), Tab("History search", HistorySearchTab), Tab("Terminal", TerminalTab),
            Tab("Browser", BrowserTab), Tab("Virtual machine", VirtualMachineTab),
            Tab("Resources", ResourcesTab), Tab("Usage", UsageTab),
            Cmd("Save workspace layout", SaveLayout), Cmd("Restore workspace layout", () => RestoreLayout()),
            Cmd("Toggle fullscreen", ToggleFullscreen, "F11"), Cmd("Reopen closed tab", ReopenModule, "Ctrl+Shift+T"),
            Tab("Diagnostics", DiagnosticsTab), new("Search project code", SearchProjectAsync, "Ctrl+Shift+F"),
            new("Quick open files and sessions", QuickOpenAsync, "Ctrl+P"), Cmd("File checkpoints", Checkpoints_Click),
            Cmd("Toggle dictation", ToggleDictation, "Ctrl+Alt+Space"),
            Cmd("Live monitor", () => Widget_Click(this, new RoutedEventArgs())),
            new("Refresh session records", _viewModel.RefreshAsync),
            new("Fork selected session…", ForkSelectedAsync),
            Cmd("Review uncertain delivery", ReviewUncertainDelivery),
            Cmd("Disconnect Codex", () => Disconnect_Click(this, new RoutedEventArgs())),
            Cmd("Toggle Windows startup", () => Startup_Click(this, new RoutedEventArgs()))
        ];
    }

    private void ShowPalette()
    {
        var commands = LocalCommands();
        var input = NewFinderInput("Filter commands");
        var options = NewFinderResults();
        var status = NewFinderStatus();
        var dialog = QuickPreview("Commands", input, options, status);
        void Filter()
        {
            var query = input.Text.Trim();
            options.ItemsSource = commands.Where(x => x.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || x.Shortcut.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            status.Text = options.Items.Count == 0 ? "No matching commands." : "";
            options.SelectedIndex = 0;
        }
        Filter();
        input.TextChanged += (_, _) => Filter();
        WireSelection(dialog, input, options);
        if (dialog.ShowDialog() == true && options.SelectedItem is PaletteEntry command) _ = InvokeFinderEntryAsync(command);
    }

    private async Task ForkSelectedAsync()
    {
        if (_viewModel.SelectedSession is not { } source) return;
        if (Confirm($"Create a separate Codex thread from {source.Name}? It will use the same working directory."))
            await _viewModel.ForkAsync(source);
    }

    private void Checkpoints_Click() =>
        ShowCheckpoints(new FileCheckpointStore(Path.Combine(CodexPaths.AppData, "checkpoints"),
            bytes => ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser),
            bytes => ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser)));

    private void ShowCheckpoints(FileCheckpointStore store)
    {
        if (_viewModel.SelectedSession is not { } session || _viewModel.ProjectDirectory is not { } root) return;
        var sets = new ComboBox { DisplayMemberPath = "Name", Margin = new Thickness(0, 7, 0, 7) };
        var files = new ListBox { Height = 165, DisplayMemberPath = "Path" };
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        var create = new Button { Content = "Choose files for checkpoint…", HorizontalAlignment = HorizontalAlignment.Left };
        var compare = new Button { Content = "Compare selected file…", IsEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        var other = new ComboBox { Margin = new Thickness(0,5,0,0), ToolTip = "Compare against another saved checkpoint or current disk" };
        var restore = new Button { Content = "Restore selected file…", IsEnabled = false, Margin = new Thickness(6,6,0,0) };
        var refresh = new Button { Content = "Refresh", Margin = new Thickness(6,6,0,0) };
        var actions = new WrapPanel { Children = { compare, refresh, restore } };
        var content = new StackPanel { Children = { create, sets, files, detail, other, actions } };
        var dialog = LocalDialog("File checkpoints", "", content);
        AutomationProperties.SetName(sets,"Saved checkpoint");
        AutomationProperties.SetName(files,"Checkpoint files");
        AutomationProperties.SetName(other,"Compare against");
        var committing = false;
        dialog.Closing += (_,e) => { if (committing) e.Cancel = true; };

        async Task List()
        {
            try
            {
                refresh.IsEnabled = create.IsEnabled = false;
                var prior = (sets.SelectedItem as CheckpointInfo)?.Id;
                sets.ItemsSource = null;
                var entries = await Task.Run(() => store.List(root));
                sets.ItemsSource = entries;
                sets.SelectedItem = entries.FirstOrDefault(x => x.Id == prior) ?? entries.FirstOrDefault();
                if (entries.Count == 0) detail.Text = "Choose files to save your first checkpoint.";
                other.Items.Clear(); other.Items.Add("Compare with disk");
                foreach (var entry in entries) other.Items.Add(new ComboBoxItem { Content = entry.Name, Tag = entry });
                other.SelectedIndex = 0;
            }
            catch (Exception ex) { detail.Text = ex.Message; }
            finally { refresh.IsEnabled = create.IsEnabled = true; }
        }
        dialog.Loaded += async (_, _) => await List();
        refresh.Click += async (_, _) => await List();
        sets.SelectionChanged += async (_, _) =>
        {
            files.ItemsSource = null;
            detail.Text = "";
            if (sets.SelectedItem is not CheckpointInfo checkpoint) return;
            try
            {
                var preview = await Task.Run(() => store.Preview(root, checkpoint.Id));
                if (sets.SelectedItem is CheckpointInfo selected && selected.Id == checkpoint.Id) files.ItemsSource = preview;
            }
            catch (Exception ex)
            {
                if (sets.SelectedItem is CheckpointInfo selected && selected.Id == checkpoint.Id) detail.Text = ex.Message;
            }
        };
        files.SelectionChanged += (_, _) =>
        {
            compare.IsEnabled = files.SelectedItem is CheckpointPreview { State: not "Unsupported" };
            restore.IsEnabled = files.SelectedItem is CheckpointPreview { State: "Changed", CurrentHash: not null };
            if (files.SelectedItem is CheckpointPreview item)
                detail.Text = $"Current state: {item.State}. Restore changes the existing file only.";
        };
        compare.Click += async (_, _) =>
        {
            if (sets.SelectedItem is not CheckpointInfo checkpoint || files.SelectedItem is not CheckpointPreview item) return;
            content.IsEnabled = false;
            try
            {
                var against = (other.SelectedItem as ComboBoxItem)?.Tag as CheckpointInfo;
                var versions = await Task.Run(() => store.ReadComparison(root, checkpoint.Id, item.Path));
                if (against is not null)
                {
                    var right = await Task.Run(() => store.ReadComparison(root, against.Id, item.Path));
                    versions = versions with { CurrentText = right.SavedText };
                }
                if (against != (other.SelectedItem as ComboBoxItem)?.Tag as CheckpointInfo) return;
                if (!dialog.IsVisible || _viewModel.SelectedSession?.Id != session.Id || _viewModel.ProjectDirectory != root
                    || sets.SelectedItem is not CheckpointInfo selected || selected.Id != checkpoint.Id
                    || files.SelectedItem is not CheckpointPreview displayed || displayed.Path != item.Path) return;
                var sideBySide = new Grid { Margin = new Thickness(14) };
                sideBySide.ColumnDefinitions.Add(new());
                sideBySide.ColumnDefinitions.Add(new());
                sideBySide.RowDefinitions.Add(new() { Height = GridLength.Auto });
                sideBySide.RowDefinitions.Add(new());
                AddVersion(checkpoint.Name, versions.SavedText, 0);
                AddVersion(against?.Name ?? "Current on disk", versions.CurrentText ?? "This file is missing.", 1);
                var comparison = new Window
                {
                    Owner = dialog, Title = $"Compare {item.Path}", Width = 920, Height = 530,
                    MinWidth = 420, MinHeight = 280, ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };
                WorkbenchDialogChrome.SetContent(comparison, sideBySide);
                comparison.ShowDialog();

                void AddVersion(string heading, string text, int column)
                {
                    var label = new TextBlock { Text = heading, FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(4, 0, 4, 6) };
                    var body = new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.NoWrap,
                        FontFamily = new System.Windows.Media.FontFamily("Cascadia Code, Consolas"), Margin = new Thickness(4, 0, 4, 0) };
                    System.Windows.Automation.AutomationProperties.SetLabeledBy(body, label);
                    Grid.SetColumn(label, column);
                    Grid.SetColumn(body, column);
                    Grid.SetRow(body, 1);
                    sideBySide.Children.Add(label);
                    sideBySide.Children.Add(body);
                }
            }
            catch (Exception ex) { detail.Text = ex.Message; }
            finally { content.IsEnabled = true; }
        };
        create.Click += async (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog { InitialDirectory = root, Multiselect = true, Title = "Select project text files" };
            if (picker.ShowDialog(dialog) != true) return;
            content.IsEnabled = false;
            try
            {
                if (_viewModel.SelectedSession?.Id != session.Id || _viewModel.ProjectDirectory != root) return;
                if (EditorPaneControl.HasUnsavedChanges && !Confirm("Unsaved editor changes will not be in this disk checkpoint. Continue?")) return;
                var name = DateTimeOffset.Now.ToString("G");
                var evidence = string.Join("\n", _viewModel.CurrentOperations()
                    .Where(row => row.Group is "Test" or "Build" or "Review" or "Git" or "FileChange" or "Agent").Take(12)
                    .Select(row => $"{row.At:u}  {row.Label}  {row.Id}"));
                var artifacts = ReportedArtifacts.Extract(_viewModel.ChatEvents).Take(8).Select(x => Path.GetFileName(x.Path)).ToArray();
                var checkpoint = await Task.Run(() => store.Create(root, name, picker.FileNames));
                _viewModel.RecordLocal("Checkpoint", "File checkpoint saved", $"{checkpoint.Id} · {checkpoint.FileCount} files\nLoaded evidence at capture\n{evidence}\nReported outputs · {string.Join(", ",artifacts)}", session.Id);
                sets.SelectedItem = null;
                await List();
            }
            catch (Exception ex) { detail.Text = ex.Message; }
            finally { content.IsEnabled = true; }
        };
        restore.Click += async (_, _) =>
        {
            if (sets.SelectedItem is not CheckpointInfo selectedCheckpoint
                || files.SelectedItem is not CheckpointPreview { State: "Changed", CurrentHash: { } expected } selectedFile) return;
            bool Ready()
            {
                if (_viewModel.SelectedSession?.Id == session.Id && _viewModel.ProjectDirectory == root &&
                    !_viewModel.HasActiveControlWork && !EditorPaneControl.HasUnsavedChanges &&
                    !EditorPaneControl.IsPathOpen(Path.Combine(root,selectedFile.Path))) return true;
                detail.Text = "Return to the original chat, finish active work, save edits and close the target file before restoring.";
                return false;
            }
            if (!Ready()) return;
            content.IsEnabled = false;
            try
            {
                var review = await Task.Run(() => store.ReviewRestore(root,selectedCheckpoint.Id,selectedFile));
                if (!dialog.IsVisible || !Ready()) return;
                var current = review.CurrentText!;
                int first = 0;
                while (first < current.Length && first < review.SavedText.Length && current[first] == review.SavedText[first]) first++;
                int start = Math.Max(0,first-180);
                var form = new StackPanel();
                form.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                    Text = $"{selectedFile.Path}\nRestore {selectedCheckpoint.Name} after saving a recovery checkpoint. Only this file will be replaced.\nExcerpts around the first difference at character {first+1}." });
                void Excerpt(string heading,string text)
                {
                    form.Children.Add(new TextBlock { Text = heading, Margin = new Thickness(0,6,0,2) });
                    var body = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                        Text = (start == 0 ? "" : "…") + text.Substring(start,Math.Min(1200,text.Length-start)) +
                            (text.Length-start > 1200 ? "…" : ""), Height = Math.Clamp((ActualHeight-340)/2,65,145),
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                    AutomationProperties.SetName(body,heading);
                    form.Children.Add(body);
                }
                Excerpt("Current on disk",current);
                Excerpt("After restore",review.SavedText);
                form.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                    Text = "Avoid external edits. If another version arrives during replacement, a local .recovery file may remain beside the target." });
                var confirmation = LocalDialog("Review checkpoint restore","Save recovery and restore",form);
                confirmation.Owner = dialog;
                if (confirmation.ShowDialog() != true || !Ready()) return;
                committing = true;
                var backup = await Task.Run(() => store.SaveBeforeRestore(root,selectedCheckpoint.Id,selectedFile));
                if (!Ready()) return;
                var result = await Task.Run(() => store.Restore(root, selectedCheckpoint.Id, selectedFile.Path, expected,selectedFile.SavedHash));
                _viewModel.RecordLocal(result == CheckpointRestore.Restored ? "Checkpoint" : "Conflict",
                    $"Restore {result.ToString().ToLowerInvariant()}", $"{selectedFile.Path}\nRecovery checkpoint · {backup.Id}", session.Id);
                _viewModel.ReportStatus($"Checkpoint restore · {result} · recovery saved as {backup.Name}");
                if (result == CheckpointRestore.Restored)
                {
                    committing = false;
                    dialog.Close();
                }
                else detail.Text = $"Restore stopped · {result}. Refresh and review the file again.";
            }
            catch (CheckpointRecoveryException ex)
            {
                _viewModel.RecordLocal("Conflict","Review the displaced file",ex.Message,session.Id);
                detail.Text = ex.Message;
                WorkbenchDialogChrome.Notice(dialog,"Check the restored file",ex.Message);
            }
            catch (Exception ex) { detail.Text = $"Restore stopped. {ex.Message}"; }
            finally { committing = false; content.IsEnabled = true; }
        };
        dialog.ShowDialog();
    }

    private async Task QuickOpenAsync()
    {
        var project = _viewModel.ProjectDirectory;
        var input = NewFinderInput("Find files or chats. Use note: or agent: to narrow results.");
        var options = NewFinderResults();
        var status = NewFinderStatus();
        var dialog = QuickPreview("Quick open", input, options, status);
        using var stop = new CancellationTokenSource();
        var sessions = _viewModel.Sessions.ToArray().Select(x => new PaletteEntry(x.Name, () =>
        {
            _viewModel.SelectedSession = x;
            ShowTool(ConversationTab);
            return Task.CompletedTask;
        }, "Chat", x.WorkingDirectory)).ToArray();
        var agents = _viewModel.ChildAgents.Select(agent => new PaletteEntry(agent.Name, () =>
            {
                OpenChildAgent_Click(new Button { Tag = agent }, new RoutedEventArgs());
                return Task.CompletedTask;
            }, "Subagent", agent.AgentPath ?? agent.Id)).ToArray();
        Task<IReadOnlyList<VaultNote>>? noteCatalog = null;
        IReadOnlyList<PaletteEntry> files = [];
        var fileStatus = project is null ? "" : "Reading project files…";
        async void Filter()
        {
            var query = input.Text.Trim();
            if (query.StartsWith("note:", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    options.ItemsSource = null;
                    status.Text = "Reading Vault notes…";
                    var notes = await (noteCatalog ??= Task.Run(() => VaultWorkspace.Default().BrowseNotes(stop.Token), stop.Token));
                    if (stop.IsCancellationRequested || query != input.Text.Trim()) return;
                    options.ItemsSource = VaultStore.Search(notes, query[5..])
                        .Take(150).Select(note => new PaletteEntry(note.Title, () =>
                        {
                            ShowVault();
                            (ModuleContent(VaultTab) as VaultPane)?.OpenFromQuickFind(note.Id);
                            return Task.CompletedTask;
                        }, "Vault")).ToArray();
                    status.Text = options.Items.Count == 0 ? "No matching Vault notes." : "";
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { if (!stop.IsCancellationRequested) status.Text = ex.Message; }
            }
            else
            {
                var agentOnly = query.StartsWith("agent:", StringComparison.OrdinalIgnoreCase);
                options.ItemsSource = (agentOnly ? agents : sessions.Concat(files))
                    .Where(x => x.Name.Contains(agentOnly ? query[6..].Trim() : query, StringComparison.OrdinalIgnoreCase)
                        || x.Detail.Contains(agentOnly ? query[6..].Trim() : query, StringComparison.OrdinalIgnoreCase)).Take(150).ToArray();
                status.Text = agentOnly ? options.Items.Count == 0 ? "No matching subagents in this chat." : ""
                    : fileStatus.Length > 0 ? fileStatus : options.Items.Count == 0 ? "No matching files or chats." : "";
            }
            options.SelectedIndex = 0;
        }
        Filter();
        input.TextChanged += (_, _) => Filter();
        WireSelection(dialog, input, options);
        dialog.Loaded += async (_, _) =>
        {
            if (project is null || !Directory.Exists(project)) return;
            try
            {
                var result = await _codeSearch.ListFilesAsync(project, stop.Token);
                if (stop.IsCancellationRequested) return;
                files = result.Files.Select(path => new PaletteEntry(path, async () =>
                {
                    ShowTool(EditorTab);
                    await EditorPaneControl.OpenFileAsync(Path.Combine(project, path));
                }, "File")).ToArray();
                fileStatus = result.Error ?? (result.Truncated ? "File list capped. Refine the query with project code search." : "");
                Filter();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { fileStatus = ex.Message; Filter(); }
        };
        var open = dialog.ShowDialog() == true;
        await stop.CancelAsync();
        if (open && options.SelectedItem is PaletteEntry selected) await InvokeFinderEntryAsync(selected);
    }

    private Task SearchProjectAsync()
    {
        _projectSearchPane ??= CreateProjectSearchPane();
        ShowNavigationTool(_projectSearchPane, "code-search");
        Dispatcher.InvokeAsync(() => { _projectSearchInput?.Focus(); _projectSearchInput?.SelectAll(); });
        return Task.CompletedTask;
    }

    private UIElement CreateProjectSearchPane()
    {
        var input = _projectSearchInput = NewFinderInput("Search project files");
        var regex = new CheckBox { Content = "Regular expression", Margin = new Thickness(1, 0, 0, 5) };
        var status = NewFinderStatus();
        var results = NewFinderResults();
        results.MaxHeight = double.PositiveInfinity;
        var excerpt = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 90, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var attach = new Button { Content = "Attach selected text", IsEnabled = false, Margin = new Thickness(0, 4, 0, 4) };
        string excerptLabel = "";
        results.SelectionChanged += (_, _) =>
        {
            var entry = results.SelectedItem as PaletteEntry;
            var detail = entry?.Detail ?? "";
            excerpt.Text = detail[..Math.Min(detail.Length, 24000)];
            excerptLabel = entry?.Name ?? "";
            attach.IsEnabled = excerpt.Text.Length > 0;
        };
        attach.Click += (_, _) => AttachExcerpt(excerptLabel, excerpt.SelectedText.Length > 0 ? excerpt.SelectedText : excerpt.Text,
            "Selected project code search result");
        var preview = new StackPanel { Children = { new TextBlock { Text = "Result preview" }, excerpt, attach } };
        DockPanel.SetDock(preview, Dock.Bottom);
        var header = new TextBlock { Text = "Search project code", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        var top = new StackPanel { Children = { header, input, regex, status } };
        var pane = new DockPanel { Margin = new Thickness(9), Children = { top, preview, results } };
        DockPanel.SetDock(top, Dock.Top);
        CancellationTokenSource? pending = null;

        async void Search(object? sender, EventArgs args)
        {
            pending?.Cancel();
            results.ItemsSource = null;
            status.Text = _viewModel.ProjectDirectory is null ? "Choose a project to search its files." : "";
            if (_viewModel.ProjectDirectory is not { } project || string.IsNullOrWhiteSpace(input.Text)) return;
            using var cancellation = new CancellationTokenSource();
            pending = cancellation;
            var query = input.Text;
            var pattern = regex.IsChecked == true;
            try
            {
                await Task.Delay(180, cancellation.Token);
                status.Text = "Searching…";
                var result = await _codeSearch.SearchAsync(project, query, pattern, cancellation.Token);
                if (cancellation.IsCancellationRequested) return;
                results.ItemsSource = result.Matches.Select(match => new PaletteEntry($"{match.Path}:{match.Line}", async () =>
                {
                    ShowTool(EditorTab);
                    if (pane.IsVisible) MarkDestination("code-search");
                    await EditorPaneControl.OpenFileAsync(Path.Combine(project, match.Path), match.Line);
                }, Detail: match.Text.Trim())).ToArray();
                results.SelectedIndex = 0;
                status.Text = result.Error ?? (result.Truncated ? $"Showing {result.Matches.Count} matches. Refine the query for more." :
                    result.Matches.Count == 0 ? "No matching code." : "");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!cancellation.IsCancellationRequested) status.Text = ex.Message; }
            finally { if (ReferenceEquals(pending, cancellation)) pending = null; }
        }

        input.TextChanged += Search;
        regex.Checked += Search;
        regex.Unchecked += Search;
        _viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.ProjectDirectory)) Search(null, args);
        };
        Search(null, EventArgs.Empty);
        results.MouseDoubleClick += (_, _) =>
        {
            if (results.SelectedItem is PaletteEntry entry) _ = InvokeFinderEntryAsync(entry);
        };
        results.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && results.SelectedItem is PaletteEntry entry)
            { e.Handled = true; _ = InvokeFinderEntryAsync(entry); }
        };
        return pane;
    }

    private Window QuickPreview(string title, TextBox input, ListBox results, TextBlock status)
    {
        var heading = new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 7) };
        var frame = new ConsoleFrame { Padding = new Thickness(12), BorderThickness = new Thickness(1),
            Child = new StackPanel { Children = { heading, input, results, status } } };
        frame.SetResourceReference(Border.BackgroundProperty, "Panel");
        frame.SetResourceReference(Border.BorderBrushProperty, "Line");
        return new Window
        {
            Owner = this, Title = title, Width = Math.Clamp(ActualWidth - 34, 340, 545), SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
            ShowInTaskbar = false, Content = frame
        };
    }

    private static TextBox NewFinderInput(string label)
    {
        var input = new TextBox { Margin = new Thickness(0, 0, 0, 6), ToolTip = label };
        AutomationProperties.SetName(input, label);
        return input;
    }

    private static TextBlock NewFinderStatus()
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(2, 4, 0, 2) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        return status;
    }

    private ListBox NewFinderResults()
    {
        var row = new FrameworkElementFactory(typeof(DockPanel));
        var shortcut = BoundText(nameof(PaletteEntry.Shortcut));
        shortcut.SetValue(DockPanel.DockProperty, Dock.Right);
        shortcut.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 0, 0, 0));
        shortcut.SetValue(TextBlock.ForegroundProperty, FindResource("Muted"));
        row.AppendChild(shortcut);
        var text = new FrameworkElementFactory(typeof(StackPanel));
        text.AppendChild(BoundText(nameof(PaletteEntry.Name)));
        var detail = BoundText(nameof(PaletteEntry.Detail));
        detail.Name = "Detail";
        detail.SetValue(TextBlock.ForegroundProperty, FindResource("Muted"));
        detail.SetValue(TextBlock.FontSizeProperty, 11d);
        text.AppendChild(detail);
        row.AppendChild(text);
        var template = new DataTemplate { VisualTree = row };
        var singleLine = new DataTrigger { Binding = new Binding(nameof(PaletteEntry.Detail)), Value = "" };
        singleLine.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed, "Detail"));
        template.Triggers.Add(singleLine);
        var results = new ListBox { MaxHeight = 270, BorderThickness = new Thickness(0), ItemTemplate = template,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        ScrollViewer.SetHorizontalScrollBarVisibility(results, ScrollBarVisibility.Disabled);
        return results;

        static FrameworkElementFactory BoundText(string binding)
        {
            var label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetBinding(TextBlock.TextProperty, new Binding(binding));
            label.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            return label;
        }
    }

    private async Task InvokeFinderEntryAsync(PaletteEntry entry)
    {
        try { await entry.Run(); }
        catch (Exception ex) { _viewModel.ReportStatus(ex.Message); }
    }

    private static void WireSelection(Window dialog, TextBox input, ListBox list)
    {
        dialog.Loaded += (_, _) => input.Focus();
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            dialog.DialogResult = false;
        };
        WireFinderResults(dialog, list, _ => dialog.DialogResult = true);
    }

    private static void WireFinderResults(UIElement scope, ListBox list, Action<PaletteEntry> invoke)
    {
        scope.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && list.SelectedItem is PaletteEntry selected)
            {
                e.Handled = true;
                if (!e.IsRepeat) invoke(selected);
            }
            if (e.Key is not (Key.Up or Key.Down) || list.Items.Count == 0) return;
            e.Handled = true;
            list.SelectedIndex = Math.Clamp(list.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, list.Items.Count - 1);
            list.ScrollIntoView(list.SelectedItem);
        };
        list.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source ||
                ItemsControl.ContainerFromElement(list, source) is not ListBoxItem { DataContext: PaletteEntry selected }) return;
            list.SelectedItem = selected;
            e.Handled = true;
            invoke(selected);
        };
    }

    private async void Workspace_KeyDown(object sender, KeyEventArgs e)
    {
        if (EditorPaneControl.IsKeyboardFocusWithin || TerminalPaneControl.IsKeyboardFocusWithin) return;
        if (HandleStationKey(e)) return;
        var matches = Keyboard.Modifiers;
        if (e.Key == Key.P && matches == (ModifierKeys.Control | ModifierKeys.Shift))
        { e.Handled = true; ShowPalette(); }
        else if (e.Key == Key.F && matches == (ModifierKeys.Control | ModifierKeys.Shift))
        { e.Handled = true; await SearchProjectAsync(); }
        else if (e.Key == Key.P && matches == ModifierKeys.Control)
        { e.Handled = true; await QuickOpenAsync(); }
        else if (e.Key == Key.T && matches == (ModifierKeys.Control | ModifierKeys.Shift))
        { e.Handled = true; ReopenModule(); }
        else if (e.Key == Key.F12 && matches == (ModifierKeys.Control | ModifierKeys.Shift))
        { e.Handled = true; if (!e.IsRepeat) await ArrangeAccountsAsync(); }
        else if (e.Key == Key.F11 && matches == ModifierKeys.None)
        { e.Handled = true; ToggleFullscreen(); }
        else if ((e.Key == Key.Space || e.SystemKey == Key.Space) && matches == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            e.Handled = true;
            if (!e.IsRepeat) ToggleDictation();
        }
        else if (e.Key == Key.Escape && _microphone?.IsListening == true)
        {
            e.Handled = true;
            if (_dictationTranscribing) CancelDictation();
            else StopDictation();
        }
    }


    private void Dictation_Click(object sender, RoutedEventArgs e)
    {
        if (_dictationTranscribing) CancelDictation();
        else if (_microphone?.IsListening == true) StopDictation();
        else StartDictation(useFocusedField: false);
    }

    private void ToggleDictation()
    {
        if (_dictationTranscribing) CancelDictation();
        else if (_microphone?.IsListening == true) StopDictation();
        else StartDictation(useFocusedField: true);
    }

    private void StartDictation(bool useFocusedField)
    {
        _dictationSession = _viewModel.SelectedSession?.Id;
        _dictationTarget = useFocusedField && Keyboard.FocusedElement is TextBox { IsReadOnly: false } field
            && !ReferenceEquals(field, PromptField) ? field : null;
        if (_dictationSession is null && _dictationTarget is null)
        {
            _viewModel.ReportStatus("Open a chat or focus a text field to dictate.");
            return;
        }

        _spokenText.Clear();
        _microphone ??= new LocalDictation(BufferDictation, OnDictationStopped, DictationWaveform.PushLevel, OnDictationTranscribing);
        try
        {
            _microphone.Start(_preferences.DictationProvider, _preferences.DictationLanguage);
            DictationWaveform.Clear();
            DictationWaveform.Visibility = Visibility.Visible;
            FinishDictationButton.Content = "●  Finish dictation";
            FinishDictationButton.IsEnabled = true;
            FinishDictationButton.Visibility = Visibility.Visible;
            SetDictationIcon(DictationIconState.Recording);
            MicrophoneButton.ToolTip = "Finish dictation and add it to your draft";
            AutomationProperties.SetName(MicrophoneButton, "Finish dictation");
            _viewModel.ReportStatus($"Recording locally · {_microphone.EngineLabel}");
        }
        catch (Exception ex) { OnDictationStopped(ex.Message); }
    }

    private void OnDictationTranscribing()
    {
        _dictationEnding = true;
        _dictationTranscribing = true;
        DictationWaveform.Clear();
        DictationWaveform.Visibility = Visibility.Collapsed;
        FinishDictationButton.Content = "Cancel transcription";
        SetDictationIcon(DictationIconState.Cancel);
        MicrophoneButton.ToolTip = "Cancel transcription";
        AutomationProperties.SetName(MicrophoneButton, "Cancel transcription");
        _viewModel.ReportStatus("Transcribing locally with Whisper…");
    }
    private void BufferDictation(string text)
    {
        if (_spokenText.Length >= 30_000) return;
        if (_spokenText.Length > 0) _spokenText.Append(' ');
        _spokenText.Append(text.AsSpan(0, Math.Min(text.Length, 30_000 - _spokenText.Length)));
    }

    private void StopDictation()
    {
        if (_microphone?.IsListening != true || _dictationEnding) return;
        _dictationEnding = true;
        try { _microphone.Stop(); }
        catch (Exception ex)
        {
            _microphone.Dispose();
            OnDictationStopped(ex.Message);
        }
    }

    private void CancelDictation()
    {
        if (_microphone?.IsListening != true) return;
        _microphone.Dispose();
        _spokenText.Clear();
        OnDictationStopped(null);
        _viewModel.ReportStatus("Dictation canceled.");
    }

    private void OnDictationStopped(string? error)
    {
        _dictationEnding = false;
        _dictationTranscribing = false;
        var text = _spokenText.ToString().Trim();
        _spokenText.Clear();
        if (_preferences.DictationCleanup && _dictationTarget is null)
            text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<=[\p{L}\p{N}]) +(?=[,!?\.](?:\s|$))", "");
        if (text.Length > 0)
        {
            if (_dictationTarget is { IsReadOnly: false } target)
            {
                var prefix = target.Text.Length > 0 && !char.IsWhiteSpace(target.Text[^1]) ? " " : "";
                var append = prefix + text;
                var remaining = target.MaxLength <= 0 ? append.Length : Math.Max(0, target.MaxLength - target.Text.Length);
                target.AppendText(append[..Math.Min(append.Length, remaining)]);
            }
            else _viewModel.AppendDictation(_dictationSession, text);
        }
        _dictationTarget = null;
        _dictationSession = null;
        DictationWaveform.Clear();
        DictationWaveform.Visibility = Visibility.Collapsed;
        FinishDictationButton.IsEnabled = true;
        FinishDictationButton.Visibility = Visibility.Collapsed;
        SetDictationIcon(DictationIconState.Idle);
        AutomationProperties.SetName(MicrophoneButton, "Dictate");
        MicrophoneButton.ToolTip = "Dictate locally (Ctrl+Alt+Space). Right-click for options.";
        _viewModel.ReportStatus(error is not null ? $"Dictation unavailable: {error}" :
            text.Length > 0 ? "Dictation added to your draft." : "No speech recognized.");
    }
}


