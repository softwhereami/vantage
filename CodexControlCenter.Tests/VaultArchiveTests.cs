using System.IO.Compression;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class VaultArchiveTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("vault-archive-tests-");
    private string Local => Path.Combine(scratch.FullName, "Local");
    private string Incoming => Path.Combine(scratch.FullName, "Incoming");
    private string Archive => Path.Combine(scratch.FullName, "Vault.zip");

    [Fact]
    public void ExportStaysInTheVaultAndPreservesEmptyBranches()
    {
        WriteLocal("Design/readme.txt", "notes");
        WriteLocal("Design/.env.local", "secret");
        WriteLocal("settings.json", "private");
        File.WriteAllText(Path.Combine(scratch.FullName, "auth.json"), "outside");
        Directory.CreateDirectory(Path.Combine(Local, "Empty"));
        var vault = new VaultWorkspace(Local);
        var result = vault.ExportArchive(Archive);

        Assert.Equal(new VaultExportResult(1, 2, 2), result);
        using var zip = ZipFile.OpenRead(Archive);
        Assert.Equal(["Design/", "Design/readme.txt", "Empty/"], zip.Entries.Select(entry => entry.FullName));
        Assert.Throws<IOException>(() => vault.ExportArchive(Path.Combine(Local, "inside.zip")));
    }

    [Fact]
    public void ReviewShowsNewIdenticalAndConflictingFilesWithoutWritingToVault()
    {
        WriteLocal("Notes/a.txt", "local");
        WriteLocal("Notes/keep.txt", "keep");
        WriteLocal("Notes/shared.txt", "identical");
        MakeArchive(("Notes/a.txt", "incoming"), ("Notes/keep.txt", "different"), ("Notes/shared.txt", "identical"),
            ("Notes/new.txt", "new"), ("Empty/", null));
        var vault = new VaultWorkspace(Local);

        using var plan = vault.PlanArchiveMerge(Archive);
        Assert.Equal(1, plan.Identical);
        Assert.Equal(2, plan.Conflicts.Count);
        Assert.Equal(2, plan.Additions.Count);
        Assert.Equal("local", File.ReadAllText(Path.Combine(Local, "Notes", "a.txt")));
        Assert.False(File.Exists(Path.Combine(Local, "Notes", "new.txt")));
        Assert.Throws<ArgumentException>(() => vault.ApplyArchiveMerge(plan, new Dictionary<string, VaultMergeChoice>()));
        Assert.False(Directory.Exists(Path.Combine(Local, "Empty")));

        var choices = new Dictionary<string, VaultMergeChoice>
        {
            ["Notes/a.txt"] = VaultMergeChoice.UseImported, ["Notes/keep.txt"] = VaultMergeChoice.KeepLocal
        };
        var result = vault.ApplyArchiveMerge(plan, choices);
        Assert.Equal(new VaultMergeResult(1, 1, 1, 1, 1), result);
        Assert.Equal("incoming", File.ReadAllText(Path.Combine(Local, "Notes", "a.txt")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(Local, "Notes", "keep.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Local, "Notes", "new.txt")));
        Assert.True(Directory.Exists(Path.Combine(Local, "Empty")));
    }

    [Fact]
    public void ManagedNotesWithTheSameTopicKeepTheLocalUuidWhenUsingImported()
    {
        var local = new VaultWorkspace(Local);
        var targetBranch = local.CreateBranch("", "Research");
        var existing = local.SaveNote(targetBranch.RelativePath, null, "Build Notes", "reference", "# Local");
        var incoming = new VaultWorkspace(Incoming);
        var sourceBranch = incoming.CreateBranch("", "research");
        var other = incoming.SaveNote(sourceBranch.RelativePath, null, "build  notes", "reference", "# Imported");
        incoming.PromoteNote(other);
        incoming.ExportArchive(Archive);

        using var plan = local.PlanArchiveMerge(Archive);
        var conflict = Assert.Single(plan.Conflicts);
        Assert.True(conflict.SameTopic);
        Assert.Equal(existing.RelativePath, conflict.LocalPath);
        Assert.Equal(other.RelativePath, conflict.ImportedPath);
        Assert.Contains("# Imported", conflict.Question!.ImportedText);
        Assert.Empty(plan.Additions);
        local.ApplyArchiveMerge(plan, new Dictionary<string, VaultMergeChoice> { [conflict.Id] = VaultMergeChoice.UseImported });
        var note = local.Describe(existing.RelativePath, includeNoteBody: true).Note!;
        Assert.Equal(existing.Note!.Id, note.Id);
        Assert.Equal("# Imported", note.Body);
        Assert.False(note.Curated);
        Assert.Single(local.BrowseNotes());

        using var repeated = local.PlanArchiveMerge(Archive);
        Assert.Equal(1, repeated.Identical);
        Assert.Empty(repeated.Additions);
        Assert.Empty(repeated.Conflicts);
    }

    [Fact]
    public void FileBranchCollisionsPreserveBothSidesAndDoNotMultiplyOnRetry()
    {
        WriteLocal("Shape", "a local file");
        WriteLocal("Scenes/scene.obj/keep.txt", "a local branch");
        MakeArchive(("Shape/concept.md", "a new branch"), ("Scenes/scene.obj", "v 0 0 0"));
        var local = new VaultWorkspace(Local);
        using var plan = local.PlanArchiveMerge(Archive);
        Assert.Empty(plan.Conflicts);
        Assert.Contains(plan.Additions, file => file.DestinationPath == "Shape (imported)/concept.md");
        Assert.Contains(plan.Additions, file => file.DestinationPath == "Scenes/scene (imported).obj");
        local.ApplyArchiveMerge(plan, new Dictionary<string, VaultMergeChoice>());
        Assert.Equal("a local file", File.ReadAllText(Path.Combine(Local, "Shape")));
        Assert.True(File.Exists(Path.Combine(Local, "Scenes", "scene.obj", "keep.txt")));

        using var repeated = local.PlanArchiveMerge(Archive);
        Assert.Equal(2, repeated.Identical);
        Assert.Empty(repeated.Additions);
        Assert.Empty(repeated.Conflicts);
    }

    [Fact]
    public void ReviewRejectsAnInterveningVaultChange()
    {
        WriteLocal("same.md", "was local");
        MakeArchive(("same.md", "incoming"), ("new.md", "new"));
        var vault = new VaultWorkspace(Local);
        using var plan = vault.PlanArchiveMerge(Archive);
        WriteLocal("same.md", "new local edits");
        var choices = new Dictionary<string, VaultMergeChoice> { ["same.md"] = VaultMergeChoice.UseImported };
        Assert.Throws<IOException>(() => vault.ApplyArchiveMerge(plan, choices));
        Assert.Equal("new local edits", File.ReadAllText(Path.Combine(Local, "same.md")));
        Assert.False(File.Exists(Path.Combine(Local, "new.md")));
    }

    [Fact]
    public void RollbackRestoresEarlierAdditionsIfAReplacementCannotBeApplied()
    {
        if (!OperatingSystem.IsWindows()) return;
        WriteLocal("same.md", "local");
        MakeArchive(("same.md", "imported"), ("new/note.md", "new"));
        var vault = new VaultWorkspace(Local);
        using var plan = vault.PlanArchiveMerge(Archive);
        using var locked = new FileStream(Path.Combine(Local, "same.md"), FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.ThrowsAny<IOException>(() => vault.ApplyArchiveMerge(plan,
            new Dictionary<string, VaultMergeChoice> { ["same.md"] = VaultMergeChoice.UseImported }));
        Assert.Equal("local", File.ReadAllText(Path.Combine(Local, "same.md")));
        Assert.False(Directory.Exists(Path.Combine(Local, "new")));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("C:/outside.txt")]
    [InlineData("branch\\escape.txt")]
    [InlineData("branch/COM1.txt")]
    [InlineData("branch/extra.txt:stream")]
    [InlineData("branch./extra.txt")]
    [InlineData("branch/settings.json")]
    public void UnsafeArchivePathsAreRejectedBeforeAnyVaultWrites(string path)
    {
        MakeArchive((path, "archive data"));
        var vault = new VaultWorkspace(Local);
        Assert.Throws<InvalidDataException>(() => vault.PlanArchiveMerge(Archive));
        Assert.False(Directory.Exists(Local));
    }

    [Fact]
    public void ZipLinksAndAmbiguousCaseAreRejected()
    {
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Create))
        {
            var link = zip.CreateEntry("link");
            link.ExternalAttributes = unchecked((int)0xA1FF0000);
            using var data = new StreamWriter(link.Open());
            data.Write("../outside");
        }
        var vault = new VaultWorkspace(Local);
        Assert.Throws<InvalidDataException>(() => vault.PlanArchiveMerge(Archive));
        File.Delete(Archive);
        MakeArchive(("Folder/a.txt", "a"), ("folder/B.txt", "b"));
        Assert.Throws<InvalidDataException>(() => vault.PlanArchiveMerge(Archive));
        Assert.False(Directory.Exists(Local));
    }

    [Fact]
    public void HighlyCompressedPayloadIsRejectedBeforeExtraction()
    {
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Create))
        using (var data = zip.CreateEntry("large.txt").Open())
        {
            var zeros = new byte[64 * 1024];
            for (int index = 0; index < 256; index++) data.Write(zeros);
        }
        var vault = new VaultWorkspace(Local);
        Assert.Throws<InvalidDataException>(() => vault.PlanArchiveMerge(Archive));
        Assert.False(Directory.Exists(Local));
    }

    [Fact]
    public void DamagedZipPayloadFailsIntegrityCheck()
    {
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Create))
        using (var data = zip.CreateEntry("article.txt", CompressionLevel.NoCompression).Open())
            data.Write("archive-test-payload"u8);
        var tampered = File.ReadAllBytes(Archive);
        var position = tampered.AsSpan().IndexOf("archive-test-payload"u8);
        Assert.True(position >= 0);
        tampered[position] = (byte)'X';
        File.WriteAllBytes(Archive, tampered);
        Assert.Throws<InvalidDataException>(() => new VaultWorkspace(Local).PlanArchiveMerge(Archive));
    }

    private void WriteLocal(string path, string content)
    {
        var local = Path.Combine(Local, path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllText(local, content);
    }

    private void MakeArchive(params (string Path, string? Contents)[] entries)
    {
        using var zip = ZipFile.Open(Archive, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            var item = zip.CreateEntry(entry.Path);
            if (entry.Contents is null) continue;
            using var data = new StreamWriter(item.Open());
            data.Write(entry.Contents);
        }
    }

    public void Dispose() => scratch.Delete(recursive: true);
}
