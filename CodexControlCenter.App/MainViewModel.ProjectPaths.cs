using System.ComponentModel;
using System.IO;
using System.Windows;
using CodexControlCenter.Core;
using Microsoft.Data.Sqlite;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    private readonly ProjectPathChanges _projectPathChanges = new(ProjectPathChanges.DefaultPath);
    private ProjectPathTracking? _projectPathTracking;

    public void TrackProjectPathChanges()
    {
        var chatId = SelectedSession is { IsSubagent: false } session ? session.Id : null;
        var directory = ProjectDirectory;
        if (_projectPathTracking is { } tracking && tracking.ChatId == chatId
            && string.Equals(tracking.Root, directory, StringComparison.OrdinalIgnoreCase)) return;

        StopTrackingProjectPathChanges();
        if (chatId is not null && directory is not null) StartProjectPathTracking(chatId, directory);
    }

    public void RecordProjectFolderChange(string? oldDirectory, string? newDirectory)
    {
        if (SelectedSession is { IsSubagent: false } session && oldDirectory is not null && newDirectory is not null)
            RecordProjectPathChange(session.Id, oldDirectory, newDirectory, ProjectPathChangeKind.FolderOverride);
    }

    public ProjectPathChangeSnapshot PrepareProjectPathChanges(string chatId)
    {
        try { return _projectPathChanges.Prepare(chatId); }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            ReportStatus($"Could not read project path changes. {error.Message}");
            return new(chatId, "", []);
        }
    }

    public void ConsumeProjectPathChanges(ProjectPathChangeSnapshot snapshot)
    {
        try { _projectPathChanges.Consume(snapshot); }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        { ReportStatus($"Could not clear the accepted project path changes. {error.Message}"); }
    }

    public void StopTrackingProjectPathChanges()
    {
        var previous = _projectPathTracking;
        _projectPathTracking = null;
        previous?.Dispose();
    }

    private void StartProjectPathTracking(string chatId, string directory)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (!ProjectPathChanges.CanTrackFolder(root) || Application.Current is not { } app) return;
            var tracking = new ProjectPathTracking(chatId, root);
            _projectPathTracking = tracking;
            tracking.Tree = Watch(root, recursive: true, OnRename);
            if (Path.GetDirectoryName(root) is { } parent)
                tracking.Parent = Watch(parent, recursive: false, OnRootRename);

            void OnRename(object sender, RenamedEventArgs args)
            {
                if (!tracking.Stopped && HasRenamePair(args) && ProjectPathChanges.IsObservedRename(root, args.OldFullPath, args.FullPath))
                    QueueRename(args, ProjectPathChangeKind.Rename);
            }

            void OnRootRename(object sender, RenamedEventArgs args)
            {
                if (!tracking.Stopped && HasRenamePair(args) && string.Equals(args.OldFullPath, root, StringComparison.OrdinalIgnoreCase)
                    && ProjectPathChanges.CanTrackFolder(args.FullPath))
                    QueueRename(args, ProjectPathChangeKind.RootRename);
            }

            void QueueRename(RenamedEventArgs args, ProjectPathChangeKind kind)
            {
                var (before, after) = (args.OldFullPath, args.FullPath);
                _ = app.Dispatcher.InvokeAsync(() =>
                {
                    if (_lifetime.IsCancellationRequested) return;
                    RecordProjectPathChange(tracking.ChatId, before, after, kind);
                    if (kind == ProjectPathChangeKind.RootRename && ReferenceEquals(_projectPathTracking, tracking))
                        AdoptObservedRootRename(tracking.ChatId, before, after);
                });
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
        {
            StopTrackingProjectPathChanges();
            ReportStatus($"Could not watch project path changes. {error.Message}");
        }
    }

    private static bool HasRenamePair(RenamedEventArgs args) => !string.IsNullOrEmpty(args.OldName)
        && !string.IsNullOrEmpty(args.Name) && args.OldFullPath != args.FullPath;

    private static FileSystemWatcher Watch(string root, bool recursive, RenamedEventHandler renamed)
    {
        var watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
        };
        try
        {
            watcher.Renamed += renamed;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch { watcher.Dispose(); throw; }
    }

    public void RegisterProjectRename(string before, string after, bool root)
    {
        if (SelectedSession is { IsSubagent: false } session)
        {
            RecordProjectPathChange(session.Id, before, after,
                root ? ProjectPathChangeKind.RootRename : ProjectPathChangeKind.Rename);
            if (root) AdoptObservedRootRename(session.Id, before, after);
        }
        else if (root) ChooseProjectFolder(after);
    }

    private void RecordProjectPathChange(string chatId, string before, string after, ProjectPathChangeKind kind)
    {
        try { _projectPathChanges.Record(chatId, before, after, kind); }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (SelectedSession?.Id == chatId) ReportStatus($"Could not record a project path change. {error.Message}");
        }
    }

    private sealed class ProjectPathTracking(string chatId, string root) : IDisposable
    {
        private volatile bool _stopped;
        public bool Stopped => _stopped;
        public string ChatId { get; } = chatId;
        public string Root { get; } = root;
        public FileSystemWatcher? Tree { get; set; }
        public FileSystemWatcher? Parent { get; set; }

        public void Dispose()
        {
            _stopped = true;
            Tree?.Dispose();
            Parent?.Dispose();
        }
    }
}
