using System.Text;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class VaultWorkspaceTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "codex-vault-tests-" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(scratch, "Vault");

    [Fact]
    public void RootIsAvailableBeforeTheFirstFileAndNestedNotesAreGloballyDiscoverable()
    {
        var workspace = new VaultWorkspace(Root);
        Assert.Equal("Vault", VaultWorkspace.Root.Label);
        Assert.Empty(workspace.ReadChildren("").Entries);

        var legacyStore = new VaultStore(Root);
        var legacy = legacyStore.Save("Original", "reference", "old content", scratch);
        legacyStore.Promote(legacy.Id);
        var folder = workspace.CreateBranch("", "Research");
        var branch = workspace.CreateBranch(folder.RelativePath, "Models");
        var note = workspace.SaveNote(branch.RelativePath, null, "Design notes", "workflow", "# Model details");

        Assert.Equal("Research/Models", branch.RelativePath);
        Assert.Equal(folder.RelativePath, branch.ParentPath);
        Assert.Equal(branch.RelativePath, note.ParentPath);
        Assert.Equal("# Model details", workspace.Describe(note.RelativePath, includeNoteBody: true).Note?.Body);
        Assert.True(workspace.Describe(legacy.Id + ".md").Note?.Curated == true);
        Assert.Equal(scratch, workspace.Describe(legacy.Id + ".md").Note?.Project);
        Assert.Contains(workspace.BrowseNotes(), entry => entry.Id == note.RelativePath && entry.Title == note.Label);
        Assert.Contains(workspace.BrowseNotes(), entry => entry.Id == legacy.Id + ".md" && entry.Title == legacy.Title);

        var saved = workspace.SaveNote(branch.RelativePath, note.Note, "Design notes", "workflow", "revised");
        Assert.Equal("revised", workspace.Describe(saved.RelativePath, includeNoteBody: true).Note?.Body);
        Assert.Throws<IOException>(() => workspace.SaveNote(branch.RelativePath, note.Note, "Design notes", "", "stale edit"));
        Assert.Equal("old content", legacyStore.ReadNote(legacy.Id).Body);
    }

    [Fact]
    public void ImportStoresAnIndependentCopyAndOnlyAllowsAssociatedAppForSelectedFormats()
    {
        var workspace = new VaultWorkspace(Root);
        Directory.CreateDirectory(scratch);
        var text = Path.Combine(scratch, "Readme.md");
        File.WriteAllText(text, "# Imported");
        var script = Path.Combine(scratch, "payload.ps1");
        File.WriteAllText(script, "# a script");
        var model = Path.Combine(scratch, "mesh.obj");
        File.WriteAllText(model, "v 0 0 0");

        var textEntry = workspace.Import("", text);
        File.WriteAllText(text, "# Changed");
        Assert.Equal("# Imported", workspace.ReadText(textEntry));
        Assert.Throws<IOException>(() => workspace.Import("", text));
        Assert.Contains(workspace.BrowseNotes(), entry => entry.Id == textEntry.RelativePath);

        var scriptEntry = workspace.Import("", script);
        Assert.False(VaultWorkspace.HasAssociatedApp(scriptEntry));
        Assert.Throws<IOException>(() => workspace.PathForAssociatedApp(scriptEntry));
        var modelEntry = workspace.Import("", model);
        Assert.Equal(Path.Combine(Root, "mesh.obj"), workspace.PathForAssociatedApp(modelEntry));
        Assert.Throws<ArgumentException>(() => workspace.Describe("../mesh.obj"));
        Assert.Throws<ArgumentException>(() => workspace.Describe("mesh.obj:stream"));
        Assert.Throws<ArgumentException>(() => workspace.CreateBranch("", "CON.txt"));
    }

    [Fact]
    public void MarkdownLinksPreviewOnlySupportedFilesWithinTheVault()
    {
        var branch = Directory.CreateDirectory(Path.Combine(Root, "Notes")).FullName;
        File.WriteAllText(Path.Combine(branch, "Readme.markdown"), "# Preview");
        File.WriteAllText(Path.Combine(Root, "cover.PNG"), "");
        File.WriteAllText(Path.Combine(branch, "walkthrough.mp4"), "");
        File.WriteAllText(Path.Combine(branch, "script.ps1"), "");
        File.WriteAllText(Path.Combine(scratch, "outside.png"), "");
        var vault = new VaultWorkspace(Root);
        var markdown = vault.Describe("Notes/Readme.markdown");

        Assert.True(VaultWorkspace.IsMarkdown(markdown));
        var image = vault.ResolveMarkdownFile(markdown, "../cover.PNG");
        Assert.True(VaultWorkspace.IsImage(image));
        Assert.Equal(Path.Combine(Root, "cover.PNG"), vault.PathForMedia(image));
        var video = vault.ResolveMarkdownFile(markdown, "walkthrough.mp4");
        Assert.True(VaultWorkspace.IsVideo(video));
        Assert.Equal(Path.Combine(branch, "walkthrough.mp4"), vault.PathForMedia(video));
        Assert.Throws<IOException>(() => vault.ResolveMarkdownFile(markdown, "../../outside.png"));
        Assert.Throws<IOException>(() => vault.ResolveMarkdownFile(markdown, "https://example.invalid/cover.png"));
        Assert.Throws<IOException>(() => vault.ResolveMarkdownFile(markdown, "script.ps1"));
    }

    [Fact]
    public void ExplorerPagesAFlatBranchWithoutMissingEntries()
    {
        Directory.CreateDirectory(Root);
        for (int index = 0; index < 140; index++) File.WriteAllText(Path.Combine(Root, $"{index}.txt"), "");
        var workspace = new VaultWorkspace(Root);
        var first = workspace.ReadChildren("");
        var next = Assert.IsType<int>(first.NextOffset);
        Assert.InRange(first.Entries.Count, 1, 139);
        var last = workspace.ReadChildren("", next);
        Assert.Null(last.NextOffset);
        Assert.Equal(140, first.Entries.Concat(last.Entries).Select(entry => entry.RelativePath).Distinct().Count());
    }

    [Fact]
    public void LinkedDirectoriesAreNeverEnumeratedOrResolved()
    {
        Directory.CreateDirectory(Root);
        var outside = Directory.CreateDirectory(Path.Combine(scratch, "Outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "asset.png"), "");
        var linked = Path.Combine(Root, "Linked");
        try { Directory.CreateSymbolicLink(linked, outside); }
        catch (UnauthorizedAccessException) { return; }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            using var command = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "/c", "mklink", "/J", linked, outside }
            });
            command!.WaitForExit();
            Assert.Equal(0, command.ExitCode);
        }

        try
        {
            var workspace = new VaultWorkspace(Root);
            Assert.Empty(workspace.ReadChildren("").Entries);
            Assert.Throws<IOException>(() => workspace.Describe("Linked/asset.png"));
        }
        finally { Directory.Delete(linked); }
    }

    [Fact]
    public void PlainTextEditsKeepItsEncodingAndRejectStaleDrafts()
    {
        Directory.CreateDirectory(Root);
        var file = Path.Combine(Root, "manual.md");
        File.WriteAllText(file, "# Original\n", Encoding.Unicode);
        var workspace = new VaultWorkspace(Root);
        var entry = workspace.Describe("manual.md");
        var original = workspace.ReadTextDocument(entry);
        Assert.Equal("# Original\n", original.Text);

        workspace.SaveText(original, "# Edited\n");
        Assert.Equal("# Edited\n", File.ReadAllText(file, Encoding.Unicode));
        Assert.True(File.ReadAllBytes(file).AsSpan().StartsWith(Encoding.Unicode.Preamble));
        Assert.Throws<IOException>(() => workspace.SaveText(original, "# Stale"));
        Assert.Equal("# Edited\n", workspace.ReadText(entry));
        Assert.Single(Directory.GetFiles(Root));
    }

    [Fact]
    public void ManagedNotesKeepTheirPathWhenRetitledAndBranchRenamesMoveTheirContents()
    {
        var workspace = new VaultWorkspace(Root);
        var folder = workspace.CreateBranch("", "Drafts");
        var entry = workspace.SaveNote(folder.RelativePath, null, "Before", "work", "# Content");
        var changed = workspace.SaveNote(folder.RelativePath, entry.Note, "After", "work", "# Content");
        Assert.Equal(entry.RelativePath, changed.RelativePath);
        Assert.Throws<IOException>(() => workspace.Rename(changed, "DifferentFile"));
        var branch = workspace.Rename(folder, "Archive");
        Assert.Equal("Archive", branch.RelativePath);
        Assert.False(Directory.Exists(Path.Combine(Root, "Drafts")));
        Assert.Contains(workspace.BrowseNotes(), note => note.Title == "After" && note.Id.StartsWith("Archive/"));
    }

    [Fact]
    public void RenameKeepsTheExtensionAndRejectsCollisionsAndEscapes()
    {
        Directory.CreateDirectory(Root);
        var existing = Path.Combine(Root, "existing.txt");
        File.WriteAllText(existing, "keep");
        File.WriteAllText(Path.Combine(Root, "draft.txt"), "draft");
        var workspace = new VaultWorkspace(Root);
        var entry = workspace.Describe("draft.txt");

        Assert.Throws<IOException>(() => workspace.Rename(entry, "existing"));
        Assert.Throws<ArgumentException>(() => workspace.Rename(entry, "../other"));
        Assert.Throws<ArgumentException>(() => workspace.Rename(entry, "payload:stream"));
        var renamed = workspace.Rename(entry, "draft.exe");
        Assert.Equal("draft.exe.txt", renamed.RelativePath);
        Assert.False(VaultWorkspace.HasAssociatedApp(renamed));
        Assert.Equal("draft", workspace.ReadText(renamed));
        Assert.Equal("keep", File.ReadAllText(existing));
    }

    public void Dispose()
    {
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }
}
