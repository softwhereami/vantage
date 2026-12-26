using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class SessionPolicyBehaviorTests
{
    [Fact]
    public void ResourceChoiceAttachesOnlyAvailableAlwaysAndOnceEntries()
    {
        SessionResourceRule Rule(string id, ResourcePolicy policy, bool enabled = true) =>
            new(new SessionResource("skill", id, id, id, enabled), policy);
        var resources = SessionResourcePolicy.ExplicitAttachments([
            Rule("permanent", ResourcePolicy.Always), Rule("next", ResourcePolicy.Once),
            Rule("off", ResourcePolicy.Off), Rule("default", ResourcePolicy.WhenNeeded),
            Rule("unavailable", ResourcePolicy.Always, false)
        ]);
        Assert.Equal(new[] { "permanent", "next" }, resources.Select(resource => resource.Id));
    }

    [Fact]
    public void PluginSwitchPreservesDisablesOwnedByAnotherClient()
    {
        var rule = new SessionResourceRule(new("plugin", "local@market", "Local", "", true), ResourcePolicy.Off);
        var (disabled, owned) = SessionResourcePolicy.PluginDisables(["other@market", "previous@market"], ["previous@market"], [rule]);
        Assert.Equal(new[] { "local@market", "other@market" }, disabled);
        Assert.Equal(new[] { "local@market" }, owned);
        var (restored, _) = SessionResourcePolicy.PluginDisables(disabled, owned, []);
        Assert.Equal(new[] { "other@market" }, restored);
    }

    [Fact]
    public void OneTimeAttachmentDisplacesOptionalAttachmentWhenBudgetIsTight()
    {
        var optional = ContextEntry.Attach("Optional log", new string('a', 22_000), "test") with { Policy = ContextPolicy.Auto };
        var explicitText = ContextEntry.Attach("Requested log", new string('b', 2400), "test");
        var result = ContextEngine.Prepare("Fix this", [optional, explicitText]);
        Assert.Contains(result.Decisions, decision => decision.Entry == explicitText && decision.Included && decision.ConsumeOnAcceptance);
        Assert.Contains(result.Decisions, decision => decision.Entry == optional && !decision.Included);
    }

    [Fact]
    public void LiveAndRecordedCompletionHaveTheSameAlertIdentity()
    {
        var agent = new SessionInfo("child", "Reviewer", "", "", "", default, default, false,
            AgentPath: "parent/reviewer", IsSubagent: true);
        var live = new ActivityEvent("live-item", "parent", "SubAgentActivity", "Subagent completed", "child", default, "turn");
        var recorded = live with { Id = "recorded-item", Detail = "parent/reviewer" };
        Assert.Equal(live.AlertKey([agent]), recorded.AlertKey([agent]));
    }
}
