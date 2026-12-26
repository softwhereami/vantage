using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed partial class CodexAppServerConnection
{
    public async Task<string?> FindFirefoxServerAsync(string threadId, CancellationToken token)
    {
        string? cursor = null;
        for (var page = 0; page < 4; page++)
        {
            var result = await RequestAsync("mcpServerStatus/list", new { threadId, detail = "toolsAndAuthOnly", limit = 40, cursor }, token);
            foreach (var server in Entries(result, "data"))
            {
                var name = Text(server, "name");
                if (name.Contains("firefox", StringComparison.OrdinalIgnoreCase) &&
                    server.TryGetProperty("tools", out var offered) && offered.ValueKind == JsonValueKind.Object &&
                    offered.TryGetProperty("screenshot_page", out _) && offered.TryGetProperty("navigate_page", out _)) return name;
            }
            cursor = Text(result, "nextCursor");
            if (string.IsNullOrEmpty(cursor)) return null;
        }
        return null;
    }

    public async Task<byte[]> GetFirefoxScreenshotAsync(string threadId, string server, string? address, CancellationToken token)
    {
        if (address is not null)
            await CallFirefoxAsync(threadId, server, "navigate_page", new { type = "url", url = address }, token);
        var result = await CallFirefoxAsync(threadId, server, "screenshot_page", new { }, token);
        foreach (var part in Entries(result, "content"))
        {
            if (Text(part, "type") != "image" || Text(part, "mimeType") is not ("image/png" or "image/jpeg")) continue;
            var value = Text(part, "data");
            if (value.Length is > 0 and <= 14_000_000) return Convert.FromBase64String(value);
        }
        throw new InvalidDataException("Firefox MCP did not return an image.");
    }

    public async Task<string> GetFirefoxSnapshotAsync(string threadId, string server, CancellationToken token)
    {
        var result = await CallFirefoxAsync(threadId, server, "take_snapshot", new { includeText = true, maxLines = 120 }, token);
        return result.GetRawText();
    }

    public async Task InteractFirefoxAsync(string threadId, string server, string tool, object arguments, CancellationToken token)
    {
        if (tool is not ("click_by_uid" or "fill_by_uid" or "press_key" or "type_text"))
            throw new ArgumentException("Unsupported Firefox interaction.", nameof(tool));
        await CallFirefoxAsync(threadId, server, tool, arguments, token);
    }

    private async Task<JsonElement> CallFirefoxAsync(string threadId, string server, string tool, object arguments, CancellationToken token)
    {
        var result = await RequestAsync("mcpServer/tool/call", new { threadId, server, tool, arguments }, token);
        if (Flag(result, "isError")) throw new InvalidOperationException($"Firefox MCP could not run {tool.Replace('_', ' ')}.");
        return result;
    }
}
