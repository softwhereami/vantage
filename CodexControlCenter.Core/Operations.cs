namespace CodexControlCenter.Core;

// A projection over a single account's existing event feed. Never retain message bodies.
public sealed record Operation(string Id, string Thread, string? Turn, DateTimeOffset At,
    string Group, string Label, string Source, string Evidence, bool NeedsAttention)
{
    public override string ToString() => $"{At.LocalDateTime:HH:mm:ss}  {Group,-11}  {Label}";
}

public static class Operations
{
    public static bool NeedsAttention(ActivityEvent e) =>
        e.Kind is "Error" or "Conflict" or "Question" || e.ExitCode is not (null or 0);

    public static string Budget(UsageSnapshot? usage) =>
        usage is { ContextWindowTokens: > 0 and var total, LastContextTokens: >= 0 and var used }
            ? $"{used:N0} / {total:N0} tokens · {(double)used / total:P1} · {usage.ObservedAt.LocalDateTime:t}"
            : "Context budget unknown";

    public static IReadOnlyList<Operation> Project(IEnumerable<ActivityEvent> feed, IReadOnlySet<string> threads)
    {
        var rows = new List<Operation>();
        var seen = new HashSet<(string, string)>();
        foreach (var e in feed)
        {
            if (!threads.Contains(e.SessionId) || !seen.Add((e.SessionId,e.Id))) continue;
            var group = e.Kind switch
            {
                "ToolCall" or "CommandExecution" or "McpToolCall" or "WebSearch" => "Tool",
                "FileRead" or "ImageView" => "Observed",
                "ContextReceipt" => "Submitted",
                "ContextCompaction" => "Compaction",
                "SubAgentActivity" or "AgentAssignment" => "Agent",
                "Vault" or "FileChange" or "Build" or "Test" or "Git" or "Review" or "Checkpoint" or "Browser" => e.Kind,
                "Error" or "Conflict" or "Question" or "Permission" => "Decision",
                "TurnComplete" or "task_started" or "task_complete" => "Turn",
                _ => null
            };
            if (group is null) continue;
            var evidence = e.Kind is "FileRead" or "FileChange" or "ImageView"
                ? e.Detail.Split('\n', 2)[0] : e.Detail;
            if (e.ExitCode.HasValue) evidence = $"Exit {e.ExitCode}\n" + evidence;
            if (e.ObservedDuration is { } elapsed) evidence = $"Observed {elapsed.TotalMilliseconds:N0} ms\n" + evidence;
            rows.Add(new(e.Id, e.SessionId, e.TurnId, e.Timestamp, group, Safe(e.Title, 180), e.Source,
                Safe(evidence, 1800), NeedsAttention(e)));
            if (rows.Count == 500) break;
        }
        return rows;
    }

    public static string ContextSummary(IReadOnlyList<Operation> rows)
    {
        var reads = rows.Where(r => r.Group == "Observed" && r.Evidence.Length > 0).ToArray();
        var repeated = reads.GroupBy(r => (r.Thread, r.Evidence)).Where(g => g.Count() > 1)
            .OrderByDescending(g => g.Count()).FirstOrDefault();
        string repeat = repeated is null ? "" : $" · {repeated.Count()}× {Safe(repeated.Key.Evidence,96)}";
        var compact = rows.Where(r => r.Group == "Compaction").MaxBy(r => r.At);
        return $"{reads.Length} observed · {rows.Count(r => r.Group == "Submitted")} submission receipts" +
            $" · {rows.Count(r => r.Group == "Vault")} Vault events" + repeat +
            (compact is null ? "" : $" · compacted {compact.At.LocalDateTime:g}");
    }

    public sealed record ExecutionBranch(string Thread, string? Turn, string Record, IReadOnlyList<Operation> Events);

    public static IEnumerable<ExecutionBranch> Execution(IEnumerable<Operation> rows)
    {
        foreach (var group in rows.Where(x => x.Group is "Agent" or "Tool" or "Turn" or "Decision")
                     .GroupBy(r => (r.Thread,r.Turn)))
        {
            var events = group.OrderBy(r => r.At).ToArray();
            var start = events.FirstOrDefault(x => x.Group == "Turn" && x.Label == "Turn started");
            var end = events.LastOrDefault(x => x.Group == "Turn" && x.Label == "Turn completed");
            var record = group.Key.Turn is null ? "Turn unknown" :
                end is null ? (start is null ? "Observed" : "Started · outcome unknown") : "Completed";
            if (group.Key.Turn is not null && end is not null && start is not null && end.At >= start.At)
                record += $" · {(end.At - start.At).TotalSeconds:N1} s";
            if (events.Any(x => x.NeedsAttention)) record += " · attention";
            yield return new(group.Key.Thread,group.Key.Turn,record,events);
        }
    }

    public static string Safe(string value, int limit)
    {
        var clean = SessionExporter.Redact(value[..Math.Min(value.Length, 4000)]);
        return clean.Length > limit ? clean[..limit] + "…" : clean;
    }

    public static string AgentInstructions(IReadOnlyList<AgentProfile> profiles, AgentPlan? plan = null)
    {
        if (profiles.Count == 0) return "";
        var lines = new List<string> {
            $"Use at most {profiles.Count} selected subagent(s) for this task, only where useful. Do not make extra model calls to choose agents.",
            $"Run at most {Math.Min(profiles.Count,plan?.RequestedConcurrency ?? 1)} selected subagent(s) concurrently.",
            "These are requests within existing runtime permissions. Do not enable resources or expand access." };
        foreach (var p in profiles)
        {
            lines.Add("\n" + p.Name);
            void Add(string name, string value) { if (!string.IsNullOrWhiteSpace(value)) lines.Add($"{name}: {value}"); }
            if (plan?.Tasks?.TryGetValue(p.Id,out var task) == true) Add("Task for this turn",task);
            Add("Role",p.Role); Add("Instructions",p.Persona); Add("Requested scope",p.Scope);
            Add("Model preference",p.Model); Add("Reasoning",p.Effort); Add("Tools",p.Tools);
            Add("Vault",p.Vault); Add("Budget",p.Budget); Add("Environment",p.Environment);
            Add("Lifetime",p.Lifetime);
            foreach (var pair in p.Resources ?? []) Add("Resource preference", $"{pair.Key} · {pair.Value}");
        }
        return string.Join("\n",lines);
    }
}
