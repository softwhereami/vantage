namespace CodexControlCenter.Core;

public sealed record SessionInfo(
    string Id,
    string Name,
    string WorkingDirectory,
    string LogPath,
    string CodexVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastActivityAt,
    bool IsCompressed,
    string? ParentThreadId = null,
    string? AgentNickname = null,
    string? AgentRole = null,
    string? AgentPath = null,
    bool IsSubagent = false);

public sealed record ActivityEvent(
    string Id,
    string SessionId,
    string Kind,
    string Title,
    string Detail,
    DateTimeOffset Timestamp,
    string? TurnId,
    string Source = "Codex session record")
{
    // Newline-separated paths from structured file changes, independent of truncated diff text.
    // Null identifies legacy records without a path list.
    internal string? ChangedPaths { get; init; }
    public RecordedTestRun? TestRun { get; init; }
    public TimeSpan? ObservedDuration { get; init; }
    public long? ExitCode { get; init; }

    public string AlertKey(IEnumerable<SessionInfo> agents)
    {
        if (Kind != "SubAgentActivity" || !Title.Contains("completed", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(Detail) || Detail == "Subagent") return Id;
        var agent = agents.FirstOrDefault(child => child.Id.Equals(Detail, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(child.AgentPath, Detail, StringComparison.OrdinalIgnoreCase));
        return agent is not null || Guid.TryParse(Detail, out _)
            ? $"{SessionId}:agent-finished:{agent?.Id ?? Detail}"
            : $"{SessionId}:agent-finished:{TurnId ?? "unknown"}:{Detail}";
    }

    public bool TryGetEditedFile(out string file, out int line)
    {
        file = "";
        line = 0;
        if (Kind != "FileChange" || Detail.Length == 0) return false;
        var first = Detail.Split('\n', 2)[0].TrimEnd('\r');
        var separator = first.IndexOf(' ');
        if (separator < 0 || separator == first.Length - 1) return false;
        file = first[(separator + 1)..];
        var hunk = System.Text.RegularExpressions.Regex.Match(Detail, @"(?m)^@@ -[0-9,]+ \+([0-9]+)");
        if (hunk.Success) int.TryParse(hunk.Groups[1].Value, out line);
        return true;
    }
}

public sealed record RateWindow(
    double UsedPercent,
    int? WindowMinutes,
    DateTimeOffset? ResetsAt);

public sealed record UsageSnapshot(
    string SessionId,
    DateTimeOffset ObservedAt,
    long? InputTokens,
    long? CachedInputTokens,
    long? OutputTokens,
    long? ReasoningTokens,
    long? ContextWindowTokens,
    RateWindow? FiveHour,
    RateWindow? Weekly,
    string Source,
    long? LastContextTokens = null,
    long? TotalReportedTokens = null);

public sealed record ParsedRecord(ActivityEvent? Event, UsageSnapshot? Usage);
