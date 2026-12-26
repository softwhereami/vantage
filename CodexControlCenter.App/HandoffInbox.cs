using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace CodexControlCenter.App;

internal sealed record ChatHandoff(Guid Id, string From, DateTimeOffset CreatedAt, string Excerpt)
{
    public string Label => $"{From}  ·  {CreatedAt.LocalDateTime:g}";
}

internal sealed class HandoffInbox(string directory)
{
    public const int MaxExcerptLength = 24_000;
    private const int MaxFileBytes = 256 * 1024;

    public void Add(string from, string excerpt)
    {
        if (string.IsNullOrWhiteSpace(from) || from.Length > 240 ||
            string.IsNullOrWhiteSpace(excerpt) || excerpt.Length > MaxExcerptLength)
            throw new ArgumentException("Choose a non-empty excerpt under 24,000 characters.");

        var handoff = new ChatHandoff(Guid.NewGuid(), from, DateTimeOffset.UtcNow, excerpt);
        Directory.CreateDirectory(directory);
        var path = PathFor(handoff.Id);
        var temp = path + ".tmp";
        var plain = JsonSerializer.SerializeToUtf8Bytes(handoff);
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
            File.Move(temp, path);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            try { File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public (ChatHandoff[] Items, int Unreadable) Read()
    {
        if (!Directory.Exists(directory)) return ([], 0);
        var items = new List<ChatHandoff>();
        var unreadable = 0;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.handoff")
                     .OrderByDescending(file => file.LastWriteTimeUtc).Take(100))
        {
            try
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > MaxFileBytes ||
                    !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id))
                    throw new InvalidDataException();
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(file.FullName), null, DataProtectionScope.CurrentUser);
                try
                {
                    if (JsonSerializer.Deserialize<ChatHandoff>(plain) is not { From.Length: > 0 and <= 240,
                            Excerpt.Length: > 0 and <= MaxExcerptLength } item || item.Id != id)
                        throw new InvalidDataException();
                    items.Add(item);
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                                          JsonException or CryptographicException)
            { unreadable++; }
        }
        return (items.ToArray(), unreadable);
    }

    public void Remove(Guid id) => File.Delete(PathFor(id));

    private string PathFor(Guid id) => Path.Combine(directory, id.ToString("N") + ".handoff");
}
