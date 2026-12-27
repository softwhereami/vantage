using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    private readonly Dictionary<string, string> _chosenFolders = LoadFolders();
    private string _accessMode = "Project access";
    private string? _unassignedFolder;
    private string? _lastAutomaticConnection;
    private bool _monitoringStarted;
    private bool _connectionQueued;
    private static string FoldersPath => Path.Combine(CodexPaths.AppData, "project-folders.json");

    // Publish the entire branch at once. A transient empty tree would hide active
    // requests and rebuild Studio once per descendant on every catalog refresh.
    private sealed class AgentCollection<T> : ObservableCollection<T>
    {
        public void Replace(IReadOnlyList<T> rows)
        {
            if (this.SequenceEqual(rows)) return;
            CheckReentrancy();
            Items.Clear();
            foreach (var row in rows) Items.Add(row);
            OnPropertyChanged(new(nameof(Count)));
            OnPropertyChanged(new("Item[]"));
            OnCollectionChanged(new(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    private readonly AgentCollection<SessionInfo> _children = [];
    private readonly AgentCollection<AgentActivityRow> _activity = [];
    public ObservableCollection<SessionInfo> ChildAgents => _children;
    public ObservableCollection<AgentActivityRow> ChildAgentActivity => _activity;
    public ObservableCollection<ActivityEvent> ChatEvents { get; } = [];
    public ActivityEvent? LatestActivity { get; private set; }
    public bool IsViewingSubagent => SelectedSession?.IsSubagent == true;
    public bool ConnectOnSelection { get; set; } = true;

    private void QueueAutomaticConnection()
    {
        if (!_monitoringStarted || !ConnectOnSelection || MonitorOnly || _connectionQueued || IsConnectedToSelection ||
            SelectedSession is not { IsSubagent: false, LogPath.Length: > 0 } session ||
            session.Id == _lastAutomaticConnection) return;
        _connectionQueued = true;
        System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
        {
            _connectionQueued = false;
            if (!ConnectOnSelection || MonitorOnly || IsConnectedToSelection
                || SelectedSession is not { IsSubagent: false, LogPath.Length: > 0 } current
                || current.Id == _lastAutomaticConnection) return;
            _lastAutomaticConnection = current.Id;
            await TakeOverSelectedAsync();
        });
    }

    public void SetAutomaticConnection(bool enabled)
    {
        ConnectOnSelection = enabled;
        _lastAutomaticConnection = null;
        QueueAutomaticConnection();
    }
    public void AppendDictation(string? sessionId, string transcript)
    {
        static string Append(string draft, string text) =>
            draft + (draft.Length == 0 || char.IsWhiteSpace(draft[^1]) ? "" : " ") + text;
        if (SelectedSession?.Id == sessionId) PromptText = Append(PromptText, transcript);
        else SaveDraft(sessionId ?? "", Append(DraftFor(sessionId ?? ""), transcript));
    }
    private string _defaultAccess = "Project access";

    public void SetDefaultAccess(string access)
    {
        _defaultAccess = access is "Read only" or "Full access" ? access : "Project access";
        RestoreAccess();
    }

    private void RestoreAccess()
    {
        var saved = SelectedSession is { IsSubagent: false } chat ? ResumeFor(chat.Id).Access : null;
        Set(ref _accessMode, saved is "Read only" or "Project access" or "Full access"
            ? saved : _defaultAccess, nameof(AccessMode));
    }

    public string AccessMode
    {
        get => _accessMode;
        set
        {
            if (value is not ("Project access" or "Read only" or "Full access")) return;
            Set(ref _accessMode, value);
            if (SelectedSession is { IsSubagent: false } chat)
                UpdateResume(chat.Id, ResumeFor(chat.Id) with { Access = value });
        }
    }
    internal bool IsProjectChat(string id, string directory)
    {
        var chat = Sessions.FirstOrDefault(x => !x.IsSubagent && x.Id == id);
        if (chat is null) return false;
        var path = _chosenFolders.GetValueOrDefault(id) ?? chat.WorkingDirectory;
        return Path.IsPathFullyQualified(path) &&
            string.Equals(Path.TrimEndingDirectorySeparator(path),Path.TrimEndingDirectorySeparator(directory),StringComparison.OrdinalIgnoreCase);
    }

    public string? ProjectDirectory
    {
        get
        {
            if (SelectedSession is not { } session) return _unassignedFolder;
            var path = _chosenFolders.GetValueOrDefault(session.Id) ?? session.WorkingDirectory;
            return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? path : null;
        }
    }

    public void ChooseProjectFolder(string? directory)
    {
        var previous = SelectedSession is { } selected
            ? _chosenFolders.GetValueOrDefault(selected.Id) ?? selected.WorkingDirectory
            : _unassignedFolder;
        if (directory is not null && (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))) return;
        if (SelectedSession is not { } session) _unassignedFolder = directory;
        else
        {
            if (directory is null) _chosenFolders.Remove(session.Id);
            else _chosenFolders[session.Id] = Path.GetFullPath(directory);
            SaveChosenFolders();
        }
        RecordProjectFolderChange(previous, ProjectDirectory);
        ProjectChanged();
        _ = RefreshAsync();
    }

    private void AdoptObservedRootRename(string chat, string before, string after)
    {
        if (SelectedSession is not { } selected || selected.Id != chat || !Directory.Exists(after)) return;
        var configured = _chosenFolders.GetValueOrDefault(chat) ?? selected.WorkingDirectory;
        if (!string.Equals(Path.TrimEndingDirectorySeparator(configured), before, StringComparison.OrdinalIgnoreCase)) return;
        _chosenFolders[chat] = after;
        SaveChosenFolders();
        ProjectChanged();
    }

    private void SaveChosenFolders()
    {
        try
        {
            Directory.CreateDirectory(CodexPaths.AppData);
            File.WriteAllText(FoldersPath + ".tmp", JsonSerializer.Serialize(_chosenFolders));
            File.Move(FoldersPath + ".tmp", FoldersPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { ReportStatus($"Could not save project folder: {ex.Message}"); }
    }

    private static Dictionary<string, string> LoadFolders()
    {
        try
        {
            if (File.Exists(FoldersPath) && new FileInfo(FoldersPath).Length <= 512 * 1024)
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FoldersPath)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return [];
    }

    private void ProjectChanged()
    {
        var directory = ProjectDirectory;
        Changed(nameof(ProjectDirectory));
        ProjectRoots.Clear();
        if (directory is not null) ProjectRoots.Add(new ProjectNode(directory, true));
        GitOutput = "";
        GitCommitMessage = "";
        TrackProjectPathChanges();
        _ = RefreshGitAsync();
    }

    private void RefreshChildAgents()
    {
        var id = SelectedSession?.Id;
        var children = id is null ? [] : AgentLineage.Descendants(_discoveredSessions,PhysicalThreads(id));
        _children.Replace(children);
        RefreshChildAgentActivity();
    }

    // The requesting app-server connection must still be owned separately. Do not
    // use lineage to grant file access or redirect the selected composer.
    internal bool IsSelectedAgent(string id)
    {
        if (SelectedSession is null) return false;
        for (var hops = 0; hops < ChildAgents.Count; hops++)
        {
            var parent = ChildAgents.FirstOrDefault(agent => agent.Id == id)?.ParentThreadId;
            if (parent is null) return false;
            if (IsThreadInSelectedChat(parent)) return true;
            id = parent;
        }
        return false;
    }

    public sealed record AgentActivityRow(SessionInfo Session, string Status)
    {
        public override string ToString() => $"  └─ {Session.AgentNickname ?? Session.Name}  ·  {Session.AgentRole}  ·  {Status}";
    }

    private Dictionary<string,string> _agentDecisions = [];
    internal void UpdateAgentDecisions(IEnumerable<string> questions,IEnumerable<string> approvals)
    {
        var waiting = new Dictionary<string,string>();
        foreach (var thread in questions) waiting[thread] = "Question pending";
        foreach (var thread in approvals)
            waiting[thread] = waiting.ContainsKey(thread) && waiting[thread].StartsWith("Question", StringComparison.Ordinal)
                ? "Question and approval pending" : "Approval pending";
        if (_agentDecisions.Count == waiting.Count && waiting.All(entry => _agentDecisions.GetValueOrDefault(entry.Key) == entry.Value)) return;
        _agentDecisions = waiting;
        RefreshChildAgentActivity();
    }

    private void RefreshChildAgentActivity()
    {
        if (ChildAgents.Count == 0)
        {
            if (ChildAgentActivity.Count > 0) ChildAgentActivity.Clear();
            return;
        }
        var owner = SelectedSession?.Id;
        if (owner is null) { ChildAgentActivity.Clear(); return; }
        var parentIds = ChildAgents.Select(agent => agent.Id).ToHashSet(StringComparer.Ordinal);
        var statuses = ActivityFeed.Concat(_recentObservations.Values)
            .Where(item => item.Kind == "SubAgentActivity" && item.Detail.Length > 0 &&
                (IsInChat(owner,item.SessionId) || parentIds.Contains(item.SessionId)))
            .GroupBy(item => (item.SessionId,item.Detail))
            .ToDictionary(group => group.Key,group => group.MaxBy(x => x.Timestamp)!.Title);
        var uniquePaths = ChildAgents.Where(a => a.AgentPath is { Length: > 0 })
            .GroupBy(a => (a.ParentThreadId,a.AgentPath)).Where(g => g.Count()==1).Select(g => g.Key).ToHashSet();
        var rows = ChildAgents.Select(agent => new AgentActivityRow(agent,
            _agentDecisions.GetValueOrDefault(agent.Id) ?? statuses.GetValueOrDefault((agent.ParentThreadId!,agent.Id)) ??
            (uniquePaths.Contains((agent.ParentThreadId,agent.AgentPath)) ?
                statuses.GetValueOrDefault((agent.ParentThreadId!,agent.AgentPath!)) : null) ??
            $"Last recorded {agent.LastActivityAt.LocalDateTime:g}")).ToArray();
        _activity.Replace(rows);
    }

    public Task<string?> ReadEventDetailsAsync(string id, CancellationToken cancellationToken) =>
        _store.DetailAsync(id, cancellationToken);

    public async Task<IReadOnlyList<ActivityEvent>> ReadAgentActivityAsync(SessionInfo agent, CancellationToken cancellationToken)
    {
        if (!ChildAgents.Any(child => child.Id == agent.Id && child.LogPath == agent.LogPath)) return [];
        var records = await Task.Run(async () =>
        {
            if (File.Exists(agent.LogPath))
                await _store.ImportAsync(agent, _reader, cancellationToken);
            return await _store.RecentAsync(agent.Id, 300, cancellationToken);
        }, cancellationToken);
        if (!ChildAgents.Any(child => child.Id == agent.Id && child.LogPath == agent.LogPath)) return [];
        var live = _recentObservations.Values.Where(x => x.SessionId == agent.Id);
        var events = live.Concat(records).DistinctBy(x => x.Id).ToDictionary(x => x.Id);
        return events.Values.Where(x => !x.Id.EndsWith(":started",StringComparison.Ordinal) ||
                !events.ContainsKey(x.Id[..^8])).OrderBy(x => x.Timestamp).TakeLast(300).ToArray();
    }
}
