using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class GitWorkspace : UserControl
{
    private readonly GitService _git = new();
    private string? _directory;
    private GitRepositoryStatus? _repository;
    private CancellationTokenSource? _refreshCancellation;
    private bool _refreshing;
    private bool _mutationRunning;

    public event Action<Button>? GitHubLoginRequested;
    public event Action<Button>? GitHubSwitchRequested;
    public event Action<Button>? GitHubCredentialsRequested;
    public event Action<Button>? GitHubActivityRequested;
    public event Action<string>? RepositoryChanged;
    public event Action<string>? FileRequested;

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChangeRow { File: { } file } } && _repository is { } repo)
            FileRequested?.Invoke(System.IO.Path.Combine(repo.Root, file.Path));
    }

    public GitWorkspace()
    {
        InitializeComponent();
        SizeChanged += (_, _) => GitActions.MaxHeight = Math.Max(64, ActualHeight * .47);
        UpdateControls();
        IsVisibleChanged += (_, _) => { if (IsVisible) QueueRefresh(); };
    }

    public void SetProject(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) directory = null;
        if (string.Equals(_directory, directory, StringComparison.OrdinalIgnoreCase)) return;
        _refreshCancellation?.Cancel();
        _directory = directory;
        _repository = null;
        _refreshing = false;
        CommitMessage.Clear();
        Branch.Text = "";
        RepositoryPath.Text = directory ?? "";
        RepositoryPath.ToolTip = directory;
        Changes.ItemsSource = null;
        SetCommandOutput("");
        SetGitHubOutput("");
        ShowFeedback("");
        SetEmpty(directory is null ? "Choose a project to view Git changes." : "Reading Git status…");
        UpdateControls();
        if (IsVisible) QueueRefresh();
    }

    public void SetGitHubOutput(string? text)
    {
        GitHubOutput.Text = text ?? "";
        GitHubOutput.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void QueueRefresh() => Dispatcher.InvokeAsync(RefreshAsync);

    private async Task RefreshAsync()
    {
        if (_directory is not { } directory || _mutationRunning || _refreshing) return;
        await ReadStatusAsync(directory, clearFeedback: true);
    }

    private async Task ReadStatusAsync(string directory, bool clearFeedback)
    {
        _refreshCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _refreshCancellation = cancellation;
        _refreshing = true;
        if (clearFeedback)
        {
            ShowFeedback("");
            SetCommandOutput("");
        }
        if (_repository is null) SetEmpty("Reading Git status…");
        UpdateControls();
        try
        {
            var status = await _git.ReadRepositoryStatusAsync(directory, cancellation.Token);
            if (cancellation.IsCancellationRequested || _directory != directory) return;
            _repository = status;
            Branch.Text = status.Branch;
            Branch.ToolTip = status.Branch;
            RepositoryPath.Text = status.Root;
            RepositoryPath.ToolTip = status.Root;
            SetRows(status.Files);
            if (status.Incomplete) ShowFeedback("Git returned more paths than can be shown. Commit is unavailable here.", isError: true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested || _directory != directory) return;
            _repository = null;
            Branch.Text = "";
            Changes.ItemsSource = null;
            if (ex.Message.Contains("not a git repository", StringComparison.OrdinalIgnoreCase))
            {
                SetEmpty("Choose a Git repository in TREE to see its branches and changes.");
                ShowFeedback("");
                return;
            }
            SetEmpty("Git status unavailable.");
            ShowFeedback(string.IsNullOrWhiteSpace(ex.Message) ? "Git could not read this project." : ex.Message, isError: true);
        }
        finally
        {
            if (ReferenceEquals(_refreshCancellation, cancellation))
            {
                _refreshCancellation = null;
                _refreshing = false;
                UpdateControls();
            }
        }
    }

    private void SetRows(IReadOnlyList<GitFileStatus> files)
    {
        var rows = new List<ChangeRow>();
        AddGroup("Staged", files.Where(file => file.IsStaged), staged: true);
        AddGroup("Unstaged", files.Where(file => file.IsUnstaged), staged: false);
        AddGroup("Untracked", files.Where(file => file.IsUntracked), staged: false);
        Changes.ItemsSource = rows;
        SetEmpty(rows.Count == 0 ? "Working tree is clean." : "");

        void AddGroup(string name, IEnumerable<GitFileStatus> source, bool staged)
        {
            var items = source.Select(file => new ChangeRow(file, staged)).ToArray();
            if (items.Length == 0) return;
            rows.Add(new ChangeRow($"{name} ({items.Length})"));
            rows.AddRange(items);
        }
    }

    private void SetEmpty(string text)
    {
        Empty.Text = text;
        Empty.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateControls()
    {
        var idle = !_mutationRunning && !_refreshing;
        var ready = idle && _repository is not null;
        RefreshButton.IsEnabled = idle && _directory is not null;
        FetchButton.IsEnabled = PullButton.IsEnabled = PushButton.IsEnabled = ready;
        Changes.IsEnabled = ready;
        CommitBox.Visibility = _repository is null ? Visibility.Collapsed : Visibility.Visible;
        CommitMessage.IsEnabled = idle;
        var canCommit = _repository is { Incomplete: false } status &&
            !status.Files.Any(file => file.IsConflict) && status.Files.Any(file => file.IsStaged);
        var messageEntered = !string.IsNullOrWhiteSpace(CommitMessage.Text);
        CommitButton.IsEnabled = ready && canCommit && messageEntered;
        CommitButton.ToolTip = canCommit
            ? messageEntered ? "Commit all staged files" : "Enter a commit message"
            : "Stage changes and resolve any conflicts before committing";
    }

    private void ShowFeedback(string text, bool isError = false)
    {
        Feedback.Text = text;
        Feedback.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Feedback.SetResourceReference(TextBlock.ForegroundProperty, isError ? "Danger" : "Muted");
    }

    private void SetCommandOutput(string text)
    {
        CommandOutput.Text = text;
        CommandDetails.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        CommandDetails.IsExpanded = false;
    }

    private async Task RunOperationAsync(IReadOnlyList<string> arguments, string action, string success, string? commitMessage = null)
    {
        if (_mutationRunning || _refreshing || _repository is not { } repo || _directory is not { } directory) return;

        _mutationRunning = true;
        UpdateControls();
        ShowFeedback($"{action}…");
        SetCommandOutput("");
        try
        {
            var result = await _git.RunAsync(repo.Root, arguments);
            if (_directory == directory)
            {
                SetCommandOutput(string.Join("\n", new[] { result.Output.Trim(), result.Error.Trim() }
                    .Where(line => line.Length > 0)));
                if (result.Succeeded)
                {
                    if (commitMessage is not null && CommitMessage.Text.Trim() == commitMessage) CommitMessage.Clear();
                    ShowFeedback(success);
                }
                else
                {
                    var firstLine = result.Error.Split('\n', 2)[0].Trim();
                    ShowFeedback(firstLine.Length > 0 ? $"{action} failed. {firstLine}" : $"{action} failed.", isError: true);
                    CommandDetails.IsExpanded = CommandDetails.Visibility == Visibility.Visible;
                }
                await ReadStatusAsync(directory, clearFeedback: false);
            }
            if (result.Succeeded) RepositoryChanged?.Invoke(directory);
        }
        catch (Exception ex)
        {
            if (_directory == directory) ShowFeedback($"{action} failed. {ex.Message}", isError: true);
        }
        finally
        {
            _mutationRunning = false;
            UpdateControls();
            if (_directory is { } current && current != directory && IsVisible) await RefreshAsync();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void Sync_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string operation } || _repository is not { } repo) return;
        if (operation == "fetch")
            await RunOperationAsync(["fetch"], "Fetch", "Fetch complete.");
        else if (operation == "pull" && Confirm($"Fast-forward the current branch from its upstream?\n\n{repo.Root}") && ReferenceEquals(_repository, repo))
            await RunOperationAsync(["pull", "--ff-only"], "Pull", "Pull complete.");
        else if (operation == "push" && Confirm($"Push the current branch to its configured upstream?\n\n{repo.Root}") && ReferenceEquals(_repository, repo))
            await RunOperationAsync(["push"], "Push", "Push complete.");
    }

    private async void ChangeFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ChangeRow { File: { } file } row } ||
            _repository is null || !_repository.Files.Contains(file)) return;
        if (row.IsStaged)
            await RunOperationAsync(["--literal-pathspecs", "reset", "-q", "--", .. file.PathsFor(file.Index)],
                "Unstage", "Change unstaged.");
        else
            await RunOperationAsync(["--literal-pathspecs", "add", "-A", "--", .. file.PathsFor(file.Worktree)],
                "Stage", "Change staged.");
    }

    private void CommitMessage_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsInitialized) UpdateControls();
    }

    private async void Commit_Click(object sender, RoutedEventArgs e)
    {
        if (!CommitButton.IsEnabled) return;
        var text = CommitMessage.Text.Trim();
        await RunOperationAsync(["commit", "-m", text], "Commit", "Commit created.", text);
    }

    private bool Confirm(string message) => WorkbenchDialogChrome.Confirm(Window.GetWindow(this), "Git", message, "Continue");

    private void GitHubLogin_Click(object sender, RoutedEventArgs e) => GitHubLoginRequested?.Invoke((Button)sender);
    private void GitHubSwitch_Click(object sender, RoutedEventArgs e) => GitHubSwitchRequested?.Invoke((Button)sender);
    private void GitHubCredentials_Click(object sender, RoutedEventArgs e) => GitHubCredentialsRequested?.Invoke((Button)sender);
    private void GitHubActivity_Click(object sender, RoutedEventArgs e) => GitHubActivityRequested?.Invoke((Button)sender);

    private sealed class ChangeRow
    {
        private readonly char _state;

        public ChangeRow(string heading) => Heading = heading;

        public ChangeRow(GitFileStatus file, bool staged)
        {
            File = file;
            IsStaged = staged;
            _state = staged ? file.Index : file.Worktree;
            Path = _state is 'R' or 'C' && file.OriginalPath is { } original ? $"{original} → {file.Path}" : file.Path;
        }

        public GitFileStatus? File { get; }
        public string Heading { get; } = "";
        public string Path { get; } = "";
        public bool IsSection => File is null;
        public bool IsStaged { get; }
        public bool IsDeleted => _state == 'D';
        public bool IsConflict => File?.IsConflict == true;
        public string Action => IsStaged ? "Unstage" : "Stage";
        public string ActionDescription => $"{Action} {Path}";
        public string Kind => File?.IsConflict == true ? "Conflict" : _state switch
        {
            'M' => "Modified",
            'A' => "Added",
            'D' => "Deleted",
            'R' => "Renamed",
            'C' => "Copied",
            'T' => "Type changed",
            '?' => "New file",
            _ => "Changed"
        };
    }
}
