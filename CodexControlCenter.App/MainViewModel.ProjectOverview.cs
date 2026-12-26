using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    public sealed record ProjectChatStatus(SessionInfo Session, string Status);
    public sealed record ProjectOverview(IReadOnlyList<ProjectChatStatus> ActiveChats,
        IReadOnlyDictionary<string, string> ThreadNames, IReadOnlyList<ActivityEvent> FileChanges, SessionInfo? LastChat);

    public string? ProjectChatForThread(string project, string thread) => Sessions
        .FirstOrDefault(chat => ProjectId(chat) == project && IsInChat(chat.Id, thread))?.Id;

    public async Task<ProjectOverview> ReadProjectOverviewAsync(string projectId, CancellationToken token)
    {
        var chats = _discoveredSessions.Concat(Sessions).Concat(_connections.Values.Select(state => state.Summary))
            .Where(session => !session.IsSubagent && ProjectId(session) == projectId)
            .DistinctBy(session => session.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        var active = _connections.Values.Where(state => state.Ready && state.Connection.IsConnected && ProjectId(state.Summary) == projectId)
            .Select(state => new ProjectChatStatus(state.Summary, state.Status)).ToArray();
        var threads = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chat in chats)
            foreach (var thread in PhysicalThreads(chat.Id)) threads.TryAdd(thread, chat.Name);
        IReadOnlyList<ActivityEvent> recent = threads.Count == 0 ? [] : await _store.RecentAsync(threads.Keys.ToArray(), 1000, token);
        var changes = recent.Where(item => item.Kind == "FileChange").Reverse().Take(8).ToArray();
        var lastChat = chats.OrderByDescending(chat => ResumeFor(chat.Id).OpenedAt)
            .ThenByDescending(chat => chat.LastActivityAt).FirstOrDefault();
        return new(active, threads, changes, lastChat);
    }
}
