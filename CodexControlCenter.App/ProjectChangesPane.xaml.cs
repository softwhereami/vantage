using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class ProjectChangesPane : UserControl
{
    private readonly GitService _git = new();
    private readonly DispatcherTimer _update = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private CancellationTokenSource? _read;
    private string? _directory;
    public event Action<string>? FileRequested;

    public ProjectChangesPane()
    {
        InitializeComponent();
        RefreshButton.IsEnabled = false;
        _update.Tick += async (_, _) => { _update.Stop(); await ReadChangesAsync(); };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) ScheduleRefresh();
            else { _update.Stop(); _read?.Cancel(); }
        };
    }

    public void SetProject(string? directory)
    {
        if (string.Equals(_directory, directory, StringComparison.OrdinalIgnoreCase)) return;
        _read?.Cancel();
        _directory = directory;
        Files.ItemsSource = null;
        RefreshButton.IsEnabled = directory is not null;
        Summary.Text = directory is null ? "Choose a project to view changed files." : "Reading changed files…";
        ScheduleRefresh();
    }

    public void ScheduleRefresh()
    {
        if (!IsVisible || _directory is null) return;
        _update.Stop();
        _update.Start();
    }

    private async Task ReadChangesAsync()
    {
        if (_directory is not { } project) return;
        _read?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _read = cancellation;
        RefreshButton.IsEnabled = false;
        try
        {
            var repository = await _git.ReadRepositoryStatusAsync(project, cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            var selectedPath = (Files.SelectedItem as ChangeFile)?.FullPath;
            var files = repository.Files.Select(file => new ChangeFile(file, repository.Root)).ToArray();
            Files.ItemsSource = files;
            Files.SelectedItem = files.FirstOrDefault(file => file.FullPath == selectedPath);
            Summary.Text = files.Length == 0 ? "Working tree is clean." :
                $"{files.Length:N0} changed {(files.Length == 1 ? "file" : "files")}" + (repository.Incomplete ? " shown · Git output truncated" : "");
            Summary.ToolTip = repository.Root;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested) return;
            Files.ItemsSource = null;
            Summary.Text = ex.Message.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)
                ? "This folder is outside a Git repository." : "Could not read changed files.";
            Summary.ToolTip = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_read, cancellation))
            {
                _read = null;
                RefreshButton.IsEnabled = _directory is not null;
            }
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _update.Stop();
        await ReadChangesAsync();
    }

    private void Files_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OpenSelected();
    }

    private void Files_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Files, source) is ListBoxItem)
            OpenSelected();
    }

    private void OpenSelected()
    {
        if (Files.SelectedItem is not ChangeFile file) return;
        if (File.Exists(file.FullPath)) FileRequested?.Invoke(file.FullPath);
        else Summary.Text = "This file is unavailable in the working tree.";
    }

    private sealed class ChangeFile(GitFileStatus file, string root)
    {
        public string FullPath { get; } = System.IO.Path.GetFullPath(file.Path, root);
        public string Path => file.OriginalPath is { } original ? $"{original} → {file.Path}" : file.Path;
        public string Status => file.IsUntracked ? "??" : $"{file.Index}{file.Worktree}";
        public string StatusLabel => file.IsConflict ? "Conflict" : file.IsUntracked ? "Untracked" :
            file.IsStaged && file.IsUnstaged ? "Staged and unstaged" : file.IsStaged ? "Staged" : "Unstaged";
    }
}
