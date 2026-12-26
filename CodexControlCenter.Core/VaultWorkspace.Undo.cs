namespace CodexControlCenter.Core;

public sealed class VaultUndoReceipt : IDisposable
{
    private readonly Action undo;
    private readonly Action? discard;
    private bool closed;

    public string Description { get; }
    public string? SelectionPath { get; }

    internal VaultUndoReceipt(string description, string? selectionPath, Action undo, Action? discard = null)
        => (Description, SelectionPath, this.undo, this.discard) = (description, selectionPath, undo, discard);

    public void Undo()
    {
        if (closed) throw new InvalidOperationException("This Vault change is no longer available to undo.");
        undo();
        closed = true;
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        discard?.Invoke();
    }
}

public sealed record VaultRecordedChange(VaultEntry Entry, VaultUndoReceipt? Undo);
public sealed record VaultRecordedMerge(VaultMergeResult Result, VaultUndoReceipt? Undo);

public sealed partial class VaultWorkspace
{
    public VaultRecordedChange CreateBranchWithUndo(string parent, string name)
    {
        var entry = CreateBranch(parent, name);
        return new(entry, new("Create branch", parent, () =>
        {
            var path = CheckedPath(entry.RelativePath);
            if (!Directory.Exists(path) || Directory.EnumerateFileSystemEntries(path).Any())
                throw new IOException("The new branch changed. It cannot be undone while it contains files.");
            Directory.Delete(path);
        }));
    }

    public VaultRecordedChange SaveNoteWithUndo(string parent, VaultNote? original, string title, string tags, string body)
    {
        if (original is null) return RecordNewFile(SaveNote(parent, null, title, tags, body), "Create note");
        var relative = Join(parent, original.Id + ".md");
        return RecordFileEdit(relative, () => SaveNote(parent, original, title, tags, body), "Edit note");
    }

    public VaultRecordedChange SaveTextWithUndo(VaultTextDocument original, string text) =>
        RecordFileEdit(original.Path, () => SaveText(original, text), "Edit text");

    public VaultRecordedChange PromoteNoteWithUndo(VaultEntry entry) =>
        RecordFileEdit(entry.RelativePath, () => PromoteNote(entry), "Promote note");

    public VaultRecordedChange ImportWithUndo(string parent, string source) =>
        RecordNewFile(Import(parent, source), "Import file");

    public VaultRecordedChange RenameWithUndo(VaultEntry original, string name)
    {
        var renamed = Rename(original, name);
        var previous = original.RelativePath;
        if (renamed.RelativePath == previous) return new(renamed, null);
        var digest = renamed.IsFolder ? null : DigestFile(CheckedPath(renamed.RelativePath));
        return new(renamed, new(original.IsFolder ? "Rename branch" : "Rename file", previous, () =>
        {
            if (digest is not null) GuardUndoFile(CheckedPath(renamed.RelativePath), digest);
            var oldName = original.IsFolder ? FileName(previous) : FileName(previous)[..^Path.GetExtension(previous).Length];
            Rename(renamed, oldName);
        }));
    }

    public VaultUndoReceipt DeleteBranch(string relative)
    {
        if (relative.Length == 0) throw new ArgumentException("The Vault root cannot be deleted.");
        var source = CheckedPath(relative);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException("This Vault branch is unavailable.");
        var recovery = CreateRecoveryDirectory("branch");
        var backup = Path.Combine(recovery, relative.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            Directory.Move(source, backup);
        }
        catch
        {
            RemoveEmptyRecoveryParents(Path.GetDirectoryName(backup)!, recovery);
            throw;
        }
        return new("Delete branch", relative, () =>
        {
            var target = CheckedPath(relative);
            CheckExternalPath(backup);
            if (File.Exists(target) || Directory.Exists(target))
                throw new IOException("That branch name is in use. The deleted branch is still in Vault Recovery.");
            Directory.Move(backup, target);
            RemoveEmptyRecoveryParents(Path.GetDirectoryName(backup)!, recovery);
        });
    }

    private string CreateRecoveryDirectory(string label)
    {
        var baseDirectory = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + " Recovery";
        CheckExternalPath(baseDirectory);
        var directory = Path.Combine(baseDirectory, $"{label}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void RemoveEmptyRecoveryParents(string path, string recovery)
    {
        while (ArchivePaths.Equals(path, recovery) || path.StartsWith(recovery + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Directory.Delete(path);
                path = Path.GetDirectoryName(path)!;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        }
    }

    private VaultRecordedChange RecordNewFile(VaultEntry entry, string action)
    {
        var digest = DigestFile(CheckedPath(entry.RelativePath));
        return new(entry, new(action, entry.ParentPath, () =>
        {
            var target = CheckedPath(entry.RelativePath);
            GuardUndoFile(target, digest);
            File.Delete(target);
        }));
    }

    private VaultRecordedChange RecordFileEdit(string relative, Func<VaultEntry> save, string action)
    {
        var target = CheckedPath(relative);
        var before = ReadInlineBytes(target);
        var entry = save();
        var after = ReadInlineBytes(target);
        if (before.AsSpan().SequenceEqual(after)) return new(entry, null);
        return new(entry, new(action, relative, () =>
        {
            var path = CheckedPath(relative);
            var staging = Path.Combine(Path.GetDirectoryName(path)!, $".vault-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(staging, before);
                if (!ReadInlineBytes(path).AsSpan().SequenceEqual(after))
                    throw new IOException("This file changed after the Vault action. Undo left it intact.");
                File.Replace(staging, CheckedPath(relative), null);
            }
            finally { File.Delete(staging); }
        }));
    }

    private VaultUndoReceipt RecordMergeUndo(IReadOnlyList<string> created,
        IReadOnlyList<(string Relative, string? Backup, string Digest, string? OriginalDigest)> files) =>
        new("Merge ZIP", null, () => UndoMerge(created, files), () =>
        {
            foreach (var file in files)
            {
                if (file.Backup is not { } backup) continue;
                try
                {
                    CheckExternalPath(backup);
                    if (File.Exists(backup) && DigestFile(backup) == file.OriginalDigest) File.Delete(backup);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
        });

    private void UndoMerge(IReadOnlyList<string> created,
        IReadOnlyList<(string Relative, string? Backup, string Digest, string? OriginalDigest)> files)
    {
        var affected = files.Select(file => CheckedPath(file.Relative)).Concat(created).ToHashSet(ArchivePaths);
        foreach (var file in files)
        {
            GuardUndoFile(CheckedPath(file.Relative), file.Digest);
            if (file.Backup is { } backup)
            {
                CheckExternalPath(backup);
                GuardUndoFile(backup, file.OriginalDigest!);
            }
        }
        foreach (var directory in created)
        {
            CheckExternalPath(directory);
            if (Directory.EnumerateFileSystemEntries(directory).Any(path => !affected.Contains(path)))
                throw new IOException("A branch added by the merge now contains other files. Undo left it intact.");
        }

        var recovery = CreateRecoveryDirectory("merge-undo");
        var moved = new List<(string Relative, string? Backup, string Staged)>();
        var removedDirectories = new List<string>();
        bool keepRecovery = false;
        try
        {
            foreach (var file in files.Reverse())
            {
                var target = CheckedPath(file.Relative);
                var staging = Path.Combine(recovery, moved.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                GuardUndoFile(target, file.Digest);
                if (file.Backup is null) File.Move(target, staging);
                else File.Replace(file.Backup, target, staging);
                moved.Add((file.Relative, file.Backup, staging));
            }
            foreach (var directory in created.Reverse())
            {
                CheckExternalPath(directory);
                Directory.Delete(directory);
                removedDirectories.Add(directory);
            }
        }
        catch (Exception error)
        {
            try
            {
                foreach (var directory in removedDirectories.AsEnumerable().Reverse())
                {
                    CheckExternalPath(directory);
                    Directory.CreateDirectory(directory);
                }
                foreach (var item in moved.AsEnumerable().Reverse())
                {
                    var target = CheckedPath(item.Relative);
                    if (item.Backup is null) File.Move(item.Staged, target);
                    else if (File.Exists(target))
                    {
                        GuardUndoFile(target, files.First(file => file.Relative == item.Relative).OriginalDigest!);
                        File.Replace(item.Staged, target, item.Backup);
                    }
                    else throw new IOException("A restored file was moved before Undo could roll back.");
                }
            }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException or ArgumentException)
            {
                keepRecovery = true;
                throw new IOException($"Undo stopped. Recover the affected files from {recovery}.", new AggregateException(error, rollback));
            }
            throw;
        }
        finally
        {
            if (!keepRecovery)
            {
                try
                {
                    foreach (var item in moved) File.Delete(item.Staged);
                    Directory.Delete(recovery);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static void GuardUndoFile(string path, string expected)
    {
        if (!File.Exists(path) || DigestFile(path) != expected)
            throw new IOException("A Vault file changed after this action. Undo left the files intact.");
    }
}
