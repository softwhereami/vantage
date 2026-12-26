using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CodexControlCenter.Core;
using Microsoft.Win32;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private readonly ConversationPane _conversation = new();
    private readonly DispatcherTimer _resourceTimer = new();
    private readonly DispatcherTimer _agentTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly ObservableCollection<ActivityEvent> _agentTranscript = [];
    private CancellationTokenSource? _agentRead;
    private SessionInfo? _viewingAgent;
    private bool _agentLoading;
    private DateTime _agentLogWrite;
    private int _resourceMinutes = 1;
    private record Preferences(int ResourceMinutes = 1, bool AutoConnect = true,
        bool ReviewAttachments = true, bool FollowFiles = false, bool MonitorOnTop = false,
        bool AmbientMotion = false, bool AutoContinue = false, bool MonitorOnly = false,
        LocalDictationEngine DictationProvider = LocalDictationEngine.Automatic, string? DictationLanguage = "en",
        bool KeepBrowserOpen = true, string AccentPalette = "Console", StationOptions? Station = null,
        string DefaultAccess = "Project access", bool LastUsedModel = false, bool QuietAlerts = false, bool CompletionAlerts = true, bool ErrorAlerts = true, bool SeparateGitHub = false, bool TemporaryIndex = false, bool DictationCleanup = false, bool SystemAlerts = false, bool AlertSound = false, int EvidenceDays = 0);
    private Preferences _preferences = new();
    private string? _lastFollowedChange;
    private bool _fileFollowScheduled;
    private ActivityEvent? _visibleAlert;
    private readonly Dictionary<string, ObservedAgentChange> _queuedObserved = new(StringComparer.OrdinalIgnoreCase);

    private void InitializeExperience(bool startMonitoring)
    {
        ConversationHost.Content = _conversation;
        _conversation.ReviewCard += ReviewSessionWidget_Click;
        _conversation.PinCard += PinSessionWidget_Click;
        _conversation.EditAsNew += message =>
        {
            if (_viewModel.SelectedSession is not { } target || !_viewModel.IsThreadInSelectedChat(message.SessionId)) return;
            var draft = new TextBox { Text = message.Detail, AcceptsReturn = true, Height = 175,
                TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            if (LocalDialog("Edit as a new message · original stays unchanged", "Append to draft", new StackPanel { Children = { draft } }).ShowDialog() == true &&
                _viewModel.SelectedSession?.Id == target.Id && !string.IsNullOrWhiteSpace(draft.Text))
                _viewModel.PromptText += (_viewModel.PromptText.Length == 0 ? "" : "\n\n") +
                    $"Revised request (original {message.Timestamp:u})\n" + draft.Text;
        };
        _conversation.Bind(_viewModel.ChatEvents, _viewModel.ReadEventDetailsAsync, OpenConversationFile, ShowRecordedChanges,
            PreviewRecordedFileUndo, ResolvePreviewFile, QueueHandoff, RevealConversationFile);
        UsageHost.Content = new UsagePane(_viewModel);
        InitializeResourceShelf();
        _viewModel.AvailableModels.CollectionChanged += (_, _) =>
            LoadModelsButton.Visibility = _viewModel.AvailableModels.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        InitializeAlerts();
        _viewModel.ActivityFeed.CollectionChanged += (_, _) => ScheduleEditorFollow();
        _viewModel.ChildAgents.CollectionChanged += (_, _) =>
        {
            UpdateAttentionCount();
            if (ModuleContent(ProfilesTab) is AgentProfilesPane pane)
                pane.SetObservedAgents(_viewModel.ChildAgents, _viewModel.ChildAgentActivity.ToDictionary(row => row.Session.Id, row => row.Status));
        };
        _viewModel.ChildAgentActivity.CollectionChanged += (_, _) =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (ModuleContent(ProfilesTab) is AgentProfilesPane pane)
                    pane.SetObservedAgents(_viewModel.ChildAgents, _viewModel.ChildAgentActivity.ToDictionary(row => row.Session.Id, row => row.Status));
            }, System.Windows.Threading.DispatcherPriority.Background);
        };
        _agentTimer.Tick += async (_, _) => await RefreshAgentTranscriptAsync();
        _resourceTimer.Tick += async (_, _) => { if (ResourceViewIsVisible()) await ReloadSessionResourcesAsync(force: true); };
        ResourcesInspectorTab.IsVisibleChanged += async (_, _) =>
        {
            if (ResourcesShelfHost.IsVisible) await ReloadSessionResourcesAsync();
        };
        ResourcesShelfHost.IsVisibleChanged += async (_, _) =>
        {
            if (ResourcesShelfHost.IsVisible) await ReloadSessionResourcesAsync();
        };
        UpdateComposer();
        InitializeStation();
        if (!startMonitoring) { ApplyStation(); return; }
        try
        {
            if (File.Exists(PreferencesPath) && new FileInfo(PreferencesPath).Length < 8192)
                _preferences = System.Text.Json.JsonSerializer.Deserialize<Preferences>(File.ReadAllText(PreferencesPath)) ?? new();
            else if (File.Exists(ResourceIntervalPath) && int.TryParse(File.ReadAllText(ResourceIntervalPath), out var minutes)
                && minutes is 0 or 1 or 5 or 15 or 60)
                _preferences = _preferences with { ResourceMinutes = minutes };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        if (_preferences.TemporaryIndex) _viewModel.UseTemporaryIndex(_preferences.EvidenceDays);
        ApplyPreferences();
        Loaded += (_, _) => StartInstruments();
    }

    private void UpdateComposer()
    {
        var canStop = _viewModel.HasTurnToStop;
        StopChatButton.Visibility = canStop ? Visibility.Visible : Visibility.Collapsed;
        SendChatButton.Visibility = canStop ? Visibility.Collapsed : Visibility.Visible;
        SendChatButton.IsEnabled = (!string.IsNullOrWhiteSpace(_viewModel.PromptText) ||
            DraftImages(_viewModel.SelectedSession?.Id).Length > 0)
            && _viewModel.SelectedSession is not null && (!_viewModel.MonitorOnly || WorkspaceIntent.FromPrompt(_viewModel.PromptText).NavigationOnly)
            && !_viewModel.IsViewingSubagent;
        SendChatButton.ToolTip = _viewModel.MonitorOnly ? "Turn off Monitor only in Settings to send" : Options.CtrlEnter ? "Send (Ctrl+Enter)" : "Send (Enter)";
        _conversation.SetLiveResponse(canStop ? _viewModel.LiveResponse : null);
    }

    private async void Prompt_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
        {
            await PasteComposerMediaAsync(e);
            return;
        }
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        if (Options.CtrlEnter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        e.Handled = true;
        if (!e.IsRepeat) await ReviewSubmissionAsync(steer: _viewModel.HasTurnToStop);
    }

    private void UpdateAttachmentsLabel(int? count = null)
    {
        var textCount = count ?? _attachedTextCount;
        _attachedTextCount = textCount;
        ContextButton.Content = "+ Attach";
        var observed = ObservedForSelectedChat();
        var templates = TemplatesForSelectedChat();
        var agentCount = templates.Length + observed.Length;
        var optionsQueued = _viewModel.SelectedSession is { } chat && _nextTurnAgentOptions.ContainsKey(chat.Id);
        NextTurnAgentsButton.Content = optionsQueued ? "Agents set" : "Agents";
        NextTurnAgentsButton.IsEnabled = _viewModel.SelectedSession is { IsSubagent: false };
        var reviewCount = textCount + DraftImages(_viewModel.SelectedSession?.Id).Length + agentCount + (optionsQueued ? 1 : 0)
            + _viewModel.OutgoingResources(_viewModel.SelectedSession?.Id).Count;
        ReviewPromptButton.Visibility = reviewCount == 0 ? Visibility.Collapsed : Visibility.Visible;
        ReviewPromptButton.Content = $"Review · {reviewCount}";
        QueuedAgents.Visibility = agentCount == 0 ? Visibility.Collapsed : Visibility.Visible;
        var names = string.Join(", ", templates.Select(agent => agent.Name).Concat(observed.Select(agent => agent.RuntimeName)));
        QueuedAgents.Content = agentCount == 1 ? $"◈ {names} ×" : $"◈ {agentCount} subagents ×";
        QueuedAgents.ToolTip = $"Remove these profiles from the next message: {names}" +
            (CurrentAgentPlan is { } plan ? $"\nRequested concurrency · {plan.RequestedConcurrency}" : "");
    }

    private void ClearQueuedAgents_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedSession is { } selected) _viewModel.SetAgentPlan(selected.Id,null);
        foreach (var agent in ObservedForSelectedChat()) _queuedObserved.Remove(agent.AgentId);
        UpdateAttachmentsLabel();
        UpdateDraftPreview();
    }

    private void UpdateDraftPreview() =>
        ContextWorkspace.SetPrompt(DraftWithAgents(_viewModel.PromptText, TemplatesForSelectedChat(),
            ObservedForSelectedChat(), _viewModel.SelectedSession is { } chat ? _nextTurnAgentOptions.GetValueOrDefault(chat.Id) : null));

    private AgentPlan? CurrentAgentPlan => _viewModel.SelectedSession is { IsSubagent:false } selected
        ? _viewModel.ResumeFor(selected.Id).Agents : null;
    private AgentProfile[] TemplatesForSelectedChat() => CurrentAgentPlan?.Profiles ?? [];

    private ObservedAgentChange[] ObservedForSelectedChat() =>
        _queuedObserved.Values.Where(agent => _viewModel.IsSelectedAgent(agent.AgentId) &&
            _viewModel.ChildAgents.Any(a => a.Id == agent.AgentId && a.ParentThreadId == agent.ParentThreadId)).ToArray();

    private int _attachedTextCount;

    private void ChooseProject_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose the folder for this project" };
        if (_viewModel.ProjectDirectory is { } folder) picker.InitialDirectory = folder;
        if (picker.ShowDialog(this) != true) return;
        _viewModel.ChooseProjectFolder(picker.FolderName);
        ShowTool(EditorTab);
        ShowNavigation(filesOnly: true);
    }

    private void ResetProject_Click(object sender, RoutedEventArgs e) => _viewModel.ChooseProjectFolder(null);

    private void DismissAttention_Click(object sender, RoutedEventArgs e)
    {
        if (_visibleAlert is { } item) _viewModel.DismissAttention(item);
        UpdateAttentionCount();
    }

    private void UpdateAttentionCount()
    {
        UpdateQuestions();
        var current = ApprovalList.SelectedItem as PendingApproval;
        var pending = PendingApprovalsForSelectedChat();
        ApprovalList.ItemsSource = pending;
        ApprovalList.SelectedItem = pending.Contains(current) ? current : pending.FirstOrDefault();
        InlineApproval.Visibility = pending.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _visibleAlert = _viewModel.AttentionEvents.FirstOrDefault(item => item.Kind != "SubAgentActivity" &&
            (_viewModel.IsThreadInSelectedChat(item.SessionId) || item.SessionId == "control-center"));
        InlineAlertText.Text = _visibleAlert?.Title ?? "";
        InlineAlert.Visibility = _preferences.QuietAlerts || _visibleAlert is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshCompletedAgents();
    }

    private PendingApproval[] PendingApprovalsForSelectedChat() => _approvals
        .Where(item => IsSelectedApproval(item) && item.Connection.IsApprovalPending(item.Request)).ToArray();

    private bool IsSelectedApproval(PendingApproval item) =>
        _viewModel.OwnsSelectedConnection(item.Connection) && item.ThreadId is { } id && (_viewModel.IsThreadInSelectedChat(id) || _viewModel.IsSelectedAgent(id));

    private async void OpenConversationFile(string file, int line) =>
        await OpenConversationAttachmentAsync(file, line, reveal: false);

    private async void RevealConversationFile(string file) =>
        await OpenConversationAttachmentAsync(file, 1, reveal: true);

    private async Task OpenConversationAttachmentAsync(string file, int line, bool reveal)
    {
        if (IsManagedChatImage(file))
        {
            if (reveal) RevealSafeLocalFile(file);
            else OpenImageViewer(file);
            return;
        }
        var recordedRoot = _viewingAgent?.WorkingDirectory ?? _viewModel.SelectedSession?.WorkingDirectory;
        if (_viewModel.ProjectDirectory is not { } project || !IsLocalAttachmentPath(project) ||
            !TryProjectFile(file, recordedRoot, out var path))
        {
            if (!reveal && IsImageFile(file) && IsSafeLocalFile(file) &&
                WorkbenchDialogChrome.Confirm(this, "Open image",
                    $"This file is outside the project. Open it in the image viewer?\n\n{file}", "Open image"))
                OpenImageViewer(file);
            else if (reveal || !IsImageFile(file)) RevealExternalChatFile(file);
            else if (!IsSafeLocalFile(file)) _viewModel.ReportStatus("This image is unavailable as a local file.");
            return;
        }
        if (reveal) OpenProjectLocationInExplorer(path);
        else await OpenLocalMediaAsync(path, line, revealUnsupported: true);
    }

    private bool TryProjectFile(string file, string? recordedRoot, out string path, bool allowMissing = false)
    {
        path = "";
        var root = _viewModel.ProjectDirectory;
        if (root is null) return false;
        try
        {
            var basePath = recordedRoot is not null && Path.IsPathFullyQualified(recordedRoot) &&
                recordedRoot.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? recordedRoot : root;
            var candidate = Path.GetFullPath(file, basePath);
            var relative = Path.GetRelativePath(root, candidate);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return false;
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return false;
            var segmentPath = root;
            var attributes = FileAttributes.Directory;
            foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                segmentPath = Path.Combine(segmentPath, segment);
                try { attributes = File.GetAttributes(segmentPath); }
                catch (Exception error) when (allowMissing && error is FileNotFoundException or DirectoryNotFoundException)
                {
                    path = candidate;
                    return true;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
            }
            if ((attributes & FileAttributes.Directory) != 0) return false;
            path = candidate;
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    private void ScheduleEditorFollow()
    {
        if (_fileFollowScheduled) return;
        _fileFollowScheduled = true;
        Dispatcher.InvokeAsync(async () =>
        {
            _fileFollowScheduled = false;
            var newest = _viewModel.ActivityFeed.FirstOrDefault(item => item.Kind == "FileChange" && item.Detail.Length > 0)
                ?? _viewModel.FileEvents.FirstOrDefault();
            if (newest is null || newest.Id == _lastFollowedChange) return;
            if (FollowFiles.IsChecked != true || !EditorTab.IsSelected || !DevelopmentView.IsVisible
                || EditorPaneControl.HasUnsavedChanges || !_viewModel.IsThreadInSelectedChat(newest.SessionId)) return;
            if (!newest.TryGetEditedFile(out var file, out var line) ||
                !TryProjectFile(file, _viewModel.SelectedSession?.WorkingDirectory, out var path)) return;
            _lastFollowedChange = newest.Id;
            var chat = _viewModel.SelectedSession?.Id;
            var root = _viewModel.ProjectDirectory;
            await EditorPaneControl.OpenFileAsync(path, line, () => _viewModel.SelectedSession?.Id == chat
                && _viewModel.ProjectDirectory == root && EditorTab.IsSelected && FollowFiles.IsChecked == true);
        }, DispatcherPriority.Background);
    }

    private void ChildAgent_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { OpenChildAgent_Click(sender, e); e.Handled = true; }
    }

    private async void OpenChildAgent_Click(object sender, RoutedEventArgs e)
    {
        var agent = (sender as Button)?.Tag as SessionInfo
            ?? (ChildAgentList.SelectedItem as MainViewModel.AgentActivityRow)?.Session;
        if (agent is null || _viewingAgent?.Id == agent.Id || !_viewModel.IsSelectedAgent(agent.Id) ||
            !_viewModel.ChildAgents.Any(x => x.Id == agent.Id && x.LogPath == agent.LogPath && x.ParentThreadId == agent.ParentThreadId)) return;
        var transcript = new ConversationPane();
        transcript.Bind(_agentTranscript, _viewModel.ReadEventDetailsAsync, OpenConversationFile, ShowRecordedChanges,
            PreviewRecordedFileUndo, ResolvePreviewFile, QueueHandoff, RevealConversationFile);
        var page = new DockPanel { Margin = new Thickness(14) };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 7) };
        var back = new Button { Content = "Back to chat" };
        back.Click += (_, _) => ShowTool(ConversationTab);
        header.Children.Add(back);
        header.Children.Add(new TextBlock { Text = $"  {agent.Name}", VerticalAlignment = VerticalAlignment.Center, FontSize = 17 });
        DockPanel.SetDock(header, Dock.Top);
        page.Children.Add(header);
        page.Children.Add(transcript);
        ShowStandalone(page, "development");
        _viewingAgent = agent;
        _agentRead = new CancellationTokenSource();
        _agentLogWrite = DateTime.MinValue;
        _agentTimer.Start();
        await RefreshAgentTranscriptAsync();
    }

    private async Task RefreshAgentTranscriptAsync()
    {
        if (_agentLoading || _viewingAgent is not { } agent || _agentRead is not { } read) return;
        _agentLoading = true;
        try
        {
            var write = File.Exists(agent.LogPath) ? File.GetLastWriteTimeUtc(agent.LogPath) : DateTime.UnixEpoch;
            if (write == _agentLogWrite) return;
            var events = await _viewModel.ReadAgentActivityAsync(agent, read.Token);
            if (!ReferenceEquals(_agentRead, read) || read.IsCancellationRequested) return;
            _agentLogWrite = write;
            UpdateAgentRows(events);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { _viewModel.ReportStatus($"Subagent history could not be opened: {ex.Message}"); }
        finally { _agentLoading = false; }
    }

    private void UpdateAgentRows(IReadOnlyList<ActivityEvent> events)
    {
        if (_agentTranscript.Count > events.Count || !_agentTranscript.SequenceEqual(events.Take(_agentTranscript.Count)))
            _agentTranscript.Clear();
        foreach (var item in events.Skip(_agentTranscript.Count)) _agentTranscript.Add(item);
    }

    private void CloseAgentTranscript()
    {
        if (_viewingAgent is null) return;
        _viewingAgent = null;
        _agentTimer.Stop();
        _agentRead?.Cancel();
        _agentRead?.Dispose();
        _agentRead = null;
        _agentTranscript.Clear();
        ChildAgentList.SelectedItem = null;
    }

    private static string ResourceIntervalPath => Path.Combine(CodexPaths.AppData, "resource-refresh-minutes.txt");
    private static string PreferencesPath => Path.Combine(CodexPaths.AppData, "preferences.json");

    private string? PlanKey => _viewModel.SelectedSession?.Id ??
        (_viewModel.ProjectDirectory is { } folder ? "project:" + folder : null);

    private GitWorkspace CreateGitWorkspace()
    {
        var pane = new GitWorkspace();
        pane.SetProject(_viewModel.ProjectDirectory);
        pane.GitHubLoginRequested += button => GitHubLogin_Click(button, new RoutedEventArgs());
        pane.GitHubSwitchRequested += button => GitHubSwitch_Click(button, new RoutedEventArgs());
        pane.GitHubCredentialsRequested += button => GitHubSetupGit_Click(button, new RoutedEventArgs());
        pane.GitHubActivityRequested += button => GitHubActivity_Click(button, new RoutedEventArgs());
        pane.FileRequested += async file => await OpenConversationFileFromChangesAsync(file);
        pane.RepositoryChanged += directory => { if (_viewModel.ProjectDirectory == directory) _ = _viewModel.RefreshGitAsync(); };
        return pane;
    }

    private void Explorer_SelectForMenu(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(null, source) is TreeViewItem item) item.IsSelected = true;
    }

    private async void Explorer_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F2) return;
        e.Handled = true;
        await RenameProjectItemAsync();
    }

    private async void RenameProjectItem_Click(object sender, RoutedEventArgs e) => await RenameProjectItemAsync();

    private async Task RenameProjectItemAsync()
    {
        if (ExplorerTree.SelectedItem is not ProjectNode { IsPlaceholder: false } node ||
            _viewModel.ProjectDirectory is not { } root) return;
        var before = Path.TrimEndingDirectorySeparator(node.FullPath);
        var isRoot = string.Equals(before, Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase);
        if (Path.GetDirectoryName(before) is not { } parentPath) return;
        if (EditorPaneControl.IsPathOpen(before))
        {
            _viewModel.ReportStatus("Save and close files at this path before renaming it.");
            return;
        }
        var name = new TextBox { Text = node.Name, MaxLength = 200 };
        var dialog = LocalDialog("Rename " + (node.IsDirectory ? "folder" : "file"), "Rename",
            new StackPanel { Children = { name } });
        dialog.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        if (dialog.ShowDialog() != true) return;
        var next = name.Text.Trim();
        if (next == node.Name) return;
        if (next.Length == 0 || next.EndsWith('.') || next.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            _viewModel.ReportStatus("Enter a valid Windows file or folder name.");
            return;
        }

        var after = Path.Combine(parentPath, next);
        try
        {
            if (node.IsDirectory) Directory.Move(before, after);
            else File.Move(before, after);
            _viewModel.RegisterProjectRename(before, after, isRoot);
            if (!isRoot && FindProjectNode(_viewModel.ProjectRoots, parentPath) is { } parent)
                await parent.LoadChildrenAsync(refresh: true);
            _viewModel.ReportStatus($"Renamed to {next}.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { _viewModel.ReportStatus($"Could not rename: {error.Message}"); }
    }

    private static ProjectNode? FindProjectNode(IEnumerable<ProjectNode> nodes, string path)
    {
        foreach (var node in nodes)
        {
            if (string.Equals(node.FullPath, path, StringComparison.OrdinalIgnoreCase)) return node;
            if (node.IsDirectory && path.StartsWith(node.FullPath + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)) return FindProjectNode(node.Children, path);
        }
        return null;
    }

    private Point _explorerDragStart;

    private void Explorer_DragStart(object sender, MouseButtonEventArgs e) =>
        _explorerDragStart = e.GetPosition(ExplorerTree);

    private void Explorer_DragMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed ||
            ExplorerTree.SelectedItem is not ProjectNode { IsPlaceholder: false } node) return;
        var delta = e.GetPosition(ExplorerTree) - _explorerDragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var data = new DataObject(DataFormats.FileDrop, new[] { node.FullPath });
        data.SetData("CodexControlCenter.InternalFile", true);
        DragDrop.DoDragDrop(ExplorerTree, data, DragDropEffects.Copy);
    }

    private void RestartResourceTimer()
    {
        _resourceTimer.Stop();
        if (_resourceMinutes == 0) return;
        _resourceTimer.Interval = TimeSpan.FromMinutes(_resourceMinutes);
        _resourceTimer.Start();
    }

    private void ApplyPreferences()
    {
        _resourceMinutes = _preferences.ResourceMinutes is 0 or 1 or 5 or 15 or 60 ? _preferences.ResourceMinutes : 1;
        _viewModel.SetDefaultAccess(_preferences.DefaultAccess);
        _viewModel.MonitorOnly = _preferences.MonitorOnly;
        _viewModel.SetAutomaticConnection(_preferences.AutoConnect);
        FollowFiles.IsChecked = _preferences.FollowFiles;
        _viewModel.LastUsedModel = _preferences.LastUsedModel;
        _viewModel.AutoContinueLongChats = _preferences.AutoContinue;
        ApplyStation();
        EditorPaneControl.RefreshAccent();
        if (_widget is not null) _widget.Topmost = _preferences.MonitorOnTop;
        RestartResourceTimer();
    }

    private void SavePreferences(Preferences pending)
    {
        Directory.CreateDirectory(CodexPaths.AppData);
        var temporary = PreferencesPath + ".tmp";
        try
        {
            File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(pending));
            File.Move(temporary, PreferencesPath, overwrite: true);
            _preferences = pending;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

}
