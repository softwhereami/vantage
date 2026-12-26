using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class VaultUndoTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("vault-undo-tests-");
    private string Root => Path.Combine(scratch.FullName, "Vault");
    private string Archive => Path.Combine(scratch.FullName, "source.zip");

    [Fact]
    public void DeletedNestedBranchCanBeRestoredWithoutReplacingANewFolder()
    {
        var workspace = new VaultWorkspace(Root);
        var parent = workspace.CreateBranch("", "Projects");
        var branch = workspace.CreateBranch(parent.RelativePath, "Ideas");
        var note = workspace.SaveNote(branch.RelativePath, null, "Research", "", "keep this body");

        using var undo = workspace.DeleteBranch(branch.RelativePath);
        Assert.False(Directory.Exists(Path.Combine(Root, "Projects", "Ideas")));
        Assert.Single(Directory.EnumerateDirectories(Root + " Recovery"));
        Assert.Empty(workspace.BrowseNotes());

        workspace.CreateBranch(parent.RelativePath, "Ideas");
        Assert.Throws<IOException>(undo.Undo);
        Assert.Empty(workspace.ReadChildren(branch.RelativePath).Entries);
        Directory.Delete(Path.Combine(Root, "Projects", "Ideas"));

        undo.Undo();
        Assert.Equal("keep this body", workspace.Describe(note.RelativePath, true).Note?.Body);
        Assert.Empty(Directory.EnumerateDirectories(Root + " Recovery"));
    }

    [Fact]
    public void RecentNoteEditsAndCreationUndoInOrder()
    {
        var workspace = new VaultWorkspace(Root);
        var created = workspace.SaveNoteWithUndo("", null, "Before", "", "first body");
        var edited = workspace.SaveNoteWithUndo("", created.Entry.Note, "After", "workflow", "edited body");
        var promoted = workspace.PromoteNoteWithUndo(edited.Entry);
        Assert.True(workspace.Describe(created.Entry.RelativePath, true).Note?.Curated);

        promoted.Undo!.Undo();
        Assert.False(workspace.Describe(created.Entry.RelativePath, true).Note?.Curated);
        edited.Undo!.Undo();
        var restored = workspace.Describe(created.Entry.RelativePath, true).Note!;
        Assert.Equal("Before", restored.Title);
        Assert.Equal("first body", restored.Body);
        created.Undo!.Undo();
        Assert.Empty(workspace.BrowseNotes());
    }

    [Fact]
    public void UndoProtectsFilesEditedOutsideTheVault()
    {
        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, "draft.txt");
        File.WriteAllText(path, "initial");
        var workspace = new VaultWorkspace(Root);
        var entry = workspace.Describe("draft.txt");
        using var edit = workspace.SaveTextWithUndo(workspace.ReadTextDocument(entry), "through Vault").Undo!;
        File.WriteAllText(path, "new outside version");
        Assert.Throws<IOException>(edit.Undo);
        Assert.Equal("new outside version", File.ReadAllText(path));
    }

    [Fact]
    public void MergeUndoRestoresReplacementsAndRemovesOnlyItsOwnAdditions()
    {
        var workspace = new VaultWorkspace(Root);
        workspace.CreateBranch("", "Local");
        var local = Path.Combine(Root, "Local", "notes.txt");
        File.WriteAllText(local, "before");

        var sourceRoot = Path.Combine(scratch.FullName, "Source");
        var source = new VaultWorkspace(sourceRoot);
        source.CreateBranch("", "Local");
        File.WriteAllText(Path.Combine(sourceRoot, "Local", "notes.txt"), "imported");
        source.CreateBranch("", "Added");
        File.WriteAllText(Path.Combine(sourceRoot, "Added", "file.txt"), "new file");
        source.ExportArchive(Archive);
        var choice = new Dictionary<string, VaultMergeChoice> { ["Local/notes.txt"] = VaultMergeChoice.UseImported };
        VaultRecordedMerge merged;
        using (var plan = workspace.PlanArchiveMerge(Archive))
            merged = workspace.ApplyArchiveMergeWithUndo(plan, choice);

        using var undo = merged.Undo!;
        Assert.Equal("imported", File.ReadAllText(local));
        var added = Path.Combine(Root, "Added");
        var unexpected = Path.Combine(added, "external.txt");
        File.WriteAllText(unexpected, "external");
        Assert.Throws<IOException>(undo.Undo);
        Assert.Equal("imported", File.ReadAllText(local));
        Assert.True(File.Exists(Path.Combine(added, "file.txt")));
        Assert.Equal("external", File.ReadAllText(unexpected));

        File.Delete(unexpected);
        undo.Undo();
        Assert.Equal("before", File.ReadAllText(local));
        Assert.False(Directory.Exists(added));
        Assert.Single(Directory.EnumerateFileSystemEntries(Path.Combine(Root, "Local")));
    }

    [Fact]
    public void ConflictFreeArchiveCanApplyDirectlyAndUndoReturnsToEmpty()
    {
        var sourceRoot = Path.Combine(scratch.FullName, "Another");
        var source = new VaultWorkspace(sourceRoot);
        var branch = source.CreateBranch("", "Samples");
        source.SaveNote(branch.RelativePath, null, "Example", "", "example");
        source.ExportArchive(Archive);
        var destination = new VaultWorkspace(Root);
        using var plan = destination.PlanArchiveMerge(Archive);
        Assert.Empty(plan.Conflicts);

        var result = destination.ApplyArchiveMergeWithUndo(plan, new Dictionary<string, VaultMergeChoice>());
        Assert.Single(destination.BrowseNotes());
        result.Undo!.Undo();
        Assert.False(Directory.Exists(Root));
    }

    public void Dispose() => scratch.Delete(recursive: true);
}
