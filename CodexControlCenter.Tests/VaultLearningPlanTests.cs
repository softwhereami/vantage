using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class VaultLearningPlanTests
{
    private static readonly VaultEntry Raw = new("project/01_RAW/evidence one.md", "Evidence", false);
    private static readonly VaultEntry Wiki = new("project/02_WIKI/review.md", "Review", false);
    private static readonly VaultEntry[] Entries = [new("project/01_RAW", "01_RAW", true),
        new("project/02_WIKI", "02_WIKI", true), new("project/03_VAULT", "03_VAULT", true), Raw, Wiki];

    [Fact]
    public void IntakeEvidenceCreatesEditableSourcedWikiDraft()
    {
        var plan = VaultLearningPlan.Prepare(Raw, "raw evidence", Entries);
        Assert.Equal("project/02_WIKI", plan.Destination);
        Assert.Equal([Raw.RelativePath], plan.Sources);
        Assert.Contains("../01_RAW/evidence%20one.md", plan.Body);
        var draft = new VaultEntry(plan.Destination + "/draft.md", "Draft", false);
        Assert.Equal(Raw.RelativePath, VaultGraph.ReferencesFrom(draft, plan.Body, Entries).Single().To);
    }

    [Fact]
    public void LearningRequiresResolvableRawEvidenceAndKeepsBothLinks()
    {
        Assert.Throws<IOException>(() => VaultLearningPlan.Prepare(Wiki, "unsourced", Entries));
        var plan = VaultLearningPlan.Prepare(Wiki, "[Raw](../01_RAW/evidence%20one.md)", Entries);
        Assert.Equal("project/03_VAULT", plan.Destination);
        Assert.Equal([Wiki.RelativePath, Raw.RelativePath], plan.Sources);
        var draft = new VaultEntry(plan.Destination + "/draft.md", "Draft", false);
        var links = VaultGraph.ReferencesFrom(draft, plan.Body, Entries).Select(edge => edge.To).ToHashSet();
        Assert.True(plan.Sources.All(links.Contains));
    }

    [Fact]
    public void MissingDestinationAndNonLocalSourcesAreRejected()
    {
        Assert.Throws<IOException>(() => VaultLearningPlan.Prepare(Raw, "text", [Raw]));
        Assert.Throws<IOException>(() => VaultLearningPlan.Prepare(new("elsewhere/note.md", "Note", false), "text", Entries));
    }
}
