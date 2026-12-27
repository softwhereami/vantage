using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Security.Cryptography;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly RolloutReader _reader = new();
    private readonly SessionCatalog _catalog;
    private EventStore _store;
    private ProtectedEvidence? _evidence;
    private bool _memoryIndex;
    private string _evidenceStatus = "Off";
    internal int EvidenceDays => _evidence?.Days ?? 0;
    internal static ProtectedEvidence EvidenceFor(string database, int days, string profile)
    {
        var purpose = System.Text.Encoding.UTF8.GetBytes("Vantage · local evidence · " + profile);
        return new(database,days,plain => ProtectedData.Protect(plain,purpose,DataProtectionScope.CurrentUser),
            data => ProtectedData.Unprotect(data,purpose,DataProtectionScope.CurrentUser));
    }

    internal void UseTemporaryIndex(int evidenceDays = 0)
    {
        if (_monitoringStarted) throw new InvalidOperationException("Choose index mode before startup.");
        _store.Dispose();
        var database = Path.Combine(CodexPaths.AppData, "control-center.sqlite");
        _memoryIndex = true;
        _store = new EventStore(database,sessionOnly: true);
        _evidence = evidenceDays is 7 or 30 or 90 ? EvidenceFor(database,evidenceDays,CodexPaths.ProfileName) : null;
    }
    private readonly SessionAnnotations _annotations;
    private Dictionary<string, SessionAnnotation> _sessionAnnotations = [];
    private readonly GitService _git = new();
    private string? _selectAfterRefresh;
    private readonly CodexAccountUsageReader _accountUsage = new();
    private readonly string _home = CodexPaths.Home;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _changedLogs =
        new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private FileSystemWatcher? _archivedWatcher;
    private FileSystemWatcher? _registrationWatcher;
    private IReadOnlyList<SessionInfo> _discoveredSessions = [];
    private CancellationTokenSource? _loadCancellation;
    private int _watchWorker;
    private int _watchSignal;
    private SessionInfo? _selectedSession;
    private ActivityEvent? _selectedEvent;
    private string _selectedDetail = "Select an event to inspect its full recorded text.";
    private string _status = "Starting passive monitoring…";
    private string _searchText = "";
    private string _usageSource = "No recorded usage available";
    private string _fiveHour = "Unavailable";
    private string _weekly = "Unavailable";
    private string _context = "Unavailable";
    private string _tokens = "Unavailable";
    private string _statistics = "Select a session.";
    private string _turnSettings = "Model and reasoning effort unavailable";
    private int _historyLimit = 300;
    private string _gitStatus = "Select a session to inspect its repository.";
    private string _gitOutput = "";
    private string _gitCommitMessage = "";
    private string _accountLimits = "Refresh to read current account limits from Codex app-server.";
    private string _controlState = "Choose a chat to connect.";
    private string _promptText = "";
    private CodexModel? _promptModel;
    private string? _promptEffort;
    private bool _monitorOnly;
    private int _applicationAiRequests;
    private bool _isBusy;
    private bool _refreshPending;
    private bool _gitBusy;
    private bool _accountBusy;
    private bool _showArchived;
    private string _sessionFilter = "";

    public MainViewModel() : this(Path.Combine(CodexPaths.AppData, "chat-resume.dat")) { }

    internal MainViewModel(string resumePath)
    {
        ResumePath = resumePath;
        _continuations = ReadContinuations();
        LoadResume();
        InitializeSessionGroups();
        _catalog = new SessionCatalog(_reader, Path.Combine(CodexPaths.AppData, "registrations"));
        var database = Path.Combine(CodexPaths.AppData, "control-center.sqlite");
        _store = new EventStore(database);
        _annotations = new SessionAnnotations(database);
    }

    public ObservableCollection<SessionInfo> Sessions { get; } = [];
    public ObservableCollection<ProjectNode> ProjectRoots { get; } = [];
    public ObservableCollection<ActivityEvent> ConversationEvents { get; } = [];
    public ObservableCollection<ActivityEvent> TimelineEvents { get; } = [];
    public ObservableCollection<ActivityEvent> SearchResults { get; } = [];
    public ObservableCollection<ActivityEvent> FileEvents { get; } = [];
    private IReadOnlyList<ActivityEvent> _recordedFileEvents = [];
    public ObservableCollection<ActivityEvent> AgentEvents { get; } = [];
    public ObservableCollection<ActivityEvent> BookmarkedEvents { get; } = [];
    public ObservableCollection<ActivityEvent> ActivityFeed { get; } = [];
    public ObservableCollection<ActivityEvent> AttentionEvents { get; } = [];
    private readonly Dictionary<string, ActivityEvent> _recentObservations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dismissedAttention = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentQueue<(SessionControl Owner, ActivityEvent Item)> _pendingObservations = new();
    private int _observationFlushScheduled;
    private bool _refreshingSessionRows;
    public ObservableCollection<CodexModel> AvailableModels { get; } = [];

    public SessionInfo? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (_refreshingSessionRows || value == _selectedSession) return;
            var sessionChanged = value?.Id != _selectedSession?.Id;
            var logDiscovered = _selectedSession is { LogPath.Length: 0 } && value is { LogPath.Length: > 0 };
            var priorDirectory = ProjectDirectory;
            _selectedSession = value;
            if (sessionChanged)
            {
                var key = value?.Id ?? "";
                _promptText = DraftFor(key);
                if (value is not null) UpdateResume(key, ResumeFor(key) with { OpenedAt = DateTimeOffset.UtcNow });
            }
            // Request handlers run synchronously on selection notifications.
            // Resolve the new chat's parent chains before they inspect pending answers.
            RefreshChildAgents();
            Changed();
            if (sessionChanged) Changed(nameof(PromptText));
            Changed(nameof(SessionDescription));
            Changed(nameof(LiveResponse));
            Changed(nameof(IsViewingSubagent));
            Changed(nameof(IsConnectedToSelection));
            Changed(nameof(HasTurnToStop));
            if (sessionChanged)
            {
                _lastAutomaticConnection = null;
                RestoreAccess();
                RestoreModel();
                SelectedEvent = null;
                _historyLimit = 300;
                BookmarkedEvents.Clear();
                _ = LoadBookmarksAsync();
                RefreshActivityFeed();
            }
            if (!string.Equals(priorDirectory, ProjectDirectory, StringComparison.OrdinalIgnoreCase)) ProjectChanged();
            else if (sessionChanged) TrackProjectPathChanges();
            _ = LoadSelectedAsync(sessionChanged);
            if (sessionChanged || logDiscovered)
            {
                RefreshSelectionControl();
                QueueAutomaticConnection();
            }
        }
    }

    public ActivityEvent? SelectedEvent
    {
        get => _selectedEvent;
        set
        {
            if (value?.Id == _selectedEvent?.Id) return;
            _selectedEvent = value;
            Changed();
            _ = LoadDetailAsync(value);
        }
    }

    public string SelectedDetail { get => _selectedDetail; private set => Set(ref _selectedDetail, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string SearchText { get => _searchText; set => Set(ref _searchText, value); }
    public string UsageSource { get => _usageSource; private set => Set(ref _usageSource, value); }
    public string FiveHour { get => _fiveHour; private set => Set(ref _fiveHour, value); }
    public string Weekly { get => _weekly; private set => Set(ref _weekly, value); }
    public string Context { get => _context; private set => Set(ref _context, value); }
    public string Tokens { get => _tokens; private set => Set(ref _tokens, value); }
    public string Statistics { get => _statistics; private set => Set(ref _statistics, value); }
    public string TurnSettings
    {
        get => _turnSettings;
        private set
        {
            if (_turnSettings == value) return;
            Set(ref _turnSettings, value);
            Changed(nameof(LastRecordedModel));
        }
    }
    public string LastRecordedModel => TurnSettings.StartsWith("Model: ", StringComparison.Ordinal)
        ? TurnSettings.Split('\n', 2)[0]["Model: ".Length..] : "";
    public bool ShowArchived { get => _showArchived; set => Set(ref _showArchived, value); }
    public string SessionFilter { get => _sessionFilter; set => Set(ref _sessionFilter, value); }
    public string GitStatus { get => _gitStatus; private set => Set(ref _gitStatus, value); }
    public string GitOutput { get => _gitOutput; private set => Set(ref _gitOutput, value); }
    public string GitCommitMessage { get => _gitCommitMessage; set => Set(ref _gitCommitMessage, value); }
    public string AccountLimits { get => _accountLimits; private set => Set(ref _accountLimits, value); }
    public UsageSnapshot? RecordedUsage { get; private set; }
    public AccountUsageSnapshot? AccountUsage { get; private set; }
    public string ControlState { get => _controlState; private set => Set(ref _controlState, value); }
    public string PromptText
    {
        get => _promptText;
        set
        {
            if (value == _promptText) return;
            Set(ref _promptText, value);
            SaveDraft(SelectedSession?.Id ?? "", value);
        }
    }
    public bool MonitorOnly
    {
        get => _monitorOnly;
        set
        {
            if (_monitorOnly == value) return;
            Set(ref _monitorOnly, value);
            if (!value) { _lastAutomaticConnection = null; QueueAutomaticConnection(); }
        }
    }
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }
    public string SessionDescription => SelectedSession is null ? "No session selected"
        : $"{SelectedSession.Id}  ·  {SelectedSession.WorkingDirectory}\n"
          + $"Recorded by Codex {SelectedSession.CodexVersion}  ·  Last file update {SelectedSession.LastActivityAt.LocalDateTime:g}";
    public int ApplicationAiRequests => _applicationAiRequests;

    public event Action<CodexAppServerConnection, AppServerRequest>? ApprovalRequested;

    public void ReportStatus(string message) => Status = message;

    private static string CrashStamp()
    {
        var report = new FileInfo(Path.Combine(CodexPaths.AppData, "startup-error.log"));
        return report.Exists ? report.LastWriteTime.ToString("g") : "none";
    }

    public string GetDiagnostics()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var database = new FileInfo(Path.Combine(CodexPaths.AppData, "control-center.sqlite"));
        return $"Vantage {typeof(MainViewModel).Assembly.GetName().Version}\n"
            + "Updates: offline · publisher key and release destination not configured\n"
            + "Party: private sessions only · opt in from PANES\n"
            + $"Last local crash report: {CrashStamp()}\n"
            + $"CPU time (process): {process.TotalProcessorTime.TotalSeconds:N1} s\n"
            + $"Pending event queue: {_pendingObservations.Count} · overflow: {Interlocked.Read(ref _observationOverflow)}\n"
            + $"Selected connection: {(IsConnectedToSelection ? "connected" : "offline")}\n"
            + $"Visible sessions: {Sessions.Count:N0}\n"
            + $"Session log watcher: {(_watcher?.EnableRaisingEvents == true ? "running" : "unavailable")}\n"
            + $"Pending changed paths: {_changedLogs.Count:N0}\n"
            + $"Search index: {(_memoryIndex ? "memory" : "disk")} · protected evidence: {_evidenceStatus}\n"
            + $"Local database size: {(database.Exists ? database.Length / 1024d / 1024d : 0):0.0} MB (excludes WAL)\n"
            + $"Interactive chats: {_connections.Values.Count(state => state.Ready)}\n"
            + $"Monitor-only mode: {(MonitorOnly ? "on" : "off")}\n"
            + $"Application AI submissions: {ApplicationAiRequests:N0}\n"
            + $"Native process working set: {process.WorkingSet64 / 1024d / 1024d:0.0} MB\n"
            + "Memory shown here excludes WebView2 and other child processes.";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public async Task StartAsync()
    {
        try
        {
            _ = LoadModelsAsync();
            await _store.InitializeAsync();
            await _annotations.InitializeAsync();
            _sessionAnnotations = await _annotations.LoadAsync();
            if (_evidence is not null) await RestoreEvidenceAsync(false);
            _selectAfterRefresh ??= _resume.Where(entry => entry.Value.OpenedAt != default)
                .OrderByDescending(entry => entry.Value.OpenedAt).Select(entry => entry.Key).FirstOrDefault();
            await RefreshAsync();
            StartWatcher();
            _monitoringStarted = true;
            _limitsRefresh.Tick += async (_, _) => await RefreshAccountLimitsAsync();
            _limitsRefresh.Start();
            _ = RefreshAccountLimitsAsync();
            QueueAutomaticConnection();
            if (!_connectionQueued) _ = CheckSavedAccountAsync();
        }
        catch (Exception ex)
        {
            Status = $"Monitoring unavailable: {ex.Message}";
        }
    }

    internal async Task RestoreEvidenceAsync(bool import)
    {
        if (_evidence is not { } cache) return;
        var token = _lifetime.Token;
        try
        {
            var result = await Task.Run(async () =>
            {
                var now = DateTimeOffset.UtcNow;
                var copied = import ? cache.CopyRecent(now,token) : 0;
                var history = cache.Open(now,token);
                foreach (var entry in history.Items) await _store.RecordLocalAsync(entry,token);
                return (copied, restored:history.Items.Count, history.Unreadable);
            },token);
            _evidenceStatus = $"{cache.Days} days · {result.restored} loaded · {result.Unreadable} unreadable";
            if (import)
            {
                await LoadSelectedAsync(false);
                ReportStatus($"Copied {result.copied} new protected summaries · {_evidenceStatus}");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            _evidenceStatus = "Unavailable · legacy data preserved";
            ReportStatus("Protected summaries unavailable. Original records were not removed.");
        }
    }

    public async Task RefreshAsync()
    {
        if (IsBusy) { _refreshPending = true; return; }
        IsBusy = true;
        Status = "Discovering local sessions…";
        try
        {
            var discovered = await Task.Run(() => _catalog.DiscoverAsync(_home, _lifetime.Token), _lifetime.Token);
            _discoveredSessions = discovered;
            var saved = await Task.Run(() => _store.CachedSessionsAsync(_lifetime.Token), _lifetime.Token);
            var liveIds = discovered.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var selectedId = _selectAfterRefresh ?? SelectedSession?.Id;
            _selectAfterRefresh = null;
            var knownSessions = liveIds.Concat(saved.Select(session => session.Id)).Concat(_connections.Keys)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rows = discovered.Concat(saved.Where(x => !liveIds.Contains(x.Id))).Concat(RecoverableDrafts(knownSessions))
                .Where(s => !s.IsSubagent && !IsLinkedSegment(s.Id))
                .Where(s => ShowArchived || !_sessionAnnotations.GetValueOrDefault(s.Id, new()).Archived || _connections.ContainsKey(s.Id))
                .Select(s => _sessionAnnotations.TryGetValue(s.Id, out var a) && a.DisplayName.Length > 0
                    ? s with { Name = a.DisplayName } : s)
                .Where(s => _connections.ContainsKey(s.Id) || string.IsNullOrWhiteSpace(SessionFilter)
                    || s.Name.Contains(SessionFilter.Trim(), StringComparison.OrdinalIgnoreCase)
                    || s.WorkingDirectory.Contains(SessionFilter.Trim(), StringComparison.OrdinalIgnoreCase)
                    || s.Id.Contains(SessionFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var state in _connections.Values.Where(state => state.Ready && state.ChatId == state.ThreadId))
            {
                if (!rows.Any(row => row.Id == state.ChatId)) rows.Insert(0, state.Summary);
            }
            UpdateRecentIds(rows);
            rows = rows.OrderBy(SessionGroupOrder).ThenByDescending(s => s.LastActivityAt).ToList();
            _refreshingSessionRows = true;
            try
            {
                for (var i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    if (i < Sessions.Count && Sessions[i] == row) continue;
                    var previousIndex = -1;
                    for (var j = i; j < Sessions.Count; j++)
                        if (Sessions[j].Id == row.Id) { previousIndex = j; break; }
                    if (previousIndex < 0) Sessions.Insert(i, row);
                    else
                    {
                        if (previousIndex != i) Sessions.Move(previousIndex, i);
                        if (Sessions[i] != row) Sessions[i] = row;
                    }
                }
                while (Sessions.Count > rows.Count) Sessions.RemoveAt(Sessions.Count - 1);
                SessionNavigationView.Refresh();
            }
            finally { _refreshingSessionRows = false; }
            var previous = SelectedSession;
            SelectedSession = Sessions.FirstOrDefault(s => s.Id == selectedId);
            Changed(nameof(SelectedSession));
            if (previous is not null && previous == SelectedSession && PhysicalThreads(previous.Id).Count > 1)
                _ = LoadSelectedAsync(false);
            RefreshChildAgents();
            Status = Sessions.Count == 0
                ? $"No local Codex session records found in {_home}"
                : $"Monitoring · {Sessions.Count} local sessions";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Status = $"Session discovery failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            if (_refreshPending)
            {
                _refreshPending = false;
                _ = RefreshAsync();
            }
        }
    }

    public SessionAnnotation AnnotationFor(string sessionId) => _sessionAnnotations.GetValueOrDefault(sessionId, new());

    public async Task SaveAnnotationAsync(string sessionId, SessionAnnotation annotation)
    {
        await _annotations.SaveAsync(sessionId, annotation);
        _sessionAnnotations[sessionId] = annotation;
        await RefreshAsync();
    }

    public async Task ToggleBookmarkAsync()
    {
        if (SelectedEvent is not { } item) return;
        try
        {
            var added = await _annotations.ToggleBookmarkAsync(item.SessionId, item.Id);
            Status = added ? "Bookmark added." : "Bookmark removed.";
            await LoadBookmarksAsync();
        }
        catch (Exception ex) { Status = $"Could not update bookmark: {ex.Message}"; }
    }

    private async Task LoadBookmarksAsync()
    {
        var id = SelectedSession?.Id;
        if (id is null) return;
        try
        {
            var bookmarks = await _store.BookmarkedAsync(PhysicalThreads(id));
            if (SelectedSession?.Id == id) UpdateEvents(BookmarkedEvents, bookmarks);
        }
        catch (Exception ex) { if (SelectedSession?.Id == id) Status = $"Bookmarks unavailable: {ex.Message}"; }
    }

    public async Task<string> ExportPreviewAsync(SessionInfo session)
    {
        var threads = PhysicalThreads(session.Id);
        var files = _discoveredSessions.Where(item => threads.Contains(item.Id)).Append(session)
            .DistinctBy(item => item.Id).Where(item => File.Exists(item.LogPath)).ToArray();
        await Task.Run(async () =>
        {
            foreach (var source in files)
                try { await _store.ImportAsync(source, _reader); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        });
        var events = await _store.RecentAsync(threads, 8);
        return events.Count == 0 ? "This session has no indexed events." : SessionExporter.Preview(events);
    }

    public async Task ExportAsync(SessionInfo session, string path, ExportFormat format)
    {
        var threads = PhysicalThreads(session.Id);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await Task.Run(async () =>
            {
                var usage = await _store.UsageAsync(threads[^1]);
                await using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await SessionExporter.ExportAsync(file, format, ct => _store.ReadSessionAsync(threads, ct), usage);
            });
            File.Move(temp, path, overwrite: true);
            Status = $"Session exported to {path}";
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public async Task SearchAsync()
    {
        SearchResults.Clear();
        if (string.IsNullOrWhiteSpace(SearchText)) return;
        try
        {
            var results = await _store.SearchAsync(SearchText);
            foreach (var item in results) SearchResults.Add(item);
            Status = $"{results.Count} indexed results · search is local";
        }
        catch (Exception ex) { Status = $"Search failed: {ex.Message}"; }
    }

    public async Task IndexHistoryAsync()
    {
        var sessions = _discoveredSessions;
        var indexed = 0;
        try
        {
            foreach (var session in sessions)
            {
                await Task.Run(() => _store.ImportAsync(session, _reader, _lifetime.Token), _lifetime.Token);
                Status = $"Indexing local history · {++indexed}/{sessions.Count}";
            }
            await SearchAsync();
            if (string.IsNullOrWhiteSpace(SearchText)) Status = $"Indexed {indexed} local sessions.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Status = $"History indexing stopped: {ex.Message}"; }
    }

    public async Task RefreshGitAsync()
    {
        var directory = ProjectDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            GitStatus = "No project directory is available for this session.";
            return;
        }
        GitStatus = "Reading local Git status…";
        try
        {
            var status = await _git.StatusAsync(directory);
            if (ProjectDirectory == directory) GitStatus = status;
        }
        catch (Exception ex) { GitStatus = $"Git status unavailable: {ex.Message}"; }
    }

    private readonly System.Windows.Threading.DispatcherTimer _limitsRefresh = new() { Interval = TimeSpan.FromMinutes(5) };

    public async Task RefreshAccountLimitsAsync()
    {
        if (_accountBusy || _signingIn || _lifetime.IsCancellationRequested) return;
        var revision = _accountRevision;
        _accountBusy = true;
        AccountLimits = "Reading current account limits from Codex app-server…";
        try
        {
            var usage = await _accountUsage.ReadAsync(_lifetime.Token);
            if (_accountRevision != revision || _signingIn) return;
            AccountUsage = usage;
            Changed(nameof(AccountUsage));
            AccountLimits = $"{usage.Source} · {usage.ObservedAt.LocalDateTime:g}"
                + (usage.Plan is null ? "" : $" · {usage.Plan}")
                + $"\n5-hour: {WindowText(usage.FiveHour)}"
                + $"\nWeekly: {WindowText(usage.Weekly)}";
        }
        catch (Exception ex)
        {
            if (revision == _accountRevision && !_lifetime.IsCancellationRequested)
                AccountLimits = $"Account limits unavailable: {CodexTurnFailure.Sanitize(ex.Message)}";
        }
        finally
        {
            _accountBusy = false;
            if (revision != _accountRevision && !_signingIn) _ = RefreshAccountLimitsAsync();
        }
    }

    private long _observationOverflow;
    private void QueueObservation(SessionControl owner, ActivityEvent item)
    {
        if (_pendingObservations.Count >= 512 && _pendingObservations.TryDequeue(out _))
            Interlocked.Increment(ref _observationOverflow);
        _pendingObservations.Enqueue((owner,item));
        ScheduleObservations();
    }

    private void ScheduleObservations()
    {
        if (Interlocked.Exchange(ref _observationFlushScheduled, 1) != 0) return;
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                bool changed = false;
                for (var i = 0; i < 64 && _pendingObservations.TryDequeue(out var row); i++)
                {
                    if (!Registered(row.Owner)) continue;
                    AddObservation(row.Item, refresh: false);
                    changed = true;
                }
                if (changed) RefreshActivityFeed();
            }
            finally
            {
                Interlocked.Exchange(ref _observationFlushScheduled, 0);
                if (!_pendingObservations.IsEmpty) ScheduleObservations();
            }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    public void RecordLocal(string kind, string title, string detail = "", string? sessionId = null,
        RecordedTestRun? testRun = null, long? exitCode = null)
    {
        var session = sessionId ?? SelectedSession?.Id ?? "control-center";
        var activity = new ActivityEvent($"{session}:local:{Guid.NewGuid():N}", session, kind, title, detail,
            DateTimeOffset.UtcNow, null, "Vantage") { TestRun = testRun, ExitCode = exitCode };
        AddObservation(activity);
        _ = PersistLocalAsync(activity);
    }

    private async Task PersistLocalAsync(ActivityEvent activity)
    {
        try
        {
            var token = _lifetime.Token;
            await Task.Run(async () =>
            {
                await _store.RecordLocalAsync(activity,token);
                if (_evidence is not null) _evidence.Save([activity],DateTimeOffset.UtcNow,token);
            },token);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { Status = "An activity entry could not be saved. It remains visible in this run."; }
    }

    private void AddObservation(ActivityEvent activity, bool refresh = true)
    {
        if (_recentObservations.GetValueOrDefault(activity.Id) == activity) return;
        if (!activity.Id.EndsWith(":started", StringComparison.Ordinal) &&
            _recentObservations.Remove(activity.Id + ":started", out var start) && activity.Timestamp >= start.Timestamp &&
            activity.Kind is "ToolCall" or "McpToolCall" or "CommandExecution")
            activity = activity with { ObservedDuration = activity.Timestamp - start.Timestamp };
        _recentObservations[activity.Id] = activity;
        if (_recentObservations.Count > 700)
        {
            var oldest = _recentObservations.MinBy(x => x.Value.Timestamp).Key;
            _recentObservations.Remove(oldest);
        }
        if (refresh) RefreshActivityFeed();
        ObservationReceived?.Invoke(activity);
    }

    public void DismissAttention(ActivityEvent item) => DismissAttention([item]);

    public void DismissAttention(IEnumerable<ActivityEvent> items)
    {
        foreach (var item in items)
        {
            while (_dismissedAttention.Count >= 1024) _dismissedAttention.Remove(_dismissedAttention.First());
            _dismissedAttention.Add(item.Id);
            _dismissedAttention.Add(item.AlertKey(ChildAgents));
            _dismissedAttention.Add(item.AlertKey([]));
        }
        RefreshActivityFeed();
    }

    private void RefreshActivityFeed()
    {
        var id = SelectedSession?.Id;
        var timeline = TimelineEvents.Where(x => IsInChat(id, x.SessionId)).ToDictionary(x => x.Id, StringComparer.Ordinal);
        foreach (var message in ConversationEvents.Where(x => IsInChat(id, x.SessionId)))
            timeline.TryAdd(message.Id, message);
        foreach (var duplicate in timeline.Values.Where(x => IsDuplicateResponse(x, timeline.Values)).ToArray())
            timeline.Remove(duplicate.Id);
        foreach (var pending in _recentObservations.Values.Where(x => x.Source == "Accepted prompt").ToArray())
        {
            if (timeline.Values.Any(native => native.Kind == "UserMessage" && native.SessionId == pending.SessionId
                && (native.TurnId is not null && native.TurnId == pending.TurnId
                    || native.TurnId is null && native.Detail.Trim() == pending.Detail.Trim()
                        && (native.Timestamp - pending.Timestamp).Duration() < TimeSpan.FromMinutes(5))))
                _recentObservations.Remove(pending.Id);
        }
        foreach (var item in _recentObservations.Values.Where(x => IsInChat(id, x.SessionId) || x.SessionId == "control-center"))
        {
            if (item.Id.EndsWith(":started", StringComparison.Ordinal)
                && (timeline.ContainsKey(item.Id[..^8]) || _recentObservations.ContainsKey(item.Id[..^8]))) continue;
            if (item.ObservedDuration is { } elapsed && timeline.TryGetValue(item.Id, out var indexed))
                timeline[item.Id] = indexed with { ObservedDuration = elapsed };
            if (!timeline.TryAdd(item.Id, item) && item.TestRun is { } testRun && timeline[item.Id].TestRun is null)
                timeline[item.Id] = timeline[item.Id] with { TestRun = testRun };
        }
        var ordered = timeline.Values.OrderByDescending(x => x.Timestamp).ThenBy(x => x.Id, StringComparer.Ordinal).ToArray();
        LatestActivity = ordered.FirstOrDefault(item => item.Kind is not ("UserMessage" or "TurnSettings"));
        Changed(nameof(LatestActivity));
        UpdateEvents(ActivityFeed, ordered);
        RefreshChildAgentActivity();
        UpdateEvents(ChatEvents, ordered.Where(item => IsInChat(id, item.SessionId)).Reverse().ToArray());
        UpdateEvents(FileEvents, ordered.Concat(_recordedFileEvents)
            .Where(item => IsInChat(id, item.SessionId) && item.Kind == "FileChange"
                && item.Detail.Length > 0 && !item.Id.EndsWith(":started", StringComparison.Ordinal))
            .DistinctBy(item => item.Id).OrderByDescending(item => item.Timestamp).Take(150).ToArray());
        UpdateEvents(AttentionEvents, ordered.Where(x => Operations.NeedsAttention(x) ||
                x.Kind == "SubAgentActivity" && !x.Id.EndsWith(":started", StringComparison.Ordinal)
                    && x.Title.Contains("completed", StringComparison.OrdinalIgnoreCase))
            .Where(x => !_dismissedAttention.Contains(x.Id) && !_dismissedAttention.Contains(x.AlertKey(ChildAgents))
                && !_dismissedAttention.Contains(x.AlertKey([])))
            .DistinctBy(x => x.AlertKey(ChildAgents)).ToArray());
    }

    public async Task RunGitAsync(string directory, IReadOnlyList<string> arguments)
    {
        if (_gitBusy || directory != SelectedSession?.WorkingDirectory) return;
        var sessionId = SelectedSession?.Id;
        _gitBusy = true;
        GitOutput = $"Running git {string.Join(' ', arguments)}…";
        try
        {
            var result = await _git.RunAsync(directory, arguments);
            RecordLocal("Git", $"git {arguments[0]}", result.Succeeded ? "Succeeded" : $"Exit {result.ExitCode}", sessionId);
            if (directory == SelectedSession?.WorkingDirectory)
            {
                GitOutput = $"Exit {result.ExitCode}\n{result.Output}\n{result.Error}".Trim();
                await RefreshGitAsync();
            }
        }
        catch (Exception ex)
        {
            if (directory == SelectedSession?.WorkingDirectory) GitOutput = $"Git command failed: {ex.Message}";
        }
        finally { _gitBusy = false; }
    }

    public async Task RefreshGitHubAsync(string ghPath,string? profile = null)
    {
        var directory = ProjectDirectory;
        if (string.IsNullOrWhiteSpace(directory)) return;
        var sessionId = SelectedSession?.Id;
        GitOutput = "Reading GitHub pull requests, issues and workflow runs…";
        try
        {
            var snapshot = await GitHubRepositoryReader.ReadAsync(directory, ghPath,profile:profile);
            RecordLocal("GitHub", "GitHub activity refreshed", "Requested pull requests, issues and workflow runs.", sessionId);
            if (ProjectDirectory == directory) GitOutput = snapshot;
        }
        catch (Exception ex)
        {
            if (ProjectDirectory == directory) GitOutput = $"GitHub activity unavailable: {ex.Message}";
        }
    }

    private async Task LoadSelectedAsync(bool clear)
    {
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _loadCancellation = cancellation;
        var session = SelectedSession;
        if (clear)
        {
            ConversationEvents.Clear();
            TimelineEvents.Clear();
            FileEvents.Clear();
            _recordedFileEvents = [];
            AgentEvents.Clear();
            Statistics = "No indexed events";
            TurnSettings = "Model and reasoning effort unavailable";
            SetUsage(null);
            RefreshActivityFeed();
        }
        if (session is null) return;
        Status = $"Reading {session.Name}…";
        try
        {
            var segments = PhysicalThreads(session.Id);
            var limit = _historyLimit;
            var source = _discoveredSessions.Where(item => segments.Contains(item.Id))
                .Append(session).DistinctBy(item => item.Id).ToDictionary(item => item.Id);
            var record = await Task.Run(async () =>
            {
                var imported = 0;
                foreach (var file in source.Values)
                {
                    if (string.IsNullOrWhiteSpace(file.LogPath)) continue;
                    try { imported += await _store.ImportAsync(file, _reader, token); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                return (Events: (await _store.RecentAsync(segments, limit, token)).ToArray(),
                    Messages: (await _store.RecentMessagesAsync(segments, limit, token)).ToArray(),
                    FileChanges: await _store.RecentAsync(segments, 150, token, fileChangesOnly: true),
                    Usage: await _store.UsageAsync(segments[^1], token),
                    Counts: await _store.CountsAsync(segments, token), Imported: imported);
            }, token);
            if (token.IsCancellationRequested || SelectedSession?.Id != session.Id) return;
            var events = record.Events;
            _recordedFileEvents = record.FileChanges;
            UpdateEvents(TimelineEvents, events);
            UpdateEvents(ConversationEvents, record.Messages);
            UpdateEvents(AgentEvents, events.Where(x => x.Kind == "SubAgentActivity").ToArray());
            RefreshActivityFeed();
            var settings = events.LastOrDefault(x => x.Kind == "TurnSettings");
            TurnSettings = settings?.Detail ?? "Model and reasoning effort unavailable";
            RestoreRecordedModel(session.Id, settings);
            SetUsage(record.Usage);
            var counts = record.Counts;
            Statistics = $"User messages {counts.GetValueOrDefault("UserMessage"):N0} · Turns started {counts.GetValueOrDefault("task_started"):N0}\n"
                + $"Commands {counts.GetValueOrDefault("CommandExecution"):N0} · Patch events {counts.GetValueOrDefault("FileChange"):N0}\n"
                + $"Subagent events {counts.GetValueOrDefault("SubAgentActivity"):N0}";
            Status = $"{session.Name} · {events.Length} recent events · {record.Imported} newly indexed";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && SelectedSession?.Id == session.Id)
                Status = $"Could not read {session.Name}: {ex.Message}";
        }
    }

    public async Task LoadEarlierAsync()
    {
        if (_historyLimit >= 3000) { Status = "The timeline shows up to 3,000 recent events. Use search or export for the full indexed history."; return; }
        _historyLimit += 300;
        await LoadSelectedAsync(false);
    }

    private static void UpdateEvents(ObservableCollection<ActivityEvent> collection, IReadOnlyList<ActivityEvent> events)
    {
        if (collection.SequenceEqual(events)) return;
        var added = events.Count - collection.Count;
        if (added is > 0 and <= 16 && collection.Count > 0 && collection.SequenceEqual(events.Skip(added)))
        {
            for (int i = added - 1; i >= 0; i--) collection.Insert(0, events[i]);
            return;
        }
        if (collection.Count <= events.Count && collection.SequenceEqual(events.Take(collection.Count)))
        {
            foreach (var item in events.Skip(collection.Count)) collection.Add(item);
            return;
        }
        collection.Clear();
        foreach (var item in events) collection.Add(item);
    }

    private async Task LoadDetailAsync(ActivityEvent? activity)
    {
        if (activity is null)
        {
            SelectedDetail = "Select an event to inspect its full recorded text.";
            return;
        }
        try
        {
            var detail = await _store.DetailAsync(activity.Id);
            if (SelectedEvent?.Id == activity.Id)
                SelectedDetail = detail ?? activity.Detail;
        }
        catch (Exception ex) { SelectedDetail = $"Could not load event: {ex.Message}"; }
    }

    private void SetUsage(UsageSnapshot? usage)
    {
        if (RecordedUsage == usage) return;
        RecordedUsage = usage;
        Changed(nameof(RecordedUsage));
        UsageSource = usage is null ? "No recorded usage available"
            : $"{usage.Source} · {usage.ObservedAt.LocalDateTime:g}";
        FiveHour = WindowText(usage?.FiveHour);
        Weekly = WindowText(usage?.Weekly);
        Context = usage?.ContextWindowTokens is > 0 and var size
            ? usage.LastContextTokens is >= 0 and var used
                ? $"{used:N0} / {size:N0} tokens"
                : $"{size:N0} token window"
            : "Unavailable";
        Tokens = usage is null ? "Unavailable"
            : $"Input {usage.InputTokens?.ToString("N0") ?? "—"}  ·  Cached {usage.CachedInputTokens?.ToString("N0") ?? "—"}\n"
              + $"Output {usage.OutputTokens?.ToString("N0") ?? "—"}  ·  Reasoning {usage.ReasoningTokens?.ToString("N0") ?? "—"}"
              + $"\nTotal {usage.TotalReportedTokens?.ToString("N0") ?? "—"}";
    }

    private static string WindowText(RateWindow? window)
    {
        if (window is null) return "Unavailable";
        var reset = window.ResetsAt is { } time ? $" · reset {time.LocalDateTime:g}" : "";
        return $"{window.UsedPercent:0.#}% used · {Math.Max(0, 100 - window.UsedPercent):0.#}% remaining{reset}";
    }

    private void StartWatcher()
    {
        _watcher = WatchLogs(Path.Combine(_home, "sessions"));
        _archivedWatcher = WatchLogs(Path.Combine(_home, "archived_sessions"));
        var spool = Path.Combine(CodexPaths.AppData, "registrations");
        Directory.CreateDirectory(spool);
        _registrationWatcher = new FileSystemWatcher(spool, "*.json");
        _registrationWatcher.Created += (_, _) => ScheduleRefresh();
        _registrationWatcher.Changed += (_, _) => ScheduleRefresh();
        _registrationWatcher.Renamed += (_, _) => ScheduleRefresh();
        _registrationWatcher.EnableRaisingEvents = true;
    }

    private FileSystemWatcher? WatchLogs(string root)
    {
        if (!Directory.Exists(root)) return null;
        var watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        watcher.Changed += OnFileChanged;
        watcher.Created += OnFileChanged;
        watcher.Renamed += OnFileChanged;
        watcher.Deleted += OnFileChanged;
        watcher.Error += (_, _) => ScheduleRefresh();
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        if (e.FullPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            || e.FullPath.EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
        {
            if (_changedLogs.Count < 256) _changedLogs.TryAdd(e.FullPath, 0);
            ScheduleRefresh();
        }
    }

    private void ScheduleRefresh()
    {
        Interlocked.Exchange(ref _watchSignal, 1);
        if (!_lifetime.IsCancellationRequested && Interlocked.CompareExchange(ref _watchWorker, 1, 0) == 0)
            _ = DebouncedRefreshAsync(_lifetime.Token);
    }

    internal event Action<string>? HistoryChanged;
    private async Task DebouncedRefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (Interlocked.Exchange(ref _watchSignal, 0) != 0)
            {
                await Task.Delay(175, cancellationToken);
                Interlocked.Exchange(ref _watchSignal, 0);
                var refresh = await Application.Current.Dispatcher.InvokeAsync(RefreshAsync);
                await refresh;
                foreach (var session in _discoveredSessions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_changedLogs.TryRemove(session.LogPath, out _))
                    {
                        await Task.Run(() => _store.ImportAsync(session, _reader, cancellationToken), cancellationToken);
                        await Application.Current.Dispatcher.InvokeAsync(() => HistoryChanged?.Invoke(session.Id));
                    }
                }
                foreach (var path in _changedLogs.Keys)
                    if (!File.Exists(path)) _changedLogs.TryRemove(path, out _);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await Application.Current.Dispatcher.InvokeAsync(() => ReportStatus($"Background indexing unavailable: {ex.Message}")); }
        finally
        {
            Interlocked.Exchange(ref _watchWorker, 0);
            if (Volatile.Read(ref _watchSignal) != 0) ScheduleRefresh();
        }
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Changed(name);
    }

    private void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        StopTrackingProjectPathChanges();
        _watcher?.Dispose();
        _archivedWatcher?.Dispose();
        _registrationWatcher?.Dispose();
        _limitsRefresh.Stop();
        _lifetime.Cancel();
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _store.Dispose();
    }

    public async Task CloseAsync()
    {
        FlushResume();
        Dispose();
        await CloseConnectionsAsync();
    }
}
