using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    internal async Task<(IReadOnlyList<ActivityEvent> Events,UsageSnapshot? Usage)> InspectChildAsync(SessionInfo agent,CancellationToken token)
    {
        if (!ChildAgents.Any(x => x.Id == agent.Id)) return ([],null);
        var events = await ReadAgentActivityAsync(agent,token);
        return (events,await _store.UsageAsync(agent.Id,token));
    }

    internal SessionInfo? OwnerOfThread(string id) => Sessions.FirstOrDefault(chat => !chat.IsSubagent && IsInChat(chat.Id,id));
    internal event Action<ActivityEvent>? ObservationReceived;
    private readonly Dictionary<string, (string Thread,string Turn)> _acceptedTurns = [];

    internal void RecordSubmissionReceipt(string chat, string[] labels, AgentProfile[] profiles)
    {
        if (!_acceptedTurns.Remove(chat, out var target)) return;
        void Add(string kind, string title, IEnumerable<string> values) =>
            AddObservation(new ActivityEvent($"{target.Thread}:{target.Turn}:{kind}", target.Thread, kind,
                title, Operations.Safe(string.Join("\n", values), 1800), DateTimeOffset.UtcNow, target.Turn, "Vantage submission receipt"));
        if (labels.Length > 0) Add("ContextReceipt", $"{labels.Length} attachment(s) submitted", labels);
        if (profiles.Length > 0) Add("AgentAssignment", $"{profiles.Length} requested · execution unconfirmed",
            profiles.Select(p => $"{p.Name} · {p.Role} · {p.Scope} · {p.Model} {p.Effort}"));
    }

    internal IReadOnlyList<Operation> AgentOperations()
    {
        if (ChildAgents.Count == 0) return [];
        var ids = ChildAgents.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        return Operations.Project(_recentObservations.Values
                .Where(e => ids.Contains(e.SessionId)).OrderByDescending(e => e.Timestamp),ids)
            .Where(op => op.Group is "Agent" or "Tool" or "Turn" or "Decision").ToArray();
    }

    internal IReadOnlyList<Operation> CurrentOperations() =>
        SelectedSession is null ? [] : Operations.Project(ActivityFeed, PhysicalThreads(SelectedSession.Id).ToHashSet());

    internal async Task<IReadOnlyList<ActivityEvent>> PaneHistoryAsync(string chat, CancellationToken token)
    {
        if (!Sessions.Any(x => x.Id == chat && !x.IsSubagent)) return [];
        var segments = PhysicalThreads(chat);
        var logs = _discoveredSessions.Concat(Sessions).Where(x => segments.Contains(x.Id))
            .DistinctBy(x => x.Id).ToArray();
        var live = _recentObservations.Values.Where(x => segments.Contains(x.SessionId)).ToArray();
        var stored = await Task.Run(async () =>
        {
            foreach (var source in logs)
            {
                if (!System.IO.File.Exists(source.LogPath)) continue;
                try { await _store.ImportAsync(source, _reader, token); }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
            }
            return await _store.RecentAsync(segments, 150, token);
        }, token);
        return stored.Concat(live).DistinctBy(e => e.Id).OrderBy(e => e.Timestamp).TakeLast(150).ToArray();
    }
}
