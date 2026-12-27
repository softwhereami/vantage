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
    public async Task ImportedPatchKeepsDistinctVaultPathsBeyondTheDiffLimitAndUpgradesOlderRows()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = temp.CreateSubdirectory("Vault").FullName;
            var first = Path.Combine(root,"01_RAW","source.md");
            var second = Path.Combine(root,"02_WIKI","Finding A.md");
            var path = Path.Combine(temp.FullName,"rollout.jsonl");
            var database = Path.Combine(temp.FullName,"history.sqlite");
            var changes = new[] {
                new { path = Path.Combine(root+"-other","private.md"), diff = "\n\nupdate "+Path.Combine(root,"fake.md") + "\n"+new string('z',17000) },
                new { path = first, diff = "private contents" },
                new { path = first.ToUpperInvariant(), diff = "duplicate" },
                new { path = second, diff = "private diff" },
                new { path = second+"\n"+Path.Combine(root,"forged.md"), diff = "" }
            };
            var item = new { type = "fileChange", id = "patch", status = "completed", changes };
            var now = DateTimeOffset.UtcNow;
            var line = System.Text.Json.JsonSerializer.Serialize(new { timestamp=now, type="event_msg",
                payload=new { type="item_completed", turn_id="turn", item } });
            await File.WriteAllTextAsync(path,line+"\n");
            var session = new SessionInfo("fixture","Fixture",temp.FullName,path,"test",now,now,false);
            using (var store = new EventStore(database))
            {
                await store.InitializeAsync();
                Assert.Equal(1,await store.ImportAsync(session,new RolloutReader()));
            }
            // Recreate the previous index layout with the same log offset and event ID.
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source="+database))
            {
                await db.OpenAsync();
                using var command = db.CreateCommand();
                command.CommandText = "ALTER TABLE events DROP COLUMN changed_paths; UPDATE import_revisions SET revision=2";
                await command.ExecuteNonQueryAsync();
            }
            using var upgraded = new EventStore(database);
            await upgraded.InitializeAsync();
            Assert.Equal(1,await upgraded.ImportAsync(session,new RolloutReader()));
            Assert.Equal(0,await upgraded.ImportAsync(session,new RolloutReader()));
            var activity = Assert.Single(await upgraded.RecentAsync(session.Id));
            Assert.DoesNotContain("Finding A",activity.Detail);
            var entries = VaultLedgerEntry.Entries(activity,root).ToArray();
            Assert.Equal(["01_RAW/source.md","02_WIKI/Finding A.md"],entries.Select(x=>x.RelativePath));
            Assert.All(entries,e => {
                Assert.Equal(("fixture","turn","Write"),(e.Session,e.Turn,e.Operation));
                Assert.DoesNotContain("private",e.Evidence);
            });
            Assert.Empty(VaultLedgerEntry.Entries(activity with { Id = "patch:started" },root));
            var review = await upgraded.ReviewActivityAsync([session.Id],0);
            Assert.Equal(entries,VaultLedgerEntry.Entries(Assert.Single(review.Events),root).ToArray());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            temp.Delete(true);
        }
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
