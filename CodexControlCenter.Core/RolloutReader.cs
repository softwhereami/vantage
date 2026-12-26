using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ZstdSharp;

namespace CodexControlCenter.Core;

public sealed class RolloutReader
{
    private const int TitleScanRecords = 48;
    private const int TitleScanCharacters = 256 * 1024;
    private const int TitleLength = 96;

    internal static string UnnamedSessionTitle(string id) => $"Session {id[..Math.Min(id.Length, 8)]}";

    public async IAsyncEnumerable<(string Line, long EndOffset)> ReadJsonlFromOffsetAsync(
        string path, long offset,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        file.Seek(Math.Min(Math.Max(0, offset), file.Length), SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        using var pending = new MemoryStream();
        long position = file.Position;
        int read;
        while ((read = await file.ReadAsync(buffer, cancellationToken)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                position++;
                if (buffer[i] == (byte)'\n')
                {
                    var line = Encoding.UTF8.GetString(pending.GetBuffer().AsSpan(0, (int)pending.Length))
                        .TrimEnd('\r');
                    pending.SetLength(0);
                    yield return (line, position);
                }
                else pending.WriteByte(buffer[i]);
            }
        }
        // A live final record may be half-written. It is retried from the last complete offset.
    }

    public async IAsyncEnumerable<string> ReadLinesAsync(
        string path,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        Stream source = path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
            ? new DecompressionStream(file)
            : file;
        using var decompressor = source == file ? null : source;
        using var reader = new StreamReader(source, new UTF8Encoding(false), true, 64 * 1024, leaveOpen: true);

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(line))
                yield return line;
        }
    }

    public async Task<SessionInfo?> ReadMetadataAsync(
        string path,
        string? name,
        CancellationToken cancellationToken = default)
    {
        await using var records = ReadLinesAsync(path, cancellationToken).GetAsyncEnumerator();
        if (!await records.MoveNextAsync()) return null;
        using var doc = JsonDocument.Parse(records.Current);
        var root = doc.RootElement;
        if (GetString(root, "type") != "session_meta") return null;
        var payload = GetProperty(root, "payload");
        var id = GetString(payload, "id") ?? GetString(payload, "session_id");
        if (string.IsNullOrWhiteSpace(id)) return null;

        var source = GetProperty(payload, "source");
        var subagent = GetProperty(source, "subagent", "subAgent");
        var spawn = GetProperty(subagent, "thread_spawn", "threadSpawn");
        var parent = GetString(spawn, "parent_thread_id", "parentThreadId")
            ?? GetString(payload, "parent_thread_id", "parentThreadId");
        if (string.Equals(parent, id, StringComparison.OrdinalIgnoreCase)) parent = null;
        var nickname = GetString(payload, "agent_nickname", "agentNickname")
            ?? GetString(spawn, "agent_nickname", "agentNickname");
        var role = GetString(payload, "agent_role", "agentRole")
            ?? GetString(spawn, "agent_role", "agentRole");
        var agentPath = GetString(payload, "agent_path", "agentPath")
            ?? GetString(spawn, "agent_path", "agentPath");
        var sourceName = GetString(payload, "thread_source", "threadSource") ?? GetString(payload, "source");
        var isSubagent = parent is not null || subagent.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || string.Equals(sourceName, "subagent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(sourceName, "sub_agent", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(name))
        {
            var shortId = id[..Math.Min(id.Length, 8)];
            if (isSubagent)
                name = nickname ?? agentPath?.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? $"Agent {shortId}";
            else
            {
                name = UnnamedSessionTitle(id);
                try { name = await ReadFirstUserTitleAsync(records) ?? name; }
                catch (Exception ex) when (ex is IOException or InvalidDataException) { /* Metadata is still available. */ }
            }
        }

        var file = new FileInfo(path);
        var created = ParseTime(GetString(root, "timestamp"))
            ?? new DateTimeOffset(file.CreationTimeUtc, TimeSpan.Zero);
        return new SessionInfo(id, name, GetString(payload, "cwd") ?? "", path,
            GetString(payload, "cli_version", "cliVersion") ?? "Unknown", created,
            new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero),
            path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase), parent, nickname, role, agentPath, isSubagent);
    }

    private static async Task<string?> ReadFirstUserTitleAsync(IAsyncEnumerator<string> records)
    {
        var remainingCharacters = TitleScanCharacters;
        for (var index = 0; index < TitleScanRecords && await records.MoveNextAsync(); index++)
        {
            var line = records.Current;
            remainingCharacters -= line.Length;
            if (remainingCharacters < 0) break;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var payload = GetProperty(root, "payload");
                var type = GetString(root, "type");
                if (type == "event_msg" && GetString(payload, "type") == "user_message")
                {
                    if (TitleFromUserText(GetString(payload, "message"), hasProvenance: false) is { } title) return title;
                }
                else if (type == "response_item" && GetString(payload, "type") == "message"
                    && GetString(payload, "role") == "user" && GetProperty(payload, "content") is { ValueKind: JsonValueKind.Array } content)
                {
                    var metadata = GetProperty(payload, "internal_chat_message_metadata_passthrough");
                    var kinds = GetProperty(metadata, "content_item_kinds");
                    for (var item = 0; item < content.GetArrayLength(); item++)
                    {
                        var hasProvenance = kinds.ValueKind == JsonValueKind.Array;
                        if (hasProvenance && (item >= kinds.GetArrayLength() || kinds[item].ValueKind != JsonValueKind.String
                            || kinds[item].GetString() != "user.text")) continue;
                        if (GetString(content[item], "type") is not ("input_text" or "text")) continue;
                        if (TitleFromUserText(GetString(content[item], "text"), hasProvenance) is { } title) return title;
                    }
                }
            }
            catch (JsonException) { /* A partial record has no title. */ }
        }
        return null;
    }

    private static string? TitleFromUserText(string? text, bool hasProvenance)
    {
        if (text is null) return null;
        var value = text.AsSpan().TrimStart();
        if (!hasProvenance && (value.StartsWith("<", StringComparison.Ordinal)
            || value.StartsWith("# AGENTS.md", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("# Developer instructions", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("# System instructions", StringComparison.OrdinalIgnoreCase))) return null;
        var newline = value.IndexOfAny('\r', '\n');
        if (newline >= 0) value = value[..newline];
        value = value.Trim();
        if (value.IsEmpty) return null;
        var length = Math.Min(value.Length, TitleLength);
        if (char.IsHighSurrogate(value[length - 1])) length--;
        var title = ActivityText.Clean(value[..length].ToString(), TitleLength);
        title = string.Concat(title.Where(character => !char.IsControl(character))).Trim();
        if (title.Length == 0) return null;
        return length < value.Length ? title + "…" : title;
    }

    private static string? GetString(JsonElement element, string property, string? alternate = null)
    {
        var value = GetProperty(element, property);
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
            return text;
        return alternate is null ? null : GetString(element, alternate);
    }

    private static JsonElement GetProperty(JsonElement element, string property, string? alternate = null)
    {
        if (element.ValueKind != JsonValueKind.Object) return default;
        if (element.TryGetProperty(property, out var value)) return value;
        return alternate is not null && element.TryGetProperty(alternate, out value) ? value : default;
    }

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;
}
