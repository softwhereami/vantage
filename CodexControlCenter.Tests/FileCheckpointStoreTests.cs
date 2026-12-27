using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class FileCheckpointStoreTests
{
    [Fact]
    public void ComparingTwoSavedRevisionsDoesNotChangeWorkingCopyOrUnrelatedEdits()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = temp.CreateSubdirectory("repo").FullName;
            var file = Path.Combine(root,"main.txt");
            var adjacent = Path.Combine(root,"other.txt");
            var store = new FileCheckpointStore(Path.Combine(temp.FullName,"snapshots"));
            File.WriteAllText(file,"one");
            File.WriteAllText(adjacent,"unchanged");
            var a = store.Create(root,"first",["main.txt","other.txt"]);
            File.WriteAllText(file,"two");
            var b = store.Create(root,"second",["main.txt"]);
            File.WriteAllText(file,"uncommitted work");
            File.WriteAllText(adjacent,"unrelated edits");
            Assert.Equal("one",store.ReadComparison(root,a.Id,"main.txt").SavedText);
            Assert.Equal("two",store.ReadComparison(root,b.Id,"main.txt").SavedText);
            Assert.Equal("uncommitted work",File.ReadAllText(file));
            var before = store.Preview(root,a.Id).Single(x => x.Path == "main.txt");
            File.WriteAllText(file,"new edit after preview");
            Assert.Equal(CheckpointRestore.Conflict,store.Restore(root,a.Id,"main.txt",before.CurrentHash!));
            Assert.Equal("new edit after preview",File.ReadAllText(file));
            Assert.Equal("unrelated edits",File.ReadAllText(adjacent));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void ApprovedRestoreKeepsRecoveryAndRejectsAChangedSnapshotOrWriter()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = temp.CreateSubdirectory("project").FullName;
            var file = Path.Combine(root,"work.txt");
            File.WriteAllText(file,"original");
            var store = new FileCheckpointStore(Path.Combine(temp.FullName,"snapshots"));
            var checkpoint = store.Create(root,"first",["work.txt"]);
            File.WriteAllText(file,"dirty");
            var preview = Assert.Single(store.Preview(root,checkpoint.Id));
            var recovery = store.SaveBeforeRestore(root,checkpoint.Id,preview);
            Assert.Equal("dirty",store.ReadComparison(root,recovery.Id,"work.txt").SavedText);
            Assert.Equal(CheckpointRestore.Conflict,store.Restore(root,checkpoint.Id,"work.txt",preview.CurrentHash!,"changed"));
            using (var editor = new FileStream(file,FileMode.Open,FileAccess.Write,FileShare.None))
                Assert.Throws<IOException>(() => store.Restore(root,checkpoint.Id,"work.txt",preview.CurrentHash!,preview.SavedHash));
            Assert.Equal("dirty",File.ReadAllText(file));
            Assert.Equal(CheckpointRestore.Restored,store.Restore(root,checkpoint.Id,"work.txt",preview.CurrentHash!,preview.SavedHash));
            Assert.Equal("original",File.ReadAllText(file));
            Assert.Equal("dirty",store.ReadComparison(root,recovery.Id,"work.txt").SavedText);
            Assert.Throws<IOException>(() => store.ReviewRestore(root,checkpoint.Id,preview));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void ReplacementPreservesAnUnreviewedVersionThatArrivedAfterTheFinalCheck()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(temp.FullName,"work.txt");
            File.WriteAllText(file,"reviewed");
            var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            var staged = file + ".tmp";
            File.WriteAllText(staged,"restore");
            File.WriteAllText(file+".other","new edit");
            File.Replace(file+".other",file,null);
            var conflict = Assert.Throws<CheckpointRecoveryException>(() =>
                FileCheckpointStore.ReplaceReviewedFile(staged,file,expected));
            Assert.Equal("new edit",File.ReadAllText(conflict.RecoveryPath));
            Assert.Equal("restore",File.ReadAllText(file));

            File.WriteAllText(staged,"restore");
            File.WriteAllText(file,"reviewed");
            Assert.Equal(CheckpointRestore.Restored,FileCheckpointStore.ReplaceReviewedFile(staged,file,expected));
            Assert.Equal(conflict.RecoveryPath,Assert.Single(Directory.GetFiles(temp.FullName,"*.recovery")));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void RestoreRequiresPreviewHashAndRejectsOutsidePaths()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(temp.FullName, "project")).FullName;
            var file = Path.Combine(root, "a.txt");
            File.WriteAllText(file, "original");
            var store = new FileCheckpointStore(Path.Combine(temp.FullName, "store"));
            var checkpoint = store.Create(root, "manual", ["a.txt"]);
            Assert.Equal(checkpoint.Id, Assert.Single(store.List(root)).Id);
            File.WriteAllText(file, "changed");
            var preview = Assert.Single(store.Preview(root, checkpoint.Id));
            Assert.Equal("Changed", preview.State);
            Assert.Equal(new CheckpointComparison("original", "changed"), store.ReadComparison(root, checkpoint.Id, "a.txt"));
            Assert.Equal("changed", File.ReadAllText(file));
            Assert.Throws<InvalidDataException>(() => store.ReadComparison(root, checkpoint.Id, "../outside.txt"));
            File.WriteAllText(file, "changed again");
            Assert.Equal(CheckpointRestore.Conflict, store.Restore(root, checkpoint.Id, "a.txt", preview.CurrentHash!));
            var latest = Assert.Single(store.Preview(root, checkpoint.Id));
            Assert.Equal(CheckpointRestore.Restored, store.Restore(root, checkpoint.Id, "a.txt", latest.CurrentHash!));
            Assert.Equal("original", File.ReadAllText(file));
            Assert.Throws<InvalidDataException>(() => store.Create(root, "escape", ["../outside.txt"]));
            File.Delete(file);
            Assert.Equal(new CheckpointComparison("original", null), store.ReadComparison(root, checkpoint.Id, "a.txt"));
            Assert.Equal(CheckpointRestore.Missing, store.Restore(root, checkpoint.Id, "a.txt", latest.CurrentHash!));
            Assert.False(File.Exists(file));
        }
        finally { temp.Delete(true); }
    }
}
