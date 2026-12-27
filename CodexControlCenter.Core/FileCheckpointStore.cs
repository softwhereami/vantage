using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record CheckpointInfo(Guid Id, string Name, DateTimeOffset Created, int FileCount);
public sealed record CheckpointPreview(string Path, string SavedHash, string? CurrentHash, string State);
public sealed record CheckpointComparison(string SavedText, string? CurrentText);
public enum CheckpointRestore { Restored, Conflict, Missing, Unsupported }

public sealed class CheckpointRecoveryException(string path, Exception? inner = null)
    : IOException($"A concurrent change or cleanup problem occurred during replacement. Check the target and the local recovery file before continuing. Recovery path: {path}", inner)
{
    public string RecoveryPath { get; } = path;
}

public sealed class FileCheckpointStore(string storageDirectory,
    Func<byte[], byte[]>? protect = null, Func<byte[], byte[]>? unprotect = null)
{
    private const int MaxFile = 5 * 1024 * 1024;
    private const int MaxSnapshot = 10 * 1024 * 1024;
    private const long MaxStorage = 32 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Entry(string Path, string Hash, byte[] Bytes);
    private sealed record Snapshot(CheckpointInfo Info, string Root, List<Entry> Files);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string Root(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    private string Folder(string root) => Path.Combine(storageDirectory,
        Hash(Encoding.UTF8.GetBytes(Root(root).ToUpperInvariant())));

    private static string SafePath(string root, string path)
    {
        root = Root(root);
        var full = Path.GetFullPath(path, root);
        var relative = Path.GetRelativePath(root, full);
        if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative)) throw new InvalidDataException("File is outside the project.");
        if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(segment =>
                segment.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || segment.Equals(".env", StringComparison.OrdinalIgnoreCase)
                || segment.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
                || segment.Equals(".ssh", StringComparison.OrdinalIgnoreCase)
                || segment.Equals(".codex", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("credentials", StringComparison.OrdinalIgnoreCase)
                || segment.Contains(':')
                || segment.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
                || segment.EndsWith(".key", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("This checkpoint excludes credential or Git metadata paths.");
        for (string? p = full; p != null; p = Path.GetDirectoryName(p))
            if ((File.Exists(p) || Directory.Exists(p)) && (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Reparse points are unsupported.");
        return full;
    }

    private static byte[] ReadText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxFile) throw new InvalidDataException("File exceeds checkpoint limit.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || bytes.Contains((byte)0)) throw new InvalidDataException("File is binary or changed.");
        try { _ = Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new InvalidDataException("Only UTF-8 text is supported."); }
        return bytes;
    }

    public CheckpointInfo Create(string projectRoot, string name, IEnumerable<string> paths)
    {
        var root = Root(projectRoot);
        var entries = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var size = 0;
        foreach (var path in paths)
        {
            var full = SafePath(root, path);
            if (!seen.Add(full)) continue;
            if (entries.Count >= 100) throw new InvalidDataException("Too many files.");
            var bytes = ReadText(full);
            size += bytes.Length;
            if (size > MaxSnapshot) throw new InvalidDataException("Checkpoint exceeds size limit.");
            entries.Add(new(Path.GetRelativePath(root, full), Hash(bytes), bytes));
        }
        if (entries.Count == 0) throw new InvalidDataException("Select at least one file.");
        var info = new CheckpointInfo(Guid.NewGuid(), string.IsNullOrWhiteSpace(name) ? "Checkpoint" : name.Trim(), DateTimeOffset.UtcNow, entries.Count);
        var data = JsonSerializer.SerializeToUtf8Bytes(new Snapshot(info, root, entries));
        if (protect is not null)
        {
            var plaintext = data;
            try { data = protect(plaintext); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        var folder = Folder(root);
        Directory.CreateDirectory(folder);
        if (Directory.EnumerateFiles(folder, "*.json").Sum(f => new FileInfo(f).Length) + data.Length > MaxStorage)
            throw new IOException("Checkpoint storage is full.");
        var target = Path.Combine(folder, info.Id + ".json");
        var temp = target + ".tmp";
        try { File.WriteAllBytes(temp, data); File.Move(temp, target); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return info;
    }

    private Snapshot Read(string root, Guid id)
    {
        var path = Path.Combine(Folder(root), id + ".json");
        if (new FileInfo(path).Length > MaxStorage) throw new InvalidDataException("Checkpoint exceeds storage limit.");
        var data = File.ReadAllBytes(path);
        if (unprotect is not null) data = unprotect(data);
        Snapshot snapshot;
        try { snapshot = JsonSerializer.Deserialize<Snapshot>(data) ?? throw new InvalidDataException("Invalid checkpoint."); }
        finally { if (unprotect is not null) CryptographicOperations.ZeroMemory(data); }
        if (!string.Equals(snapshot.Root, Root(root), StringComparison.OrdinalIgnoreCase) || snapshot.Info.Id != id)
            throw new InvalidDataException("Checkpoint belongs to another project.");
        foreach (var entry in snapshot.Files)
        {
            _ = SafePath(root, entry.Path);
            if (entry.Bytes.Length > MaxFile || Hash(entry.Bytes) != entry.Hash) throw new InvalidDataException("Checkpoint integrity check failed.");
        }
        return snapshot;
    }

    public IReadOnlyList<CheckpointInfo> List(string projectRoot)
    {
        var folder = Folder(projectRoot);
        if (!Directory.Exists(folder)) return [];
        var result = new List<CheckpointInfo>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
            if (Guid.TryParse(Path.GetFileNameWithoutExtension(path), out var id))
                result.Add(Read(projectRoot, id).Info);
        return result.OrderByDescending(x => x.Created).ToArray();
    }

    public IReadOnlyList<CheckpointPreview> Preview(string projectRoot, Guid id) =>
        Read(projectRoot, id).Files.Select(entry =>
        {
            var full = SafePath(projectRoot, entry.Path);
            if (!File.Exists(full)) return new CheckpointPreview(entry.Path, entry.Hash, null, "Missing");
            try
            {
                var current = Hash(ReadText(full));
                return new CheckpointPreview(entry.Path, entry.Hash, current, current == entry.Hash ? "Unchanged" : "Changed");
            }
            catch (InvalidDataException) { return new CheckpointPreview(entry.Path, entry.Hash, null, "Unsupported"); }
        }).ToArray();

    public CheckpointComparison ReadComparison(string projectRoot, Guid id, string relativePath)
    {
        var (file, entry) = FindEntry(projectRoot, id, relativePath);
        var full = SafePath(projectRoot, file);
        var saved = Utf8.GetString(entry.Bytes);
        try { return new(saved, Utf8.GetString(ReadText(full))); }
        catch (FileNotFoundException) { return new(saved, null); }
        catch (DirectoryNotFoundException) { return new(saved, null); }
    }

    private (string File, Entry Entry) FindEntry(string projectRoot, Guid id, string relativePath)
    {
        var full = SafePath(projectRoot, relativePath);
        var entry = Read(projectRoot, id).Files.FirstOrDefault(x =>
            string.Equals(SafePath(projectRoot, x.Path), full, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("File is not in this checkpoint.");
        return (full, entry);
    }

    public CheckpointComparison ReviewRestore(string projectRoot,Guid id,CheckpointPreview file)
    {
        var (full,entry) = FindEntry(projectRoot,id,file.Path);
        var current = ReadText(full);
        if (entry.Hash != file.SavedHash || Hash(current) != file.CurrentHash || entry.Hash == file.CurrentHash)
            throw new IOException("The comparison changed. Refresh the checkpoint and review the file again.");
        return new(Utf8.GetString(entry.Bytes),Utf8.GetString(current));
    }

    public CheckpointInfo SaveBeforeRestore(string root,Guid id,CheckpointPreview file)
    {
        _ = ReviewRestore(root,id,file);
        var backup = Create(root,$"Before restore · {Path.GetFileName(file.Path)} · {DateTimeOffset.Now:G}",[file.Path]);
        var (_,entry) = FindEntry(root,backup.Id,file.Path);
        if (entry.Hash != file.CurrentHash) throw new IOException("File changed while saving recovery. Restore cancelled.");
        return backup;
    }

    public CheckpointRestore Restore(string projectRoot, Guid id, string relativePath, string expectedCurrentHash,
        string? expectedSavedHash = null)
    {
        var (full, entry) = FindEntry(projectRoot, id, relativePath);
        if (expectedSavedHash != null && entry.Hash != expectedSavedHash) return CheckpointRestore.Conflict;
        if (!File.Exists(full)) return CheckpointRestore.Missing;
        try
        {
            if (Hash(ReadText(full)) != expectedCurrentHash) return CheckpointRestore.Conflict;
            var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, entry.Bytes);
                _ = SafePath(projectRoot, full);
                if (!File.Exists(full)) return CheckpointRestore.Missing;
                if (Hash(ReadText(full)) != expectedCurrentHash) return CheckpointRestore.Conflict;
                return ReplaceReviewedFile(temp, full, expectedCurrentHash);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (InvalidDataException) { return CheckpointRestore.Unsupported; }
    }

    // Another program can swap the destination between the last read and Replace.
    // Inspect the displaced version itself. Never roll back over another writer.
    internal static CheckpointRestore ReplaceReviewedFile(string temp, string full, string expectedHash)
    {
        var displaced = full + "." + Guid.NewGuid().ToString("N") + ".recovery";
        try
        {
            File.Replace(temp,full,displaced);
            if ((File.GetAttributes(displaced) & FileAttributes.ReparsePoint) == 0 &&
                Hash(ReadText(displaced)) == expectedHash)
            {
                File.Delete(displaced);
                return CheckpointRestore.Restored;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!File.Exists(displaced)) throw;
            throw new CheckpointRecoveryException(displaced,ex);
        }
        throw new CheckpointRecoveryException(displaced);
    }
}
