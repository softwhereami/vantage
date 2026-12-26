using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public class LiveActivityParserTests
{
    [Fact]
    public void CompletedMatchesRolloutAndHidesReasoning()
    {
        using var live = JsonDocument.Parse("""{"threadId":"s","turnId":"t","item":{"type":"commandExecution","id":"i","command":"echo password=secret","status":"completed"}}""");
        var parsed = LiveActivityParser.Parse("item/completed", live.RootElement, DateTimeOffset.UnixEpoch)!;
        Assert.Equal("s:item:i", parsed.Id);
        Assert.DoesNotContain("password=secret", parsed.Detail);
        using var hidden = JsonDocument.Parse("""{"threadId":"s","item":{"type":"reasoning","id":"r","content":["private"]}}""");
        Assert.Null(LiveActivityParser.Parse("item/completed", hidden.RootElement, DateTimeOffset.UnixEpoch));
        var started = LiveActivityParser.Parse("item/started", live.RootElement, DateTimeOffset.UnixEpoch)!;
        Assert.NotEqual(parsed.Id, started.Id);
    }

    [Fact]
    public void BrowserAndToolsExposeOnlySelectedFields()
    {
        using var data = JsonDocument.Parse("""{"threadId":"s","item":{"type":"mcpToolCall","id":"i","server":"server","tool":"search","arguments":{"token":"secret"},"status":"completed"}}""");
        var parsed = LiveActivityParser.Parse("item/completed", data.RootElement, DateTimeOffset.UnixEpoch)!;
        Assert.Equal("McpToolCall", parsed.Kind);
        Assert.DoesNotContain("secret", parsed.Detail);
    }

    [Theory]
    [InlineData("item/completed", 0L, 0L)]
    [InlineData("item/completed", 1L, 1L)]
    [InlineData("item/completed", null, null)]
    [InlineData("item/started", 0L, null)]
    public void CommandExitIsReportedOnlyOnCompletion(string method, long? exitCode, long? expected)
    {
        var parameters = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            threadId = "session", turnId = "turn",
            item = new { type = "commandExecution", id = "item", command = "build", exitCode }
        });
        var activity = LiveActivityParser.Parse(method, parameters, DateTimeOffset.UtcNow);
        Assert.NotNull(activity);
        Assert.Equal(expected, activity.ExitCode);
    }
}
