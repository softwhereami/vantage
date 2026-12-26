using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class ReportedArtifactsTests
{
    [Fact]
    public void ExtractsReportedLocalFilesFromAssistantMessagesInTimeOrder()
    {
        var now = DateTimeOffset.UtcNow;
        var events = new[]
        {
            new ActivityEvent("1", "s", "AgentMessage", "Codex", "See [report](reports/test.pdf) and C:\\build\\mod.jar", now, "t"),
            new ActivityEvent("2", "s", "UserMessage", "You", "C:\\private\\input.png", now.AddSeconds(1), "t"),
            new ActivityEvent("3", "s", "AgentMessage", "Codex", "[remote](https://example.com/test.png)", now.AddSeconds(2), "t")
        };

        var results = ReportedArtifacts.Extract(events);

        Assert.Equal(new[] { "reports/test.pdf", @"C:\build\mod.jar" }, results.Select(item => item.Path));
        Assert.All(results, item => Assert.Equal("t", item.Source.TurnId));
    }

    [Fact]
    public void FindsRelativeBuildsAndUsesLatestReportWithoutIncludingUrlsOrExecutableSuffixes()
    {
        var now = DateTimeOffset.UtcNow;
        var events = new[]
        {
            new ActivityEvent("1", "s", "AgentMessage", "Codex", "build/libs/mod.jar", now, "old"),
            new ActivityEvent("2", "s", "AgentMessage", "Codex",
                "Updated `build\\libs\\mod.jar`. https://example.com/screenshot.png [remote](https://example.com/remote.png) install.jar.exe",
                now.AddSeconds(1), "new")
        };
        var item = Assert.Single(ReportedArtifacts.Extract(events));
        Assert.Equal(@"build\libs\mod.jar", item.Path);
        Assert.Equal("new", item.Source.TurnId);
    }
}
