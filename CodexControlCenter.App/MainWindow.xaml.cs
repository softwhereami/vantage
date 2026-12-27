using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CodexControlCenter.Core;
using Microsoft.Win32;

namespace CodexControlCenter.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private readonly System.Collections.ObjectModel.ObservableCollection<PendingApproval> _approvals = [];
    private MonitorWidget? _widget;
    private string? _workspaceSessionId;

    public MainWindow() : this(startMonitoring: true) { }

    internal MainWindow(bool startMonitoring)
    {
        InitializeComponent();
        InitializeChannelClock();
        _conversation.PositionChanged += (end, offset) =>
        {
            if (_workspaceSessionId is { } id) _viewModel.StoreTranscriptPosition(id, end, offset);
        };
        SizeChanged += (_, _) => RequestScroll.MaxHeight = Math.Clamp(ActualHeight * .31, 146, 300);
        PromptField.Loaded += (_, _) => AlignPromptHint();
        PromptField.IsKeyboardFocusWithinChanged += (_, _) => AlignPromptHint();
        PromptField.TextChanged += (_, _) => { if (PromptField.Text.Length == 0) AlignPromptHint(); };
        ContextWorkspace.AttachmentsChanged += (chat, entries) =>
        {
            _viewModel.StoreAttachments(chat, entries);
            if (_viewModel.SelectedSession?.Id == chat) UpdateComposerFiles();
        };
        DataContext = _viewModel;
        _viewModel.ApprovalRequested += OnApprovalRequested;
        _viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainViewModel.ProjectDirectory))
            {
                TerminalPaneControl.WorkingDirectory = _viewModel.ProjectDirectory ??
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (SourceControlGitHost.Content is GitWorkspace git) git.SetProject(_viewModel.ProjectDirectory);
                if (_viewModel.SelectedSession is null && ModuleContent(PlanTab) is PlanPane projectPlan) projectPlan.SelectSession(PlanKey);
                BindSessionResources();
                if (ResourceViewIsVisible()) _ = ReloadSessionResourcesAsync();
            }
            if (change.PropertyName == nameof(MainViewModel.GitOutput) && SourceControlGitHost.Content is GitWorkspace sourceControl)
                sourceControl.SetGitHubOutput(_viewModel.GitOutput);
            if (change.PropertyName == nameof(MainViewModel.SelectedSession))
            {
                if (ModuleContent(ProfilesTab) is AgentProfilesPane studio) studio.ShowParentReport();
                var id = _viewModel.SelectedSession?.Id;
                if (ModuleContent(PlanTab) is null) CurrentGoalLabel.Text = _viewModel.SelectedSession?.Name ?? "Select a session";
                if (id != _workspaceSessionId)
                {
                    if (_viewingAgent is not null)
                    {
                        CloseAgentTranscript();
                        WorkspaceView.Content = new TextBlock { Text = "Chat changed. Choose an agent in the selected chat.", Margin = new Thickness(10) };
                    }
                    _workspaceSessionId = id;
                    if (ModuleContent(VaultTab) is VaultPane vault) vault.ResetActivityScope();
                    SelectPaneRecipient();
                    _lastFollowedChange = null;
                    FollowFiles.IsChecked = _controlledFollows.TryGetValue(id ?? "", out var followState)
                        ? followState.Enabled : _preferences.FollowFiles;
                    RefreshControlledFollowToggle();
                    ContextWorkspace.SelectSession(id, id is null ? null : _viewModel.ResumeFor(id).TextAttachments);
                    UpdateComposerFiles();
                    BindSessionResources();
                    UpdateComposerImages();
                    UpdateAttachmentsLabel();
                    if (ModuleContent(PlanTab) is PlanPane plan) plan.SelectSession(PlanKey);
                    var resume = id is null ? null : _viewModel.ResumeFor(id);
                    _conversation.ResetView(resume?.TranscriptEnd, resume?.TranscriptOffset ?? 0);
                    RecordedTurnFilter.SelectedIndex = 0;
                    QueueSessionWidgets();
                    UpdateAttentionCount();
                }
            }
            if (change.PropertyName == nameof(MainViewModel.PromptText)) UpdateDraftPreview();
            if (change.PropertyName == nameof(MainViewModel.HasTurnToStop)) UpdateChannelClock();
            if (change.PropertyName is nameof(MainViewModel.LiveResponse) or nameof(MainViewModel.HasTurnToStop)
                or nameof(MainViewModel.SelectedSession) or nameof(MainViewModel.MonitorOnly)
                or nameof(MainViewModel.PromptText)) UpdateComposer();
        };
        InitializeWorkspaceControls();
        InitializeLayout(restoreSaved: startMonitoring);
        InitializeExperience(startMonitoring);
        InitializePanes(startMonitoring);
        if (System.Windows.Application.Current is App app)
        {
            app.ShutdownGuard = CanExit;
            app.BeforeExitAsync = async () =>
            {
                _chatGptSignIn?.Cancel();
                if (_chatGptSignInTask is { } signIn) await signIn;
                CancelDictation();
                _resourceTimer.Stop();
                CloseAgentTranscript();
                await TerminalPaneControl.DisposeAsync();
                await _viewModel.CloseAsync();
            };
        }
        if (startMonitoring) Dispatcher.BeginInvoke(async () => await _viewModel.StartAsync());
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.RefreshAsync();

    private async void Search_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.SearchAsync();

    private async void IndexHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button) return;
        button.IsEnabled = false;
        try { await _viewModel.IndexHistoryAsync(); }
        finally { button.IsEnabled = true; }
    }

    private async void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await _viewModel.SearchAsync();
    }

    private async void SessionFilter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await _viewModel.RefreshAsync();
    }

    private async void Earlier_Click(object sender, RoutedEventArgs e) => await _viewModel.LoadEarlierAsync();
    private async void Bookmark_Click(object sender, RoutedEventArgs e) => await _viewModel.ToggleBookmarkAsync();

    private async void SessionProperties_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedSession is not { } session) return;
        var annotation = _viewModel.AnnotationFor(session.Id);
        var name = new TextBox { Text = annotation.DisplayName, MaxLength = SessionAnnotations.MaxNameLength };
        var notes = new TextBox
        {
            Text = annotation.Notes, MaxLength = SessionAnnotations.MaxNotesLength, AcceptsReturn = true,
            Height = 160, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var pinned = new CheckBox { Content = "Pin to top", IsChecked = annotation.Pinned, Margin = new Thickness(0, 8, 0, 0) };
        var archived = new CheckBox
        {
            Content = "Hide from default session list", IsChecked = annotation.Archived, Margin = new Thickness(0, 5, 0, 10)
        };
        var dialog = LocalDialog("Session properties", "Save", new StackPanel
        {
            Children = { new TextBlock { Text = "Local display name" }, name, pinned, archived,
                new TextBlock { Text = "Personal notes" }, notes }
        });
        if (dialog.ShowDialog() != true) return;
        try { await _viewModel.SaveAnnotationAsync(session.Id, new(name.Text, pinned.IsChecked == true, archived.IsChecked == true, notes.Text)); }
        catch (Exception ex) { _viewModel.ReportStatus($"Could not save session properties: {ex.Message}"); }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedSession is not { } session || sender is not Control exportControl) return;
        exportControl.IsEnabled = false;
        try
        {
            var previewText = await _viewModel.ExportPreviewAsync(session);
            var preview = new TextBox
            {
                Text = previewText, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                Height = 250, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            var dialog = LocalDialog("Export preview", "Choose format and location…", new StackPanel
            {
                Children = { new TextBlock
                {
                    Text = "Sample of recent events with credential redaction. Review the full export before sharing.",
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
                }, preview }
            });
            if (dialog.ShowDialog() != true) return;
            var save = new SaveFileDialog
            {
                FileName = "Vantage-session", AddExtension = true, OverwritePrompt = true,
                Filter = "Markdown (*.md)|*.md|JSON (*.json)|*.json|Searchable HTML (*.html)|*.html|ZIP (*.zip)|*.zip"
            };
            if (save.ShowDialog(this) == true)
                await _viewModel.ExportAsync(session, save.FileName, (ExportFormat)(save.FilterIndex - 1));
        }
        catch (Exception ex) { _viewModel.ReportStatus($"Could not export session: {ex.Message}"); }
        finally { exportControl.IsEnabled = true; }
    }

    private Window LocalDialog(string title, string action, StackPanel content)
    {
        var dialog = new Window
        {
            Owner = this, Title = title, Width = 530, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        content.Margin = new Thickness(14);
        WorkbenchDialogChrome.SetContent(dialog, content);
        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0)
        };
        var accept = new System.Windows.Controls.Button
        {
            Content = action, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(9, 4, 9, 4)
        };
        accept.Click += (_, _) => dialog.DialogResult = true;
        if (!string.IsNullOrWhiteSpace(action))
        {
            buttons.Children.Add(accept);
            content.Children.Add(buttons);
        }
        return dialog;
    }

    private async void HistoryResult_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: CodexControlCenter.Core.ActivityEvent item }) return;
        try
        {
            var full = await _viewModel.ReadEventDetailsAsync(item.Id, CancellationToken.None);
            var text = new TextBox { Text = full ?? item.Detail, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                Height = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            LocalDialog(item.Title, "", new StackPanel { Children = { text } }).ShowDialog();
        }
        catch (Exception error) { _viewModel.ReportStatus($"History could not open: {error.Message}"); }
    }

    private async void GitRefresh_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.RefreshGitAsync();

    private async void AccountLimitsRefresh_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.RefreshAccountLimitsAsync();

    private async void NewSession_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.CreateThreadAsync();

    private async void RecoverDraft_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.RecoverSelectedDraftAsync();

    private async void NewSessionInFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a project for the new Codex session" };
        if (_viewModel.ProjectDirectory is { } path) dialog.InitialDirectory = path;
        if (dialog.ShowDialog(this) == true) await _viewModel.CreateThreadAsync(dialog.FolderName);
    }

    private async void TakeOver_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.TakeOverSelectedAsync();

    private async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedControlBusy
            && !Confirm("Disconnect this chat? Check its transcript before resending an unconfirmed message. A running turn may stop.")) return;
        await _viewModel.DisconnectAsync();
        RemoveResolvedApprovals();
    }

    private async void SendPrompt_Click(object sender, RoutedEventArgs e) =>
        await ReviewSubmissionAsync(steer: _viewModel.HasTurnToStop);

    private async void Models_Click(object sender, RoutedEventArgs e) => await _viewModel.LoadModelsAsync();
    private async void Steer_Click(object sender, RoutedEventArgs e) => await ReviewSubmissionAsync(steer: true);

    private async void Interrupt_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.InterruptAsync();

    private bool CanExit()
    {
        if (_viewModel.HasUnconfirmedTurn)
        {
            if (!Confirm("Codex has not confirmed the last turn request. Exit and close the connection anyway?")) return false;
        }
        else if (_viewModel.HasActiveControlWork)
        {
            MessageBox.Show(this, "A Codex turn or connection request may still be running. Interrupt the turn or wait for it to finish before exiting.",
                "Vantage", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (TerminalPaneControl.HasRunningProcess && !Confirm("Exit and stop the integrated terminal shell?")) return false;
        if (!EditorPaneControl.HasUnsavedChanges) return true;
        if (!Confirm("Exit and discard unsaved editor changes?")) return false;
        EditorPaneControl.DiscardRecoveryForOpenDocuments();
        return true;
    }

    private void Diagnostics_Click(object sender, RoutedEventArgs e) =>
        DiagnosticsText.Text = _viewModel.GetDiagnostics();

    private async void OnApprovalRequested(CodexAppServerConnection connection, AppServerRequest request)
    {
        if (UserInputRequest.TryParse(request, out var question) && question is not null)
        {
            AddQuestion(connection, request, question);
            return;
        }
        if (!request.CanDecide)
        {
            try { await connection.RejectUnsupportedRequestAsync(request); }
            catch (Exception ex) { _viewModel.ReportStatus($"Could not reply to Codex: {ex.Message}"); return; }
            _viewModel.ReportStatus($"This client does not support {request.Method}.");
            return;
        }
        RemoveResolvedApprovals();
        _approvals.Add(new PendingApproval(connection, request));
        if (_viewModel.RequestOwner(connection) is { } owner)
            AddNotice(new(owner.Id,"Approval",owner.Name,"Codex",DateTimeOffset.Now,null,request));
        WatchRequests(connection);
        UpdateAttentionCount();
    }

    private void RemoveResolvedApprovals()
    {
        foreach (var item in _approvals.Where(x => !x.Connection.IsApprovalPending(x.Request)).ToArray())
            _approvals.Remove(item);
        UpdateAttentionCount();
    }

    private async void Approve_Click(object sender, RoutedEventArgs e) => await DecideApprovalAsync(true);
    private async void Decline_Click(object sender, RoutedEventArgs e) => await DecideApprovalAsync(false);

    private async Task DecideApprovalAsync(bool approve)
    {
        if (ApprovalList.SelectedItem is not PendingApproval item || !IsSelectedApproval(item)) return;
        if (!item.Connection.IsApprovalPending(item.Request)) { RemoveResolvedApprovals(); return; }
        try { await item.Connection.RespondApprovalAsync(item.Request, approve); }
        catch (Exception ex) { _viewModel.ReportStatus($"Could not reply to Codex: {ex.Message}"); }
        finally { RemoveResolvedApprovals(); }
    }

    private sealed record PendingApproval(CodexAppServerConnection Connection, AppServerRequest Request)
    {
        public string Title => Request.Method == "item/fileChange/requestApproval" ? "File changes" : "Command execution";
        public string? ThreadId => Get("threadId");
        public string Detail
        {
            get
            {
                var lines = new List<string>();
                Add("Command", Get("command"));
                Add("Working folder", Get("cwd"));
                Add("Reason", Get("reason"));
                Add("Permission", Get("grantRoot") ?? Get("permission"));
                var files = GetList("files");
                if (files.Count == 0) files = GetList("fileChanges");
                if (Request.Method == "item/fileChange/requestApproval")
                    lines.Add(files.Count == 0 ? "Affected files unavailable in this approval request." :
                        "Affected files:\n" + string.Join("\n", files.Select(path => "  · " + path)));
                return string.Join("\n", lines.DefaultIfEmpty(Title));
                void Add(string label, string? value) { if (!string.IsNullOrWhiteSpace(value)) lines.Add(label + ": " + value); }
            }
        }
        private List<string> GetList(string key)
        {
            if (Request.Parameters.ValueKind != JsonValueKind.Object || !Request.Parameters.TryGetProperty(key, out var value)) return [];
            if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString() : null).Where(path => !string.IsNullOrWhiteSpace(path)).Cast<string>().Take(32).ToList();
            return [];
        }
        private string? Get(string key) => Request.Parameters.ValueKind == JsonValueKind.Object
            && Request.Parameters.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
    }

    private void Startup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var enabled = WindowsStartup.IsEnabled;
            WindowsStartup.SetEnabled(!enabled);
            _viewModel.ReportStatus(enabled ? "Windows startup disabled." : "Vantage will start in the tray at Windows sign-in.");
        }
        catch (Exception ex) { _viewModel.ReportStatus($"Could not change Windows startup: {ex.Message}"); }
    }

    private void Widget_Click(object sender, RoutedEventArgs e)
    {
        if (_widget is { } existing) { existing.Activate(); return; }
        _widget = new MonitorWidget(_viewModel) { Topmost = _preferences.MonitorOnTop };
        _widget.MonitorAgents.OpenRequested += OpenAgentStation;
        if (_widget.FindName("MonitorUsage") is ContentControl { Content: UsagePane monitorUsage }) monitorUsage.ShowTokenDetails(Options.Details);
        _widget.AgentRequested += agent =>
        {
            if (Application.Current is App app) app.RestoreWindow();
            OpenChildAgent_Click(new Button { Tag = agent }, new RoutedEventArgs());
        };
        _widget.Closed += (_, _) => _widget = null;
        _widget.Show();
    }

    private void Dashboard_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is System.Windows.Controls.ListBox { SelectedItem: SessionInfo selected })
        {
            _viewModel.SelectedSession = selected;
            ShowTool(ConversationTab);
        }
    }
    private async void Explorer_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem { Header: ProjectNode node }) return;
        try { await node.LoadChildrenAsync(); }
        catch (IOException ex) { _viewModel.ReportStatus(ex.Message); }
    }

    private async void Explorer_DoubleClick(object sender, MouseButtonEventArgs e) => await OpenExplorerFileAsync();

    private async void OpenExplorerFile_Click(object sender, RoutedEventArgs e) => await OpenExplorerFileAsync();

    private async Task OpenExplorerFileAsync()
    {
        if (ExplorerTree.SelectedItem is not ProjectNode { IsDirectory: false, IsPlaceholder: false } node)
            return;
        await OpenLocalMediaAsync(node.FullPath);
    }

    private async void RefreshFiles_Click(object sender, RoutedEventArgs e)
    {
        var directory = ExplorerTree.SelectedItem is ProjectNode { IsDirectory: true } selected
            ? selected : _viewModel.ProjectRoots.FirstOrDefault();
        if (directory is null) return;
        try { await directory.LoadChildrenAsync(refresh: true); }
        catch (IOException ex) { _viewModel.ReportStatus(ex.Message); }
    }

    private async void Explorer_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent("CodexControlCenter.InternalFile")) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        foreach (var path in paths)
        {
            if (Directory.Exists(path)) _viewModel.ChooseProjectFolder(path);
            else if (File.Exists(path))
            {
                ShowTool(EditorTab);
                await EditorPaneControl.OpenFileAsync(path);
            }
        }
    }

    private async void GitFetch_Click(object sender, RoutedEventArgs e) =>
        await RunGitInSelectedProjectAsync(["fetch"]);

    private async void GitPull_Click(object sender, RoutedEventArgs e)
    {
        await RunGitInSelectedProjectAsync(["pull", "--ff-only"], "Fast-forward the current branch from its upstream?");
    }

    private async void GitPush_Click(object sender, RoutedEventArgs e)
    {
        await RunGitInSelectedProjectAsync(["push"], "Push the current branch to its configured upstream?");
    }

    private async void GitStage_Click(object sender, RoutedEventArgs e)
    {
        await RunGitInSelectedProjectAsync(["add", "--all"], "Stage every change in the repository?");
    }

    private async void GitCommit_Click(object sender, RoutedEventArgs e)
    {
        var message = _viewModel.GitCommitMessage.Trim();
        if (message.Length == 0)
        {
            MessageBox.Show("Enter a commit message first.", "Vantage");
            return;
        }
        await RunGitInSelectedProjectAsync(["commit", "-m", message],
            $"Commit all staged changes with this message?\n\n{message}");
    }

    private async Task RunGitInSelectedProjectAsync(IReadOnlyList<string> arguments, string? confirmation = null)
    {
        var directory = _viewModel.SelectedSession?.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(directory)) return;
        if (confirmation is not null && !Confirm($"{confirmation}\n\nProject folder\n{directory}")) return;
        await _viewModel.RunGitAsync(directory, arguments);
    }

    private string? SourceControlProfile => _preferences.SeparateGitHub ? Path.Combine(CodexPaths.AppData, "SourceControlGitHub") : null;

    private void GitHubLogin_Click(object sender, RoutedEventArgs e) =>
        StartGitHubCli(["auth", "login", "--web", "--hostname", "github.com"],
            "GitHub sign-in is for an account on github.com, not an individual Codex session. "
            + "Complete the browser flow in the opened console window.");

    private void GitHubSwitch_Click(object sender, RoutedEventArgs e) =>
        StartGitHubCli(["auth", "switch", "--hostname", "github.com"],
            "This changes the active GitHub account for github.com across projects. "
            + "Choose the account in the opened console window.");

    private void GitHubSetupGit_Click(object sender, RoutedEventArgs e)
    {
        if (SourceControlProfile is not null)
        {
            _viewModel.ReportStatus("Global Git credential configuration is unavailable in separate-profile mode.");
            return;
        }
        if (Confirm("Configure GitHub CLI as Git's credential helper for github.com? "
            + "This changes your Git credential helper configuration."))
            StartGitHubCli(["auth", "setup-git", "--hostname", "github.com"],
                "The opened console will show whether Git credential setup succeeded.");
    }

    private async void GitHubActivity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button || FindGitHubCli() is not { } path) return;
        button.IsEnabled = false;
        try { await _viewModel.RefreshGitHubAsync(path,SourceControlProfile); }
        finally { button.IsEnabled = true; }
    }

    private bool Confirm(string message) => WorkbenchDialogChrome.Confirm(this, "Vantage", message, "Continue");

    private void StartGitHubCli(IReadOnlyList<string> arguments, string explanation)
    {
        try
        {
            var path = FindGitHubCli();
            if (path is null)
            {
                WorkbenchDialogChrome.Notice(this, "GitHub", "Install GitHub CLI and restart Vantage to use this action.");
                return;
            }
            var profile = SourceControlProfile;
            var scope = profile is null ? explanation : $"Use the source control CLI profile for {CodexPaths.ProfileName}. The Vault profile stays separate.";
            if (!Confirm(scope + "\nGitHub CLI can save credentials in its configuration if the Windows credential store is unavailable. Continue?")) return;
            _viewModel.ReportStatus(scope);
            var start = new ProcessStartInfo(path) { UseShellExecute = true };
            if (profile is not null)
            {
                Directory.CreateDirectory(profile);
                GitHubRepositoryReader.SetInteractiveProfile(start,profile);
            }
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            Process.Start(start);
        }
        catch (Exception ex)
        {
            WorkbenchDialogChrome.Notice(this, "GitHub", $"Could not launch GitHub CLI: {ex.Message}");
        }
    }

    private static string? FindGitHubCli()
    {
        var userPath = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [];
        foreach (var directory in userPath)
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            var candidate = Path.Combine(directory, "gh.exe");
            if (File.Exists(candidate)) return candidate;
        }
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Packages");
        if (!Directory.Exists(packages)) return null;
        foreach (var directory in Directory.EnumerateDirectories(packages, "GitHub.cli_*"))
        {
            var candidate = Path.Combine(directory, "bin", "gh.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}


