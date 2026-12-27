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
    public void LocalTaskOutputsCarryRunMetadataAndIgnoreCommandsAndOutsidePaths()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(),"task-provenance"));
        var start = DateTimeOffset.UtcNow.AddSeconds(-10);
        var command = ProjectTaskEvidence.Command(Path.Combine(root,"dotnet.exe"),["test","--logger","result with spaces"]);
        var detail = ProjectTaskEvidence.Detail(command,0,
            "Created build/libs/my-mod.jar\n../outside.zip\n" + new string('a',13000),"password=not-for-recording");
        var task = new ActivityEvent("run","chat","Test","test",detail,DateTimeOffset.UtcNow,null,"Vantage")
            { TestRun=new(command,root,start), ExitCode=0 };
        Assert.Contains("dotnet test --logger \"result with spaces\"",detail);
        Assert.Contains("[output truncated]",detail);
        Assert.True(TestFreshness.IsTestResult(task));
        var artifact = Assert.Single(ReportedArtifacts.Extract([task]));
        Assert.Equal(Path.Combine(root,"build","libs","my-mod.jar"),artifact.Path);
        Assert.Same(task,artifact.Source);
        Assert.Empty(ReportedArtifacts.Extract([task with { Source="Codex session record" }]));
        Assert.Empty(ReportedArtifacts.Extract([task with { Detail="test build/fake.jar\nExit code: 0" }]));
        var edit = new ActivityEvent("edit","chat","FileChange","Edit","update app.cs",start.AddSeconds(1),null);
        Assert.True(TestFreshness.MayBeStale(task,edit));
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
