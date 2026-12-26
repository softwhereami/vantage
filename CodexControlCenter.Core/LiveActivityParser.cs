using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexControlCenter.Core;

internal static class ActivityText
{
    public static string Clean(string value, int limit)
    {
        value = value[..Math.Min(value.Length, limit)];
        value = Regex.Replace(value, @"(?i)(bearer\s+)[^\s\""']+", "$1[redacted]");
        return Regex.Replace(value, @"(?i)((?:api[_-]?key|access[_-]?token|refresh[_-]?token|password|authorization|secret)\s*[=:]\s*)[^\s,;\""']+", "$1[redacted]");
    }
}

public static class LiveActivityParser
{
    public static ActivityEvent? Parse(string method, JsonElement parameters, DateTimeOffset observedAt)
    {
        if (parameters.ValueKind != JsonValueKind.Object) return null;
        string? Read(string key) => parameters.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var session = Read("threadId");
        if (string.IsNullOrWhiteSpace(session)) return null;
        var turn = Read("turnId");
        if (method is "item/started" or "item/completed")
        {
            if (!parameters.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) return null;
            using var wrapper = JsonDocument.Parse(JsonSerializer.Serialize(new { turn_id = turn }));
            var parsed = RolloutParser.ParseItem(session, observedAt, wrapper.RootElement, item, id.GetString()!,
                fileChangeStarted: method == "item/started");
            if (parsed is null && method == "item/started" &&
                item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.GetString() == "fileChange")
                return new ActivityEvent(session + ":item:" + id.GetString() + ":started", session, "FileChange",
                    "File change started", "", observedAt, turn, "Codex live activity");
            if (parsed is null) return null;
            return method == "item/started"
                ? parsed with { ExitCode = null, Id = parsed.Id + ":started", Title = "Started: " + parsed.Title, Source = "Codex live activity" }
                : parsed with { Source = "Codex live activity" };
        }
        if (method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" or "item/permissions/requestApproval")
        {
            var itemId = Read("itemId");
            if (string.IsNullOrWhiteSpace(itemId)) return null;
            return new ActivityEvent(session + ":approval:" + itemId + ":" + method, session, "Permission",
                "Approval requested", ActivityText.Clean(Read("reason") ?? method, 2048), observedAt, turn, "Codex live activity");
        }
        if (method == "error")
            return new ActivityEvent(session + ":error:" + observedAt.ToUnixTimeMilliseconds(), session, "Error",
                "Codex reported an error", "", observedAt, turn, "Codex live activity");
        return null;
    }
}

