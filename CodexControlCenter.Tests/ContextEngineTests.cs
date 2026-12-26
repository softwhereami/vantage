using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class ContextEngineTests
{
    [Fact]
    public void PreviewHonorsPoliciesAndDoesNotDuplicateOrSilentlyTruncate()
    {
        var pin = ContextEntry.Attach("Code", "selected code", "User selection") with { Policy = ContextPolicy.Pin };
        var duplicate = ContextEntry.Attach("Git", "selected code\r\n", "Selected diff");
        var excluded = ContextEntry.Attach("Vault", "excluded secret", "Selected note") with { Policy = ContextPolicy.Exclude };
        var auto = ContextEntry.Attach("Tool", "auto excerpt", "Selected diagnostic") with { Policy = ContextPolicy.Auto };
        var big = ContextEntry.Attach("Logs", new string('x', 9_000), "Explicit excerpt");
        var preview = ContextEngine.Prepare("Fix the tests", [duplicate, excluded, auto, pin, big], CapsuleDepth.Minimal);

        Assert.Equal("Fix the tests\n\n--- Code ---\nselected code", preview.OutboundText);
        Assert.Equal(pin.Id, Assert.Single(preview.Decisions, decision => decision.Included).Entry.Id);
        Assert.Contains(preview.Decisions, decision => decision.Entry == duplicate &&
            decision.Reason == "Duplicate text" && decision.ConsumeOnAcceptance);
        Assert.Contains(preview.Decisions, decision => decision.Entry == big && decision.Reason == "Context budget exceeded");
    }

    [Fact]
    public void CapsuleContainsOnlyExplicitTaskFieldsAndExcerpts()
    {
        var capsule = new TaskCapsule("Review changes", "", "Read only", "Report findings", "", "Do not touch build output", "");
        var preview = ContextEngine.Simplify(capsule, [], CapsuleDepth.Minimal);
        Assert.Contains("Acceptance criteria\nReport findings", preview.OutboundText.Replace("\r\n", "\n"));
        Assert.DoesNotContain("Goal", preview.OutboundText);
        Assert.Empty(preview.Decisions);
    }
}
