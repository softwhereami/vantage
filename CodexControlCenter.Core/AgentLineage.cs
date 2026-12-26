namespace CodexControlCenter.Core;

// Only recorded parent thread IDs establish ownership. Names and paths are display data.
public static class AgentLineage
{
    public static IReadOnlyList<SessionInfo> Descendants(IEnumerable<SessionInfo> discovered,
        IReadOnlyList<string> physicalThreads)
    {
        var roots = physicalThreads.ToHashSet(StringComparer.Ordinal);
        var byParent = discovered.Where(s => !string.IsNullOrWhiteSpace(s.Id))
            .GroupBy(s => s.Id,StringComparer.Ordinal)
            .Where(g => g.Count() == 1 && !roots.Contains(g.Key))
            .Select(g => g.Single())
            .Where(s => s.IsSubagent && !string.IsNullOrWhiteSpace(s.ParentThreadId))
            .ToLookup(s => s.ParentThreadId!,StringComparer.Ordinal);
        var pending = new Queue<string>(roots);
        var result = new List<SessionInfo>();
        while (pending.TryDequeue(out var parent))
            foreach (var child in byParent[parent].OrderByDescending(s => s.LastActivityAt))
            {
                result.Add(child);
                pending.Enqueue(child.Id);
            }
        return result;
    }
}
