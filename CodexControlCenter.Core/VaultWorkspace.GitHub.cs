using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed class VaultExportSnapshot : IDisposable
{
    public VaultEntry Entry { get; }
    public string SourcePath { get; }
    public int Skipped { get; }
    internal DirectoryInfo Stage { get; }
    internal IReadOnlyDictionary<string, VaultArchiveItem> Manifest { get; }

    internal VaultExportSnapshot(VaultEntry entry, string sourcePath, int skipped, DirectoryInfo stage,
        IReadOnlyDictionary<string, VaultArchiveItem> manifest)
        => (Entry, SourcePath, Skipped, Stage, Manifest) = (entry, sourcePath, skipped, stage, manifest);

    public void Dispose()
    {
        try { Stage.Delete(recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

public sealed partial class VaultWorkspace
{
    private const string PointerName = ".vault-link.json";
    private sealed record GitHubPointer(VaultGitHubLink Link, string Label);

    public VaultExportSnapshot PrepareLocalExport(string relativePath, CancellationToken cancellationToken = default)
    {
        var entry = Describe(relativePath);
        if (entry.GitHubLink is not null) throw new IOException("This item already points to GitHub.");
        var source = CheckedPath(relativePath);
        var stage = Directory.CreateTempSubdirectory("codex-vault-export-");
        string staged = Path.Combine(stage.FullName, entry.RelativePath.Length == 0 ? Root.Label : FileName(entry.RelativePath));
        try
        {
            Dictionary<string, VaultArchiveItem> manifest;
            int skipped;
            if (entry.IsFolder)
            {
                (manifest, skipped) = new VaultWorkspace(source).Snapshot(cancellationToken, hashFiles: true);
                Directory.CreateDirectory(staged);
                foreach (var item in manifest.Values.Where(item => !item.Protected).OrderBy(item => Depth(item.Path)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = Join(relativePath, item.Path);
                    var destination = Path.Combine(staged, item.Path.Replace('/', Path.DirectorySeparatorChar));
                    if (item.IsBranch) Directory.CreateDirectory(destination);
                    else StageFile(CheckedPath(relative), destination, item.Digest!);
                }
            }
            else
            {
                ValidateArchivePath(relativePath);
                manifest = new(ArchivePaths) { [""] = new("", false, DigestFile(source)) };
                skipped = 0;
                StageFile(source, staged, manifest[""].Digest!);
            }

            return new(entry, staged, skipped, stage, manifest);
        }
        catch
        {
            try { stage.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }

        void StageFile(string from, string to, string expected)
        {
            using (var input = File.OpenRead(from))
            using (var output = new FileStream(to, FileMode.CreateNew))
            {
                long total = 0;
                AddSize(input.Length, ref total);
                CopyBounded(input, output, input.Length, cancellationToken);
            }
            if (DigestFile(to) != expected)
                throw new IOException("A Vault file changed while the export was being prepared.");
        }
    }

    public VaultExportResult ExportSelectionArchive(string path, string relativePath, bool replaceExisting = false,
        CancellationToken cancellationToken = default)
    {
        if (relativePath.Length == 0) return ExportArchive(path, replaceExisting, cancellationToken);
        path = Path.GetFullPath(path);
        RejectArchiveDestinationInsideVault(path);
        using var snapshot = PrepareLocalExport(relativePath, cancellationToken);
        var result = new VaultWorkspace(snapshot.Stage.FullName).ExportArchive(path, replaceExisting, cancellationToken);
        return result with { Skipped = result.Skipped + snapshot.Skipped };
    }

    public void KeepGitHubLinkOnly(VaultExportSnapshot snapshot, VaultGitHubLink verifiedLink,
        CancellationToken cancellationToken = default)
    {
        if (snapshot.Skipped > 0)
            throw new IOException("Some items were excluded from the upload. The Vault contents were kept locally.");
        var entry = snapshot.Entry;
        if (entry.IsFolder != verifiedLink.IsFolder)
            throw new IOException("The verified upload does not match this Vault item.");
        var source = CheckedPath(entry.RelativePath);
        var marker = PointerPath(entry.RelativePath, entry.IsFolder);
        var current = Describe(entry.RelativePath);
        if (current.IsFolder != entry.IsFolder || current.GitHubLink is not null || File.Exists(marker))
            throw new IOException("This Vault item changed after upload. Local contents were kept.");
        if (entry.IsFolder)
        {
            var (actual, skipped) = new VaultWorkspace(source).Snapshot(cancellationToken, hashFiles: true);
            if (skipped != 0 || actual.Count != snapshot.Manifest.Count || actual.Any(pair =>
                !snapshot.Manifest.TryGetValue(pair.Key, out var original) || pair.Value.Path != original.Path ||
                pair.Value.IsBranch != original.IsBranch || pair.Value.Digest != original.Digest))
                throw new IOException("This Vault branch changed after upload. Local contents were kept.");
        }
        else GuardUndoFile(source, snapshot.Manifest[""].Digest!);

        var recovery = CreateRecoveryDirectory("github-link");
        var moved = new List<(string Relative, string Path, string Backup)>();
        var removedFolders = new List<string>();
        var markerWritten = false;
        var committed = false;
        var preserveRecovery = false;
        var markerStage = Path.Combine(Path.GetDirectoryName(marker)!, $".vault-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(markerStage, FileMode.CreateNew))
            {
                JsonSerializer.Serialize(output, new GitHubPointer(verifiedLink, entry.Label));
                output.Flush(flushToDisk: true);
            }
            File.Move(markerStage, marker);
            markerWritten = true;

            foreach (var item in snapshot.Manifest.Values.Where(item => !item.IsBranch))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = item.Path.Length == 0 ? entry.RelativePath : Join(entry.RelativePath, item.Path);
                var path = CheckedPath(relative);
                GuardUndoFile(path, item.Digest!);
                var backup = Path.Combine(recovery, moved.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                File.Move(path, backup);
                moved.Add((relative, path, backup));
                GuardUndoFile(backup, item.Digest!);
            }

            if (entry.IsFolder)
            {
                foreach (var item in snapshot.Manifest.Values.Where(item => item.IsBranch).OrderByDescending(item => Depth(item.Path)))
                {
                    var folder = CheckedPath(Join(entry.RelativePath, item.Path));
                    Directory.Delete(folder);
                    removedFolders.Add(folder);
                }
                if (Directory.EnumerateFileSystemEntries(source).Any(path => !ArchivePaths.Equals(path, marker)))
                    throw new IOException("New files appeared after upload. The Vault contents were kept locally.");
            }
            committed = true;
        }
        catch (Exception error)
        {
            try
            {
                foreach (var folder in removedFolders.AsEnumerable().Reverse())
                {
                    CheckExternalPath(folder);
                    Directory.CreateDirectory(folder);
                }
                foreach (var item in moved.AsEnumerable().Reverse())
                    File.Move(item.Backup, CheckedPath(item.Relative));
                if (markerWritten) File.Delete(PointerPath(entry.RelativePath, entry.IsFolder));
            }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException or ArgumentException)
            {
                preserveRecovery = true;
                throw new IOException($"Local cleanup stopped. Recover the affected files from {recovery}.",
                    new AggregateException(error, rollback));
            }
            throw;
        }
        finally
        {
            try { File.Delete(markerStage); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (!preserveRecovery)
            {
                try
                {
                    if (committed)
                        foreach (var item in moved) File.Delete(item.Backup);
                    Directory.Delete(recovery);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw new IOException($"The GitHub link was saved. Some local copies remain in {recovery}.", ex); }
            }
        }
    }

    public static string ReadGitHubPreview(string relativePath, byte[] bytes)
    {
        if (!IsInlineText(new(relativePath, relativePath, false)) || bytes.Length > InlineLimit)
            throw new IOException("This file cannot be previewed inline.");
        var encoding = EncodingsWithPreamble.FirstOrDefault(value => bytes.AsSpan().StartsWith(value.Preamble)) ?? Utf8;
        var text = encoding.GetString(bytes.AsSpan(encoding.Preamble.Length));
        if (text.Contains('\0')) throw new IOException("This file is not readable as text.");
        var id = Path.GetFileNameWithoutExtension(relativePath);
        if (!Guid.TryParseExact(id, "N", out _)) return text;
        int lineEnd = text.IndexOf('\n');
        if (lineEnd < 0) return text;
        try
        {
            if (VaultStore.ParseHeader(text[..lineEnd].TrimEnd('\r'), id) is { } note)
                return note.Title + "\n\n" + text[(lineEnd + 1)..];
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException) { }
        return text;
    }

    private string PointerPath(string relativePath, bool folder)
    {
        var target = CheckedPath(relativePath);
        var path = folder ? Path.Combine(target, PointerName) : target + PointerName;
        RejectReparsePoint(path);
        return path;
    }

    private GitHubPointer? ReadGitHubPointer(string relativePath, bool folder)
    {
        try
        {
            var file = new FileInfo(PointerPath(relativePath, folder));
            if (!file.Exists || file.Length > 8192) return null;
            using var stream = file.OpenRead();
            var pointer = JsonSerializer.Deserialize<GitHubPointer>(stream);
            return pointer is { Label.Length: > 0 and <= 255, Link.Repository.Length: > 0, Link.Commit.Length: > 0 }
                && pointer.Link.IsFolder == folder ? pointer : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    private static bool IsGitHubPointerName(string name) => name.EndsWith(PointerName, StringComparison.OrdinalIgnoreCase);

    private void RejectArchiveDestinationInsideVault(string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("Save the archive outside the Vault.");
    }
}
