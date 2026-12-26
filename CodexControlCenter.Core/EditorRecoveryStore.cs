using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record EditorRecovery(string Path, string Text, string DiskHash, bool Utf8Bom, string LineEnding);

public sealed class EditorRecoveryStore(string directory, Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect)
{
    private const int MaxEntries = 16;
    private const long MaxTotalBytes = 32 * 1024 * 1024;
    private const int MaxRecordBytes = 6 * 1024 * 1024;

    public void Save(EditorFile file, string text)
    {
        if (text.Length > EditorFileService.MaximumEditorBytes)
            throw new InvalidDataException("Recovery buffer exceeds the size limit.");
        var record = new EditorRecovery(file.Path, text, file.DiskHash, file.Utf8Bom, file.LineEnding);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(record);
        if (plaintext.Length > MaxRecordBytes) throw new InvalidDataException("Recovery buffer exceeds the size limit.");
        byte[] bytes;
        try { bytes = protect(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        if (bytes.Length > MaxRecordBytes) throw new InvalidDataException("Recovery buffer exceeds the size limit.");
        Directory.CreateDirectory(directory);
        var path = EntryPath(file.Path);
        var existing = new DirectoryInfo(directory).GetFiles("*.json").Where(f => !string.Equals(f.FullName, path, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (existing.Length >= MaxEntries || existing.Sum(f => f.Length) + bytes.Length > MaxTotalBytes)
            throw new IOException("Recovery storage is full.");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public IReadOnlyList<EditorRecovery> Load()
    {
        if (!Directory.Exists(directory)) return [];
        var records = new List<EditorRecovery>();
        foreach (var file in new DirectoryInfo(directory).GetFiles("*.json").Take(MaxEntries))
        {
            if (file.Length > MaxRecordBytes || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            try
            {
                var plaintext = unprotect(File.ReadAllBytes(file.FullName));
                EditorRecovery? record;
                try { record = JsonSerializer.Deserialize<EditorRecovery>(plaintext); }
                finally { CryptographicOperations.ZeroMemory(plaintext); }
                if (record is not null && Path.IsPathFullyQualified(record.Path) &&
                    string.Equals(EntryPath(record.Path), file.FullName, StringComparison.OrdinalIgnoreCase))
                    records.Add(record);
            }
            catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or CryptographicException) { }
        }
        return records;
    }

    public void Delete(string path)
    {
        var entry = EntryPath(path);
        if (File.Exists(entry)) File.Delete(entry);
    }

    private string EntryPath(string path)
    {
        var key = Path.GetFullPath(path).ToUpperInvariant();
        return Path.Combine(Path.GetFullPath(directory), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    }
}
