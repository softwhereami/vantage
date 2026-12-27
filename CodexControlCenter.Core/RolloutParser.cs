using System.Text;
using System.Text.Json;

namespace CodexControlCenter.Core;

public static class RolloutParser
{
    public static ParsedRecord Parse(string sessionId, string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        var recordType = String(root, "type");
        if (!TryObject(root, "payload", out var payload)) return new(null, null);
        var timestamp = Time(root, "timestamp") ?? DateTimeOffset.UnixEpoch;
        var ordinal = Long(root, "ordinal")?.ToString() ?? timestamp.ToUnixTimeMilliseconds().ToString();

        if (recordType == "compacted")
            return new(new ActivityEvent($"{sessionId}:compacted:{ordinal}", sessionId,
                "ContextCompaction", "Context compacted", "", timestamp, null), null);

        if (recordType == "turn_context")
        {
            var model = String(payload, "model");
            var effort = String(payload, "effort");
            if (model is not null || effort is not null)
                return new(new ActivityEvent($"{sessionId}:settings:{ordinal}", sessionId, "TurnSettings",
                    "Turn settings", $"Model: {model ?? "Unavailable"}\nReasoning: {effort ?? "Unavailable"}",
                    timestamp, String(payload, "turn_id")), null);
        }

        if (recordType == "event_msg")
        {
            var eventType = String(payload, "type");
            if (eventType == "error")
                return new(new ActivityEvent($"{sessionId}:error:{ordinal}", sessionId, "Error",
                    "Codex reported an error", ActivityText.Clean(String(payload, "message") ?? "", 2048),
                    timestamp, String(payload, "turn_id")), null);
            if (eventType == "token_count")
                return new(null, ParseUsage(sessionId, timestamp, payload));
            if (eventType == "item_completed" && TryObject(payload, "item", out var item))
                return new(ParseItem(sessionId, timestamp, payload, item, ordinal), null);
            if (eventType is "task_started" or "task_complete")
            {
                var turnId = String(payload, "turn_id");
                var title = eventType == "task_started" ? "Turn started" : "Turn completed";
                return new(new ActivityEvent($"{sessionId}:event:{ordinal}", sessionId,
                    eventType, title, "", timestamp, turnId), null);
            }
            return new(null, null);
        }

        // Function calls may be the only durable record of a tool invocation.
        if (recordType == "response_item" && String(payload, "type") is "function_call" or "custom_tool_call")
        {
            var callId = String(payload, "call_id");
            var name = String(payload, "name");
            if (!string.IsNullOrWhiteSpace(callId) && !string.IsNullOrWhiteSpace(name))
                return new(new ActivityEvent($"{sessionId}:call:{callId}", sessionId, "ToolCall",
                    ActivityText.Clean("Tool " + name, 160), "Invocation recorded", timestamp, null), null);
        }

        // Legacy records without item/completed can still contain visible messages.
        if (recordType == "response_item" && String(payload, "type") == "message")
        {
            var role = String(payload, "role");
            if (role is not ("user" or "assistant")) return new(null, null);
            var text = TextContent(payload);
            if (string.IsNullOrWhiteSpace(text)) return new(null, null);
            var itemId = String(payload, "id") ?? ordinal;
            return new(new ActivityEvent($"{sessionId}:item:{itemId}", sessionId,
                role == "user" ? "UserMessage" : "AgentMessage",
                role == "user" ? "You" : "Codex", text, timestamp, null), null);
        }
        return new(null, null);
    }

    internal static ActivityEvent? ParseItem(string sessionId, DateTimeOffset timestamp,
        JsonElement payload, JsonElement item, string ordinal, bool fileChangeStarted = false)
    {
        var rawKind = String(item, "type");
        var kind = rawKind is { Length: > 0 } ? char.ToUpperInvariant(rawKind[0]) + rawKind[1..] : rawKind;
        var itemId = String(item, "id") ?? ordinal;
        var eventId = $"{sessionId}:item:{itemId}";
        var turnId = String(payload, "turn_id");
        return kind switch
        {
            "UserMessage" => Message("You", "UserMessage"),
            "AgentMessage" => Message("Codex", "AgentMessage"),
            "CommandExecution" => Command(),
            "FileChange" => FileChange(),
            "ContextCompaction" => new ActivityEvent(eventId, sessionId, kind, "Context compacted", "", timestamp, turnId),
                        "SubAgentActivity" => AgentActivity(),
            "CollabAgentToolCall" => Named("SubAgentActivity", "Subagent " + (String(item, "tool") ?? "activity"),
                String(item, "status")),
            "McpToolCall" => Named("McpToolCall", "Tool " + (String(item, "server") ?? "MCP") + "/" + (String(item, "tool") ?? "call"), String(item, "status")),
            "DynamicToolCall" => Named("ToolCall", "Tool " + (String(item, "tool") ?? "call"), String(item, "status")),
            "WebSearch" => Named("WebSearch", "Web search", String(item, "query")),
            "ImageView" => Named("ImageView", "Image viewed", String(item, "path")),
            "FileRead" => ReadFile(),
            "ImageGeneration" => Named("ImageGeneration", "Image generation", String(item, "status")),
            "Plan" => Named("Plan", "Plan", String(item, "text")),
            "EnteredReviewMode" => Named("Review", "Review started", String(item, "review")),
            "ExitedReviewMode" => Named("Review", "Review ended", String(item, "review")),
            _ => null
        };

        ActivityEvent? Message(string title, string eventKind)
        {
            var content = String(item, "text") ?? TextContent(item);
            return string.IsNullOrWhiteSpace(content) ? null
                : new ActivityEvent(eventId, sessionId, eventKind, title, ActivityText.Clean(content, 32768), timestamp, turnId);
        }

        ActivityEvent Named(string eventKind, string title, string? detail) => new(eventId, sessionId, eventKind, ActivityText.Clean(title, 160), ActivityText.Clean(detail ?? "", 8192), timestamp, turnId);

        ActivityEvent Command()
        {
            var command = String(item, "command") ?? "Command";
            var output = String(item, "aggregatedOutput") ?? String(item, "aggregated_output")
                ?? String(item, "formatted_output") ?? "";
            var exit = Long(item, "exitCode") ?? Long(item, "exit_code");
            var title = OneLine(ActivityText.Clean(command, 4096), 160);
            var detail = new StringBuilder(command);
            if (exit is not null) detail.Append("\nExit code: ").Append(exit);
            if (output.Length > 0) detail.Append("\n\n").Append(output);
            var cwd = String(item, "cwd");
            var durationMs = Long(item, "durationMs") ?? Long(item, "duration_ms");
            var startedAt = durationMs is >= 0 && durationMs <= (timestamp - DateTimeOffset.MinValue).TotalMilliseconds
                ? (DateTimeOffset?)timestamp.AddMilliseconds(-durationMs.Value) : null;
            var testRun = exit is not null && cwd is { Length: > 0 and <= 4096 } && !cwd.Any(char.IsControl) &&
                ActivityText.Clean(cwd, 4096) == cwd && TestFreshness.TryParseDotnetTest(command, out _)
                ? new RecordedTestRun(command, cwd, startedAt) : null;
            return new ActivityEvent(eventId, sessionId, "CommandExecution", title,
                ActivityText.Clean(detail.ToString(), 16384), timestamp, turnId) { TestRun = testRun, ExitCode = exit };
        }

        ActivityEvent? FileChange()
        {
            // Completion of an item alone does not establish that its patch succeeded.
            var status = String(item, "status");
            if ((fileChangeStarted ? status is "failed" or "declined" : status != "completed") ||
                !TryProperty(item, "changes", out var changes)) return null;
            var entries = new List<string>();
            var paths = new StringBuilder();
            if (changes.ValueKind == JsonValueKind.Object)
            {
                foreach (var change in changes.EnumerateObject())
                    AddChange(change.Name, change.Value);
            }
            else if (changes.ValueKind == JsonValueKind.Array)
            {
                foreach (var change in changes.EnumerateArray())
                    AddChange(String(change, "path"), change);
            }
            if (entries.Count == 0) return null;
            return new ActivityEvent(eventId, sessionId, kind,
                entries.Count == 1 ? OneLine(ActivityText.Clean(entries[0], 160), 160) : $"Changed {entries.Count} files",
                ActivityText.Clean(string.Join("\n\n", entries), 16384), timestamp, turnId)
                { ChangedPaths = paths.ToString() };

            void AddChange(string? path, JsonElement change)
            {
                if (string.IsNullOrWhiteSpace(path) || change.ValueKind != JsonValueKind.Object) return;
                var operation = String(change, "type") ?? String(change, "kind");
                if (TryObject(change, "kind", out var changeKind)) operation = String(changeKind, "type");
                var displayPath = ActivityText.Clean(path, 1024);
                if (path == displayPath && paths.Length + path.Length + 1 <= 65536 &&
                    !path.Any(char.IsControl) && Path.IsPathFullyQualified(path))
                    paths.Append(path).Append('\n');
                var entry = $"{operation ?? "change"} {displayPath}";
                var diff = String(change, "diff") ?? String(change, "unified_diff") ?? String(change, "unifiedDiff")
                    ?? String(change, "content");
                if (!string.IsNullOrEmpty(diff)) entry += "\n" + diff;
                entries.Add(entry);
            }
        }

        ActivityEvent? ReadFile()
        {
            if (String(item, "path") is not { Length: > 0 } path) return null;
            var start = Long(item, "startLine") ?? Long(item, "start_line");
            var end = Long(item, "endLine") ?? Long(item, "end_line");
            var excerpt = String(item, "text") ?? String(item, "content");
            var range = start is > 0 ? $"\nLine {start}" + (end >= start ? $"–{end}" : "") : "";
            return Named("FileRead", "File viewed", path + range + (excerpt is { Length: > 0 } ? "\n\n" + excerpt : ""));
        }

        ActivityEvent? AgentActivity()
        {
            var action = String(item, "kind");
            if (action is not ("started" or "interacted" or "completed")) return null;
            var agent = String(item, "agentPath") ?? String(item, "agentThreadId") ?? String(item, "agent_path") ?? String(item, "agent_thread_id") ?? "Subagent";
            return new ActivityEvent(eventId, sessionId, "SubAgentActivity",
                $"Subagent {action}", agent, timestamp, turnId);
        }
    }

    private static UsageSnapshot ParseUsage(string sessionId, DateTimeOffset timestamp, JsonElement payload)
    {
        TryObject(payload, "info", out var info);
        TryObject(info, "total_token_usage", out var total);
        TryObject(info, "last_token_usage", out var last);
        TryObject(payload, "rate_limits", out var limits);
        var primary = TryObject(limits, "primary", out var p) ? ParseWindow(p) : null;
        var secondary = TryObject(limits, "secondary", out var s) ? ParseWindow(s) : null;
        var windows = new[] { primary, secondary };
        return new UsageSnapshot(sessionId, timestamp,
            Long(total, "input_tokens"), Long(total, "cached_input_tokens"),
            Long(total, "output_tokens"), Long(total, "reasoning_output_tokens"),
            Long(info, "model_context_window"),
            windows.FirstOrDefault(w => w?.WindowMinutes == 300),
            windows.FirstOrDefault(w => w?.WindowMinutes == 10080),
            "Cached Codex session record", Long(last, "total_tokens"), Long(total, "total_tokens"));
    }

    private static RateWindow? ParseWindow(JsonElement element)
    {
        if (!TryProperty(element, "used_percent", out var used)
            || used.ValueKind != JsonValueKind.Number) return null;
        var minutes = Long(element, "window_minutes");
        var reset = Long(element, "resets_at");
        return new RateWindow(used.GetDouble(), minutes is > 0 and <= int.MaxValue ? (int?)minutes : null,
            reset is >= -62135596800 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(reset.Value) : null);
    }

    private static string TextContent(JsonElement element)
    {
        if (!TryProperty(element, "content", out var content) || content.ValueKind != JsonValueKind.Array)
            return "";
        var text = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            var value = String(part, "text");
            if (string.IsNullOrEmpty(value)) continue;
            if (text.Length > 0) text.AppendLine();
            text.Append(value);
        }
        return text.ToString();
    }

    private static string OneLine(string value, int maxLength)
    {
        var first = value.Split(['\r', '\n'], 2)[0];
        return first.Length <= maxLength ? first : first[..maxLength] + "…";
    }

    private static bool TryObject(JsonElement element, string property, out JsonElement value)
    {
        if (TryProperty(element, property, out value) && value.ValueKind == JsonValueKind.Object) return true;
        value = default;
        return false;
    }

    private static bool TryProperty(JsonElement element, string property, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out value)) return true;
        value = default;
        return false;
    }

    private static string? String(JsonElement element, string property) =>
        TryProperty(element, property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static long? Long(JsonElement element, string property) =>
        TryProperty(element, property, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var result) ? result : null;

    private static DateTimeOffset? Time(JsonElement element, string property) =>
        DateTimeOffset.TryParse(String(element, property), out var value) ? value : null;
}



