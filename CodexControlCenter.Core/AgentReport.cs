namespace CodexControlCenter.Core;

// Only the child's own recent records can establish work or usage.
public sealed record AgentReport(string Request, string Response, int CompletedTurns, int Tools,
    DateTimeOffset? Started, DateTimeOffset? Finished, UsageSnapshot? Usage, IReadOnlyList<Operation> Recent)
{
    public IReadOnlyList<DateTimeOffset> OperationTimes { get; init; } = [];

    public static AgentReport From(string id, IEnumerable<ActivityEvent> records, UsageSnapshot? usage)
    {
        var events = records.Where(e => e.SessionId == id).OrderByDescending(e => e.Timestamp)
            .DistinctBy(e => e.Id).Take(300).ToArray();
        var actions = Operations.Project(events, new HashSet<string> { id });
        var turns = events.Where(e => e.Kind is "task_started" or "task_complete" or "TurnComplete").ToArray();
        var current = turns.FirstOrDefault();
        var start = current?.Kind == "task_started" ? current :
            string.IsNullOrEmpty(current?.TurnId) ? null :
            turns.FirstOrDefault(e => e.TurnId == current.TurnId && e.Kind == "task_started");
        var end = current?.Kind is "TurnComplete" or "task_complete" ? current : null;
        string Message(string kind) => events.FirstOrDefault(e => e.Kind == kind) is { } item
            ? Operations.Safe(item.Detail, 300).ReplaceLineEndings(" ").Trim() : "";
        return new(Message("UserMessage"), Message("AgentMessage"),
            turns.Where(e => e.Kind != "task_started").DistinctBy(e => e.TurnId ?? e.Id).Count(),
            actions.Count(x => x.Group == "Tool"), start?.Timestamp, end?.Timestamp,
            usage?.SessionId == id ? usage : null, actions.Take(8).ToArray())
            { OperationTimes = actions.Select(action => action.At).ToArray() };
    }
}
