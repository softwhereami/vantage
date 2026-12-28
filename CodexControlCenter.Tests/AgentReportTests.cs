using CodexControlCenter.Core;
using Xunit;

namespace CodexControlCenter.Tests;

public class AgentReportTests
{
    [Fact]
    public void ScopeAndRedactionApplyBeforeSummarizing()
    {
        var now = DateTimeOffset.UtcNow;
        var tool = new ActivityEvent("a","child","ToolCall","Check","password=fixture-secret",now,"one");
        var report = AgentReport.From("child", [
            tool, tool, tool with { SessionId = "other", Id = "outside" },
            tool with { Id = "prompt", Kind = "UserMessage" },
            tool with { Id = "response", SessionId = "other", Kind = "AgentMessage" }
        ], new("other",now,20,null,300,null,null,null,null,"test"));
        Assert.Equal(1,report.Tools);
        Assert.Equal(now, Assert.Single(report.OperationTimes));
        Assert.Null(report.Usage);
        Assert.Empty(report.Response);
        Assert.DoesNotContain("fixture-secret",report.Request);
        Assert.DoesNotContain("fixture-secret",Assert.Single(report.Recent).Evidence);
    }

    [Fact]
    public void TimingOnlyPairsEventsFromTheSameTurn()
    {
        var now = DateTimeOffset.UtcNow;
        var start = new ActivityEvent("start","child","task_started","","",now,"first");
        var end = start with { Id = "end", Kind = "task_complete", Timestamp = now.AddSeconds(12) };
        var report = AgentReport.From("child", [end, start, end with { Id="duplicate", Kind="TurnComplete" }], null);
        Assert.Equal(1,report.CompletedTurns);
        Assert.Equal(TimeSpan.FromSeconds(12),report.Finished - report.Started);
        Assert.Null(AgentReport.From("child",[start,end with { TurnId="other" }],null).Started);
    }
}
