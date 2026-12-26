using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public class VaultLedgerTests
{
    [Fact]
    public void LedgerRequiresInRootPathsAndDoesNotIncludeReadBodiesOrDiffs()
    {
        var root = Path.Combine(Path.GetTempPath(),"vantage-ledger");
        var file = Path.Combine(root,"01_RAW","note.md");
        var item = new ActivityEvent("read","owner","FileRead","Read",file+"\nLine 1\nprivate output",DateTimeOffset.UtcNow,"turn");
        var read = VaultLedgerEntry.From(item,root)!;
        Assert.Equal("01_RAW/note.md",read.Detail);
        Assert.Equal("Read",read.Operation);
        Assert.Equal("RAW",read.Layer);
        Assert.DoesNotContain("private output",read.Evidence);
        var write = item with { Kind="FileChange", Detail="update "+file+"\n@@ -1 +1 @@\n-private diff" };
        Assert.Equal("Write",VaultLedgerEntry.From(write,root)!.Operation);
        Assert.DoesNotContain("private diff",VaultLedgerEntry.From(write,root)!.Evidence);
        Assert.Null(VaultLedgerEntry.From(write with { Id="patch:started" },root));
        Assert.Null(VaultLedgerEntry.From(item with { Detail=root+"-other/note.md" },root));
        Assert.Null(VaultLedgerEntry.From(item with { Detail="note.md" },root));
        Assert.Null(VaultLedgerEntry.From(item with { Detail=Path.Combine(root,"..","outside.md") },root));
        Assert.Null(VaultLedgerEntry.From(item with { Kind="AgentMessage" },root));
    }

    [Fact]
    public void ASelectionIsNotALearningOperation()
    {
        var selected = new ActivityEvent("item","owner","Vault","Vault item selected","03_VAULT/a.md",DateTimeOffset.Now,null,"Vantage");
        Assert.Equal("Select",VaultLedgerEntry.From(selected,"unused")!.Operation);
        Assert.Equal("Learn",VaultLedgerEntry.From(selected with {Title="Vault lesson saved"},"unused")!.Operation);
        Assert.Null(VaultLedgerEntry.From(selected with {Source="Codex session record"},"unused"));
    }
}
