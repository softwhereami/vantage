using System.Security.Cryptography;
using System.Text;

namespace CodexControlCenter.Core;

public sealed record EditorFile(
    string Path,
    string Text,
    string DiskHash,
    bool Utf8Bom,
    string LineEnding);

public enum SaveOutcome { Saved, Conflict, Missing, Unsupported }

public sealed record SaveResult(SaveOutcome Outcome, string? DiskHash = null);

public sealed class EditorFileService
{
    public const long MaximumEditorBytes = 5 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public async Task<EditorFile> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        path = Path.GetFullPath(path);
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("File no longer exists.", path);
        if (info.Length > MaximumEditorBytes)
            throw new InvalidDataException("This file is larger than the editor's 5 MB safety limit.");
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        if (bytes.Contains((byte)0)) throw new InvalidDataException("Binary files cannot be edited as text.");
        var bom = bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF });
        string text;
        try { text = StrictUtf8.GetString(bytes.AsSpan(bom ? 3 : 0)); }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("This file is not valid UTF-8. Encoding selection is not available yet.");
        }
        var eol = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return new EditorFile(path, text, Hash(bytes), bom, eol);
    }

    public async Task<SaveResult> SaveAsync(EditorFile opened, string text,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(opened.Path)) return new SaveResult(SaveOutcome.Missing);
        if ((File.GetAttributes(opened.Path) & FileAttributes.ReparsePoint) != 0)
            return new SaveResult(SaveOutcome.Unsupported);
        var current = await File.ReadAllBytesAsync(opened.Path, cancellationToken);
        if (Hash(current) != opened.DiskHash) return new SaveResult(SaveOutcome.Conflict);

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (opened.LineEnding == "\r\n")
            normalized = normalized.Replace("\n", "\r\n", StringComparison.Ordinal);
        var body = StrictUtf8.GetBytes(normalized);
        byte[] bytes = opened.Utf8Bom ? [0xEF, 0xBB, 0xBF, .. body] : body;
        var temporary = opened.Path + ".codex-control-center-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            current = await File.ReadAllBytesAsync(opened.Path, cancellationToken);
            if (Hash(current) != opened.DiskHash) return new SaveResult(SaveOutcome.Conflict);
            File.Move(temporary, opened.Path, overwrite: true);
            return new SaveResult(SaveOutcome.Saved, Hash(bytes));
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public async Task<EditorFile> SaveCopyAsync(EditorFile opened, string text, string destination,
        CancellationToken cancellationToken = default)
    {
        destination = Path.GetFullPath(destination);
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (opened.LineEnding == "\r\n")
            normalized = normalized.Replace("\n", "\r\n", StringComparison.Ordinal);
        var body = StrictUtf8.GetBytes(normalized);
        byte[] bytes = opened.Utf8Bom ? [0xEF, 0xBB, 0xBF, .. body] : body;
        if (bytes.LongLength > MaximumEditorBytes)
            throw new InvalidDataException("The copy exceeds the editor's 5 MB safety limit.");
        await using (var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await stream.WriteAsync(bytes, cancellationToken);
        return new EditorFile(destination, normalized, Hash(bytes), opened.Utf8Bom, opened.LineEnding);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
