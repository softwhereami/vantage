namespace CodexControlCenter.Core;

public static class ManualReply
{
    public static bool TryMatch(string value,IEnumerable<string> tasks,out string task,out string body)
    {
        task = body = "";
        var parts = value.Trim().Split('\n',2);
        if (parts.Length != 2 || !parts[0].StartsWith("REPLY ",StringComparison.Ordinal)) return false;
        var id = parts[0][6..].Trim();
        if (!Guid.TryParseExact(id,"N",out _) || !tasks.Contains("Task " + id, StringComparer.Ordinal)) return false;
        task = id; body = SessionExporter.Redact(parts[1].Trim());
        return body.Length is > 0 and <= 18000;
    }
}
