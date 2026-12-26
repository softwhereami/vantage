using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed class SessionCatalog(RolloutReader reader, string? registrationDirectory = null)
{
    private readonly Dictionary<string, (long Length, DateTime LastWrite, SessionInfo Session)> _metadata =
        new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<SessionInfo>> DiscoverAsync(
        string codexHome,
        CancellationToken cancellationToken = default)
    {
        var sessionsRoot = Path.Combine(codexHome, "sessions");
        var names = await ReadNamesAsync(Path.Combine(codexHome, "session_index.jsonl"), cancellationToken);
        var sessions = new Dictionary<string, SessionInfo>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
        };
        var roots = new[] { sessionsRoot, Path.Combine(codexHome, "archived_sessions") };
        foreach (var root in roots.Where(Directory.Exists))
        foreach (var path in Directory.EnumerateFiles(root, "rollout*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                seen.Add(path);
                var info = new FileInfo(path);
                SessionInfo? session;
                if (_metadata.TryGetValue(path, out var cached)
                    && cached.Length == info.Length && cached.LastWrite == info.LastWriteTimeUtc)
                    session = cached.Session;
                else
                {
                    session = await reader.ReadMetadataAsync(path, null, cancellationToken);
                    if (session is not null) _metadata[path] = (info.Length, info.LastWriteTimeUtc, session);
                }
                if (session is null) continue;
                if (names.TryGetValue(session.Id, out var name))
                {
                    if (name != CodexAppServerConnection.InitialThreadName && name != "New Control Center session") session = session with { Name = name };
                    else if (session.Name == RolloutReader.UnnamedSessionTitle(session.Id))
                        session = session with { Name = "New session" };
                }
                if (!sessions.TryGetValue(session.Id, out var previous)
                    || session.LastActivityAt > previous.LastActivityAt)
                    sessions[session.Id] = session;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or InvalidDataException or EndOfStreamException)
            {
                // An incomplete or incompatible record must not hide other sessions.
            }
        }
        foreach (var missing in _metadata.Keys.Where(path => !seen.Contains(path)).ToArray())
            _metadata.Remove(missing);
        if (registrationDirectory is not null)
            ReadRegistrations(registrationDirectory, sessions, names, cancellationToken);
        return sessions.Values.OrderByDescending(s => s.LastActivityAt).ToArray();
    }

    private static void ReadRegistrations(string spool, Dictionary<string, SessionInfo> sessions,
        Dictionary<string, string> names, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(spool)) return;
        foreach (var path in Directory.EnumerateFiles(spool, "*.json").Take(256))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var file = new FileInfo(path);
                if (file.Length > 64 * 1024 || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                using var json = JsonDocument.Parse(File.ReadAllBytes(path));
                var record = json.RootElement;
                if (!Guid.TryParse(record.GetProperty("threadId").GetString(), out var guid)
                    || !record.GetProperty("observedAtUtc").TryGetDateTimeOffset(out var time)) continue;
                var id = guid.ToString();
                var directory = record.GetProperty("cwd").GetString();
                if (directory is null || !Path.IsPathFullyQualified(directory)
                    || time < DateTimeOffset.UtcNow.AddDays(-14) || time > DateTimeOffset.UtcNow.AddMinutes(5)) continue;
                var name = names.GetValueOrDefault(id, $"Session {id[..8]}");
                sessions.TryAdd(id, new SessionInfo(id, name, directory, "", "SessionStart hook", time, time, false));
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException
                or KeyNotFoundException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<Dictionary<string, string>> ReadNamesAsync(
        string path, CancellationToken cancellationToken)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return names;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } key
                    && root.TryGetProperty("thread_name", out var name) && name.ValueKind == JsonValueKind.String
                    && name.GetString() is { } value && !string.IsNullOrWhiteSpace(value))
                    names[key] = value;
            }
            catch (JsonException) { /* Ignore a partial final line. */ }
        }
        return names;
    }
}
