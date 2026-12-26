using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexControlCenter.Core;

public enum VaultMergeChoice { KeepLocal, UseImported }

public sealed record VaultMergeQuestion(string Id, string LocalPath, string ImportedPath, string LocalText, string ImportedText);
public sealed record VaultMergeConflict(string Id, string LocalPath, string ImportedPath, bool SameTopic,
    VaultMergeQuestion? Question, string? LocalTitle, string? ImportedTitle);
public sealed record VaultMergeAddition(string ImportedPath, string DestinationPath, bool IsBranch);
public sealed record VaultExportResult(int Files, int Branches, int Skipped);
public sealed record VaultMergeResult(int FilesAdded, int BranchesAdded, int FilesReplaced, int Identical, int KeptLocal);

internal sealed record VaultArchiveItem(string Path, bool IsBranch, string? Digest = null,
    VaultNote? Note = null, string? StagedFile = null, bool Protected = false);

public sealed class VaultMergePlan : IDisposable
{
    internal string Root { get; }
    internal DirectoryInfo Stage { get; }
    internal IReadOnlyDictionary<string, VaultArchiveItem> Local { get; }
    internal IReadOnlyDictionary<string, VaultArchiveItem> Incoming { get; }
    internal bool Closed { get; private set; }
    public IReadOnlyList<VaultMergeAddition> Additions { get; }
    public IReadOnlyList<VaultMergeConflict> Conflicts { get; }
    public int Identical { get; }

    internal VaultMergePlan(string root, DirectoryInfo stage, IReadOnlyDictionary<string, VaultArchiveItem> local,
        IReadOnlyDictionary<string, VaultArchiveItem> incoming, List<VaultMergeAddition> additions,
        List<VaultMergeConflict> conflicts, int identical)
    {
        Root = root;
        Stage = stage;
        Local = local;
        Incoming = incoming;
        Additions = additions.AsReadOnly();
        Conflicts = conflicts.AsReadOnly();
        Identical = identical;
    }

    public void Dispose()
    {
        if (Closed) return;
        Closed = true;
        try { Stage.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public sealed partial class VaultWorkspace
{
    private const int ArchiveEntries = 4096;
    private const int ArchiveDepth = 48;
    private const long ArchiveFileBytes = 256L * 1024 * 1024;
    private const long ArchiveTotalBytes = 1024L * 1024 * 1024;
    private const int CentralDirectoryBytes = 8 * 1024 * 1024;
    private const int ReviewTextLength = 2200;
    private const long HighCompressionThreshold = 16 * 1024 * 1024;
    private const int MaxCompressionRatio = 250;
    private static readonly StringComparer ArchivePaths = StringComparer.OrdinalIgnoreCase;
    private static readonly uint[] ZipCrcTable = BuildZipCrcTable();
    private static readonly HashSet<string> PrivateArchiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".ssh", ".aws", ".azure", ".codex", ".agents", ".netrc", ".npmrc", "auth.json",
        "credentials.json", "secrets.json", "settings.json", "preferences.json", "agent-profiles.json",
        "vault-colors.json", "config.toml", "id_rsa", "id_ed25519"
    };

    public VaultExportResult ExportArchive(string path, bool replaceExisting = false, CancellationToken cancellationToken = default)
    {
        path = Path.GetFullPath(path);
        RejectArchiveDestinationInsideVault(path);
        CheckExternalPath(path);
        var (nodes, skipped) = Snapshot(cancellationToken, hashFiles: false);
        var items = nodes.Values.Where(item => !item.Protected).OrderBy(item => item.Path, ArchivePaths).ToArray();
        var staging = Path.Combine(Path.GetDirectoryName(path)!, $".vault-{Guid.NewGuid():N}.tmp");
        long total = 0;
        try
        {
            using (var archive = new ZipArchive(new FileStream(staging, FileMode.CreateNew), ZipArchiveMode.Create))
            {
                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sourcePath = CheckedPath(item.Path);
                    var length = item.IsBranch ? 0 : new FileInfo(sourcePath).Length;
                    var entry = archive.CreateEntry(item.Path + (item.IsBranch ? "/" : ""),
                        length >= HighCompressionThreshold ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
                    entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    if (item.IsBranch) continue;
                    using var source = File.OpenRead(sourcePath);
                    AddSize(source.Length, ref total);
                    using var output = entry.Open();
                    CopyBounded(source, output, source.Length, cancellationToken);
                }
            }
            CheckExternalPath(path);
            File.Move(staging, path, replaceExisting);
        }
        finally { File.Delete(staging); }
        int branches = items.Count(item => item.IsBranch);
        return new(items.Length - branches, branches, skipped);
    }

    public VaultMergePlan PlanArchiveMerge(string path, CancellationToken cancellationToken = default)
    {
        var stage = Directory.CreateTempSubdirectory("codex-vault-merge-");
        try
        {
            var incoming = ReadIncomingArchive(path, stage.FullName, cancellationToken);
            var (local, _) = Snapshot(cancellationToken, hashFiles: true);
            return BuildMergePlan(stage, local, incoming);
        }
        catch
        {
            try { stage.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private VaultMergePlan BuildMergePlan(DirectoryInfo stage, Dictionary<string, VaultArchiveItem> local,
        Dictionary<string, VaultArchiveItem> incoming)
    {
        var additions = new List<VaultMergeAddition>();
        var conflicts = new List<VaultMergeConflict>();
        var mappedBranches = new Dictionary<string, string>(ArchivePaths) { [""] = "" };
        var occupied = new HashSet<string>(local.Keys, ArchivePaths);
        var claimed = new HashSet<string>(ArchivePaths);
        var allocatedFallbacks = new HashSet<string>(ArchivePaths);
        var originalIncomingPaths = new HashSet<string>(incoming.Keys, ArchivePaths);
        var topicIndex = local.Values.Where(item => item.Note is not null)
            .ToLookup(item => TopicKey(ParentOf(item.Path), item.Note!), ArchivePaths);
        int identical = 0;

        foreach (var item in incoming.Values.Where(item => item.IsBranch).OrderBy(item => Depth(item.Path)).ThenBy(item => item.Path, ArchivePaths))
        {
            var parent = mappedBranches[ParentOf(item.Path)];
            var target = Join(parent, FileName(item.Path));
            if (local.TryGetValue(target, out var existing) && existing.IsBranch && !existing.Protected)
                target = existing.Path;
            else
            {
                // Preserve both structures when a file or protected item occupies an imported branch name.
                if (occupied.Contains(target)) target = Alternate(parent, FileName(item.Path), extension: "", isBranch: true);
                if (occupied.Add(target)) additions.Add(new(item.Path, target, true));
            }
            mappedBranches.Add(item.Path, target);
        }

        // Exact path conflicts take precedence over title matches elsewhere in the branch.
        var files = incoming.Values.Where(item => !item.IsBranch).OrderBy(item => item.Path, ArchivePaths).ToArray();
        foreach (var item in files.OrderByDescending(item => local.TryGetValue(
                     Join(mappedBranches[ParentOf(item.Path)], FileName(item.Path)), out var match) && !match.IsBranch && !match.Protected))
        {
            var parent = mappedBranches[ParentOf(item.Path)];
            var target = Join(parent, FileName(item.Path));
            local.TryGetValue(target, out var existing);
            if (existing is { IsBranch: false, Protected: false })
            {
                claimed.Add(existing.Path);
                if (IsIdentical(existing, item)) identical++;
                else AddConflict(existing, item, false);
                continue;
            }

            if (item.Note is { } note)
            {
                var sameTopic = topicIndex[TopicKey(parent, note)].Where(candidate => !claimed.Contains(candidate.Path)).Take(2).ToArray();
                if (sameTopic.Length == 1)
                {
                    var candidate = sameTopic[0];
                    claimed.Add(candidate.Path);
                    if (IsIdentical(candidate, item)) identical++;
                    else AddConflict(candidate, item, true);
                    continue;
                }
            }

            if (occupied.Contains(target))
            {
                if (item.Note is not null)
                {
                    // A managed note keeps its UUID filename, including in a conflict-copy branch.
                    parent = Alternate(parent, Path.GetFileNameWithoutExtension(item.Path), extension: "", isBranch: true);
                    if (occupied.Add(parent)) additions.Add(new(item.Path, parent, true));
                    target = Join(parent, FileName(item.Path));
                }
                else
                {
                    var extension = Path.GetExtension(item.Path);
                    target = Alternate(parent, Path.GetFileNameWithoutExtension(item.Path), extension, isBranch: false);
                }
            }
            if (local.TryGetValue(target, out var fallback) && !fallback.IsBranch && !fallback.Protected)
            {
                claimed.Add(fallback.Path);
                if (IsIdentical(fallback, item)) identical++;
                else AddConflict(fallback, item, false);
            }
            else
            {
                occupied.Add(target);
                additions.Add(new(item.Path, target, false));
            }
        }

        return new(root, stage, local, incoming, additions, conflicts, identical);

        string Alternate(string parent, string stem, string extension, bool isBranch)
        {
            for (int copy = 1; ; copy++)
            {
                var suffix = copy == 1 ? " (imported)" : $" (imported {copy})";
                int stemLength = Math.Min(stem.Length, 255 - suffix.Length - extension.Length);
                if (stemLength < 0) throw new IOException("An imported filename is too long to keep alongside the local branch.");
                var candidate = Join(parent, stem[..stemLength] + suffix + extension);
                if (originalIncomingPaths.Contains(candidate) || allocatedFallbacks.Contains(candidate)) continue;
                local.TryGetValue(candidate, out var current);
                if (!occupied.Contains(candidate) || (current is not null &&
                    !current.Protected && current.IsBranch == isBranch && !claimed.Contains(candidate)))
                {
                    ValidateArchivePath(candidate);
                    allocatedFallbacks.Add(candidate);
                    return current?.Path ?? candidate;
                }
            }
        }

        void AddConflict(VaultArchiveItem existing, VaultArchiveItem item, bool sameTopic)
        {
            var left = ReadReviewText(CheckedPath(existing.Path), existing);
            var right = ReadReviewText(item.StagedFile!, item);
            var question = left is not null && right is not null
                ? new VaultMergeQuestion(item.Path, existing.Path, item.Path, left, right) : null;
            conflicts.Add(new(item.Path, existing.Path, item.Path, sameTopic, question, existing.Note?.Title, item.Note?.Title));
        }
    }

    public VaultMergeResult ApplyArchiveMerge(VaultMergePlan plan, IReadOnlyDictionary<string, VaultMergeChoice> choices,
        CancellationToken cancellationToken = default) => ApplyArchiveMergeCore(plan, choices, false, cancellationToken).Result;

    public VaultRecordedMerge ApplyArchiveMergeWithUndo(VaultMergePlan plan, IReadOnlyDictionary<string, VaultMergeChoice> choices,
        CancellationToken cancellationToken = default) => ApplyArchiveMergeCore(plan, choices, true, cancellationToken);

    private VaultRecordedMerge ApplyArchiveMergeCore(VaultMergePlan plan, IReadOnlyDictionary<string, VaultMergeChoice> choices,
        bool captureUndo, CancellationToken cancellationToken)
    {
        if (plan.Closed || !ArchivePaths.Equals(root, plan.Root)) throw new IOException("Open a current merge review for this Vault.");
        foreach (var conflict in plan.Conflicts)
            if (!choices.TryGetValue(conflict.Id, out var choice) || choice is not (VaultMergeChoice.KeepLocal or VaultMergeChoice.UseImported))
                throw new ArgumentException("Choose how to resolve every conflict before applying the merge.");
        var (current, _) = Snapshot(cancellationToken, hashFiles: true);
        if (current.Count != plan.Local.Count || current.Any(pair => !plan.Local.TryGetValue(pair.Key, out var old) ||
            old.Path != pair.Value.Path || old.Digest != pair.Value.Digest || old.IsBranch != pair.Value.IsBranch ||
            old.Protected != pair.Value.Protected))
            throw new IOException("The Vault changed after this review opened. Review the archive again.");

        var branches = plan.Additions.Where(addition => addition.IsBranch).OrderBy(addition => Depth(addition.DestinationPath))
            .ThenBy(addition => addition.DestinationPath, ArchivePaths).ToArray();
        var files = plan.Additions.Where(addition => !addition.IsBranch).ToArray();
        var replacements = plan.Conflicts.Where(conflict => choices[conflict.Id] == VaultMergeChoice.UseImported).ToArray();
        var created = new List<string>();
        var applied = new List<(string Relative, string? Backup, string Digest, string? OriginalDigest)>();
        try
        {
            if (branches.Length + files.Length + replacements.Length > 0)
            {
                var rootPath = CheckedPath("");
                if (!Directory.Exists(rootPath))
                {
                    Directory.CreateDirectory(rootPath);
                    created.Add(rootPath);
                }
            }
            foreach (var branch in branches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = CheckedPath(branch.DestinationPath);
                if (File.Exists(directory) || Directory.Exists(directory))
                    throw new IOException("A destination appeared while the Vault merge was being applied.");
                Directory.CreateDirectory(directory);
                created.Add(directory);
            }
            foreach (var file in files)
                WriteFile(plan.Incoming[file.ImportedPath], file.DestinationPath, null);
            foreach (var replacement in replacements)
                WriteFile(plan.Incoming[replacement.ImportedPath], replacement.LocalPath, plan.Local[replacement.LocalPath].Digest);
        }
        catch (Exception error)
        {
            var rollbackFailures = new List<string>();
            for (int index = applied.Count - 1; index >= 0; index--)
            {
                var (relative, backup, digest, _) = applied[index];
                try
                {
                    var target = CheckedPath(relative);
                    if (DigestFile(target) != digest) throw new IOException("This file changed again.");
                    if (backup is null) File.Delete(target);
                    else File.Move(backup, target, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                { rollbackFailures.Add(backup ?? relative); }
            }
            for (int index = created.Count - 1; index >= 0; index--)
            {
                try { Directory.Delete(created[index]); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            if (rollbackFailures.Count > 0)
                throw new IOException("The merge stopped and could not restore every item. Check " + string.Join(", ", rollbackFailures), error);
            throw;
        }
        var result = new VaultMergeResult(files.Length, branches.Length, replacements.Length, plan.Identical,
            plan.Conflicts.Count - replacements.Length);
        if (captureUndo && (created.Count > 0 || applied.Count > 0)) return new(result, RecordMergeUndo(created, applied));

        foreach (var item in applied)
        {
            if (item.Backup is not { } backup) continue;
            try { File.Delete(backup); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new(result, null);

        void WriteFile(VaultArchiveItem item, string relative, string? previousDigest)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = CheckedPath(relative);
            var parent = Path.GetDirectoryName(target)!;
            var staging = Path.Combine(parent, $".vault-{Guid.NewGuid():N}.tmp");
            var backup = previousDigest is null ? null : Path.Combine(parent, $".vault-{Guid.NewGuid():N}.tmp");
            try
            {
                var id = Path.GetFileNameWithoutExtension(relative);
                using (var source = File.OpenRead(item.StagedFile!))
                using (var output = new FileStream(staging, FileMode.CreateNew))
                {
                    if (item.Note is { } note && (note.Curated || note.Id != id))
                    {
                        // Curation is a trust decision made in the destination workspace.
                        var imported = ReadArchiveNote(item.StagedFile!, note.Id, includeBody: true)
                            ?? throw new InvalidDataException("The staged Vault note changed.");
                        output.Write(Utf8.GetBytes(VaultStore.Serialize(imported with { Id = id, Curated = false })));
                    }
                    else CopyBounded(source, output, source.Length, cancellationToken);
                }
                if (DigestFile(item.StagedFile!) != item.Digest) throw new IOException("The staged import changed after review.");
                var digest = DigestFile(staging);
                target = CheckedPath(relative);
                if (previousDigest is null)
                {
                    File.Move(staging, target);
                    applied.Add((relative, null, digest, null));
                }
                else
                {
                    if (DigestFile(target) != previousDigest) throw new IOException("A local file changed during the merge.");
                    File.Replace(staging, target, backup);
                    applied.Add((relative, backup, digest, previousDigest));
                    if (DigestFile(backup!) != previousDigest) throw new IOException("A local file changed during the merge.");
                }
            }
            finally { File.Delete(staging); }
        }
    }

    private (Dictionary<string, VaultArchiveItem> Items, int Skipped) Snapshot(CancellationToken token, bool hashFiles)
    {
        var paths = new Dictionary<string, VaultArchiveItem>(ArchivePaths);
        var branches = new Stack<string>();
        var directory = CheckedPath("");
        int skipped = 0;
        long total = 0;
        if (Directory.Exists(directory)) branches.Push("");
        else if (File.Exists(directory)) throw new IOException("The Vault root is occupied by a file.");
        while (branches.TryPop(out var branch))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(CheckedPath(branch)))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (IsStagingFile(name) || IsOldNoteStaging(name)) continue;
                var relative = Join(branch, name);
                var attributes = File.GetAttributes(path);
                bool isBranch = (attributes & FileAttributes.Directory) != 0;
                bool blocked = (attributes & FileAttributes.ReparsePoint) != 0 || IsPrivateArchiveName(name);
                if (paths.Count >= ArchiveEntries) throw new IOException("The Vault has too many entries for a single archive.");
                if (!blocked) ValidateArchivePath(relative);
                if (!paths.TryAdd(relative, new(relative, isBranch, Protected: blocked)))
                    throw new IOException("The Vault has names that differ only in capitalization.");
                if (blocked) { skipped++; continue; }
                if (isBranch) { branches.Push(relative); continue; }
                var source = CheckedPath(relative);
                AddSize(new FileInfo(source).Length, ref total);
                if (!hashFiles) continue;
                paths[relative] = new(relative, false, DigestFile(source), ReadNoteForArchive(source, relative));
            }
        }
        return (paths, skipped);
    }

    private static Dictionary<string, VaultArchiveItem> ReadIncomingArchive(string path, string staging, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        CheckExternalPath(path);
        using var file = File.OpenRead(path);
        CheckZipDirectory(file);
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        if (archive.Entries.Count > ArchiveEntries) throw new InvalidDataException("The archive contains too many entries.");
        var items = new Dictionary<string, VaultArchiveItem>(ArchivePaths);
        var entryPaths = new HashSet<string>(ArchivePaths);
        var sources = new List<(ZipArchiveEntry Entry, string Relative)>();
        long total = 0;

        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            string pathInZip = entry.FullName;
            bool branch = pathInZip.EndsWith('/');
            string relative = branch ? pathInZip[..^1] : pathInZip;
            ValidateArchivePath(relative);
            int unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                unixType != 0 && unixType != (branch ? 0x4000 : 0x8000) ||
                !branch && (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0)
                throw new InvalidDataException("The archive contains a linked or special entry.");
            if (!entryPaths.Add(relative)) throw new InvalidDataException("The archive contains duplicate paths.");
            if (branch && entry.Length != 0) throw new InvalidDataException("An archive directory contains file data.");
            AddSize(entry.Length, ref total);
            if (entry.CompressedLength < 0 || entry.CompressedLength > file.Length ||
                entry.Length >= HighCompressionThreshold && entry.CompressedLength < (entry.Length + MaxCompressionRatio - 1) / MaxCompressionRatio)
                throw new InvalidDataException("An archive entry exceeds the supported compression ratio.");
            var parent = ParentOf(relative);
            while (parent.Length > 0)
            {
                AddPath(parent, true);
                parent = ParentOf(parent);
            }
            AddPath(relative, branch);
            if (!branch) sources.Add((entry, relative));
        }

        foreach (var (entry, relative) in sources)
        {
            token.ThrowIfCancellationRequested();
            var stagedFile = Path.Combine(staging, Guid.NewGuid().ToString("N"));
            using (var source = entry.Open())
            using (var output = new FileStream(stagedFile, FileMode.CreateNew))
                CopyBounded(source, output, entry.Length, token, entry.Crc32);
            items[relative] = new(relative, false, DigestFile(stagedFile), ReadNoteForArchive(stagedFile, relative), stagedFile);
        }
        return items;

        void AddPath(string relative, bool branch)
        {
            if (items.TryGetValue(relative, out var previous))
            {
                if (previous.Path != relative || previous.IsBranch != branch)
                    throw new InvalidDataException("The archive contains conflicting paths.");
                return;
            }
            if (items.Count >= ArchiveEntries) throw new InvalidDataException("The archive expands into too many branches or files.");
            items.Add(relative, new(relative, branch));
        }
    }

    private static void CheckZipDirectory(FileStream file)
    {
        if (file.Length > ArchiveTotalBytes + CentralDirectoryBytes) throw new InvalidDataException("Archive size exceeds the limit.");
        int tailLength = (int)Math.Min(file.Length, 22 + ushort.MaxValue);
        var tail = new byte[tailLength];
        file.Position = file.Length - tailLength;
        file.ReadExactly(tail);
        for (int index = tail.Length - 22; index >= 0; index--)
        {
            var trailer = tail.AsSpan(index);
            if (BinaryPrimitives.ReadUInt32LittleEndian(trailer) != 0x06054B50 ||
                BinaryPrimitives.ReadUInt16LittleEndian(trailer[20..]) != trailer.Length - 22) continue;
            uint disks = BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]);
            int diskEntries = BinaryPrimitives.ReadUInt16LittleEndian(trailer[8..]);
            int totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(trailer[10..]);
            uint centralSize = BinaryPrimitives.ReadUInt32LittleEndian(trailer[12..]);
            uint centralOffset = BinaryPrimitives.ReadUInt32LittleEndian(trailer[16..]);
            if (disks != 0 || diskEntries != totalEntries || totalEntries > ArchiveEntries ||
                centralSize > CentralDirectoryBytes || (long)centralSize + centralOffset != file.Length - tailLength + index)
                throw new InvalidDataException("The archive directory exceeds supported ZIP limits.");
            file.Position = 0;
            return;
        }
        throw new InvalidDataException("The file is not a supported ZIP archive.");
    }

    private static void ValidateArchivePath(string relative)
    {
        if (relative.Length > 1024 || Depth(relative) > ArchiveDepth)
            throw new InvalidDataException("The archive contains a path beyond the supported size or depth.");
        foreach (var part in relative.Split('/'))
        {
            try { ValidateName(part, trim: false); }
            catch (ArgumentException ex) { throw new InvalidDataException("The archive contains an unsafe path.", ex); }
            if (part.Length > 255 || IsPrivateArchiveName(part))
                throw new InvalidDataException("The archive contains a reserved path.");
        }
    }

    private static bool IsPrivateArchiveName(string name) => PrivateArchiveNames.Contains(name) || IsGitHubPointerName(name) ||
        name.Equals(".env", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(name).ToLowerInvariant() is ".pem" or ".key" or ".pfx" or ".p12";
    private static bool IsOldNoteStaging(string name) =>
        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && name.Length == 72 &&
        name.AsSpan(32, 4).SequenceEqual(".md.") && Guid.TryParseExact(name.AsSpan(0, 32), "N", out _) &&
        Guid.TryParseExact(name.AsSpan(36, 32), "N", out _);

    private static string ParentOf(string relative) => relative[..Math.Max(0, relative.LastIndexOf('/'))];
    private static string FileName(string relative) => relative[(relative.LastIndexOf('/') + 1)..];
    private static int Depth(string relative) => 1 + relative.Count(character => character == '/');
    private static string TopicKey(string parent, VaultNote note) => parent + "\0" +
        string.Join(' ', note.Title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private bool IsIdentical(VaultArchiveItem local, VaultArchiveItem imported)
    {
        if (local.Digest == imported.Digest) return true;
        // A prior import can have a different curation flag or UUID while carrying the same note.
        return local.Note is { } left && imported.Note is { } right && left.Title == right.Title &&
            left.Tags.SequenceEqual(right.Tags) && left.Project == right.Project &&
            imported.StagedFile is not null &&
            ReadArchiveNote(CheckedPath(local.Path), left.Id, true) is { } localNote &&
            ReadArchiveNote(imported.StagedFile, right.Id, true) is { } importedNote && localNote.Body == importedNote.Body;
    }

    private static VaultNote? ReadNoteForArchive(string path, string relative)
    {
        var id = Path.GetFileNameWithoutExtension(relative);
        return Path.GetExtension(relative).Equals(".md", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(id, "N", out _)
            ? ReadArchiveNote(path, id, includeBody: false) : null;
    }

    private static VaultNote? ReadArchiveNote(string path, string id, bool includeBody)
    {
        if (new FileInfo(path).Length > 150000) return null;
        try
        {
            using var reader = new StreamReader(path);
            var note = VaultStore.ParseHeader(reader.ReadLine(), id);
            return note is not null && includeBody ? note with { Body = reader.ReadToEnd() } : note;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException) { return null; }
    }

    private static string? ReadReviewText(string path, VaultArchiveItem item)
    {
        if (!TextExtensions.Contains(Path.GetExtension(item.Path))) return null;
        if (item.Note is { } note)
        {
            var document = ReadArchiveNote(path, note.Id, true);
            return document is null ? null : LimitReviewText($"Title: {document.Title}\nTags: {string.Join(", ", document.Tags)}\n\n{document.Body}");
        }
        try
        {
            using var input = new StreamReader(path, Utf8, detectEncodingFromByteOrderMarks: true);
            var text = new char[ReviewTextLength + 1];
            var length = input.ReadBlock(text);
            if (Array.IndexOf(text, '\0', 0, length) >= 0) return null;
            return LimitReviewText(new string(text, 0, length));
        }
        catch (DecoderFallbackException) { return null; }
    }

    private static string LimitReviewText(string text) => text.Length <= ReviewTextLength ? text : text[..ReviewTextLength] + "\n[Preview shortened]";

    private static void CheckExternalPath(string path)
    {
        RejectReparsePoint(path);
        for (var parent = new FileInfo(path).Directory; parent is not null; parent = parent.Parent)
            RejectReparsePoint(parent.FullName);
    }

    private static void AddSize(long bytes, ref long total)
    {
        if (bytes < 0 || bytes > ArchiveFileBytes || bytes > ArchiveTotalBytes - total)
            throw new InvalidDataException("The archive exceeds its per-file or total expanded size limit.");
        total += bytes;
    }

    private static uint[] BuildZipCrcTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            uint crc = index;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xEDB88320u;
            table[index] = crc;
        }
        return table;
    }

    private static void CopyBounded(Stream source, Stream destination, long length, CancellationToken token, uint? expectedCrc = null)
    {
        var bytes = new byte[81920];
        long remaining = length;
        uint crc = uint.MaxValue;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = source.Read(bytes, 0, (int)Math.Min(bytes.Length, remaining));
            if (count == 0) throw new InvalidDataException("An archive entry ended before its declared length.");
            destination.Write(bytes, 0, count);
            if (expectedCrc is not null)
                foreach (byte value in bytes.AsSpan(0, count)) crc = ZipCrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
            remaining -= count;
        }
        if (source.ReadByte() != -1) throw new InvalidDataException("An archive entry exceeds its declared length.");
        if (expectedCrc is uint expected && ~crc != expected)
            throw new InvalidDataException("An archive entry failed its integrity check.");
    }

    private static string DigestFile(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }
}
