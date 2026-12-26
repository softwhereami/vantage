using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class ObservedAgentOverrideTests
{
    [Fact]
    public void OverridesUseTheEntireChildThreadId()
    {
        var directory = Directory.CreateTempSubdirectory("control-center-agent-");
        try
        {
            var store = new ObservedAgentOverrideStore(directory.FullName);
            var first = new ObservedAgentOverride("Reviewer", "Check the terminal path.");
            var second = new ObservedAgentOverride("Reviewer", "Check the file chooser.");
            store.Save("01a280dd-first", first);
            store.Save("01a280dd-second", second);

            var reopened = new ObservedAgentOverrideStore(directory.FullName);
            Assert.Equal(first, reopened.Load("01a280dd-first"));
            Assert.Equal(second, reopened.Load("01a280dd-second"));
            Assert.Equal(new ObservedAgentOverride(), reopened.Load("01a280dd-third"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void StagedChangesOmitUneditedFieldsAndRepresentClears()
    {
        var original = new ObservedAgentOverride("Reviewer", "Previous guidance");
        var current = original with { Notes = "" };
        var change = ObservedAgentChange.Between("child-id", "parent-id", "Edison", "/root/reviewer", original, current);

        Assert.NotNull(change);
        Assert.Equal("child-id", change.AgentId);
        Assert.Equal("parent-id", change.ParentThreadId);
        Assert.Equal("Edison", change.RuntimeName);
        Assert.Equal("/root/reviewer", change.RuntimePath);
        Assert.Null(change.Alias);
        Assert.Equal("", change.Notes);
        Assert.Null(ObservedAgentChange.Between("child-id", "parent-id", "Edison", "/root/reviewer", original, original));
    }
}
