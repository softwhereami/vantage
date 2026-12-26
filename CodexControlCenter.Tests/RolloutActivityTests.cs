using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class RolloutActivityTests
{
    private static ActivityEvent? ParseItem(string item) => RolloutParser.Parse("s",
        """{"timestamp":"2026-12-16T12:00:00Z","type":"event_msg","payload":{"type":"item_completed","turn_id":"t","item":""" + item + "}}").Event;

    [Fact]
    public void CompletedPatchIncludesPathsAndDiffs()
    {
        var activity = ParseItem("""{"type":"FileChange","id":"1","status":"completed","changes":{"a.cs":{"type":"update","content":"-old\n+new"},"b.cs":{"type":"add","content":"new"}}}""");
        Assert.NotNull(activity);
        Assert.Equal("Changed 2 files", activity.Title);
        Assert.Contains("update a.cs\n-old\n+new", activity.Detail);
        Assert.Contains("add b.cs", activity.Detail);
        Assert.Equal("t", activity.TurnId);
        Assert.True(activity.TryGetEditedFile(out var path, out var line));
        Assert.Equal("a.cs", path);
        Assert.Equal(0, line);
    }

    [Fact]
    public void RecordedEditOpensTheFirstPatchedLine()
    {
        var activity = ParseItem("""{"type":"FileChange","id":"5","status":"completed","changes":[{"path":"code/one two.cs","kind":{"type":"update"},"diff":"@@ -10,2 +12,3 @@\n+new"}]}""");
        Assert.NotNull(activity);
        Assert.True(activity.TryGetEditedFile(out var path, out var line));
        Assert.Equal("code/one two.cs", path);
        Assert.Equal(12, line);
    }

    [Fact]
    public void FailedPatchDoesNotClaimFilesChanged()
    {
        Assert.Null(ParseItem("""{"type":"FileChange","id":"1","status":"failed","changes":{"a":{"type":"add","content":"x"}}}"""));
    }

    [Fact]
    public void AgentAndCompactionExposeOnlyMetadata()
    {
        var agent = ParseItem("""{"type":"SubAgentActivity","id":"2","kind":"started","agent_path":"worker"}""");
        Assert.Equal("Subagent started", agent?.Title);
        Assert.Equal("worker", agent?.Detail);
        Assert.Equal("ContextCompaction", ParseItem("""{"type":"ContextCompaction","id":"3"}""")?.Kind);
        var compacted = RolloutParser.Parse("s", """{"type":"compacted","payload":{"message":"private","replacement_history":[]}}""").Event;
        Assert.Equal("ContextCompaction", compacted?.Kind);
        Assert.Equal("", compacted?.Detail);
    }

    [Fact]
    public void ProtocolPatchArrayIsSupported()
    {
        var activity = ParseItem("""{"type":"FileChange","id":"4","status":"completed","changes":[{"path":"a","kind":{"type":"update"},"diff":"+x"}]}""");
        Assert.Equal("update a", activity?.Title);
        Assert.Contains("+x", activity?.Detail);
    }
}
