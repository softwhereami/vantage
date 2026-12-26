using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexControlCenter.Core;

public enum ExportFormat { Markdown, Json, Html, Zip }

public static class SessionExporter
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly Regex Credentials = new(@"(?i)(https?://)[^\s/@]+(?::[^\s/@]*)?@", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Bearer = new(@"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]+", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Tokens = new(@"\b(?:sk-(?:proj-|svcacct-)?[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[baprs]-[A-Za-z0-9-]{16,}|AKIA[A-Z0-9]{16})\b", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Assignment = new(@"(?i)(\b(?:api[_ -]?key|access[_ -]?token|refresh[_ -]?token|auth[_ -]?token|password|passwd|secret|client[_ -]?secret|authorization)\b[\x22']?\s*[:=]\s*)(?:\x22[^\x22]*\x22|'[^']*'|[^\s,;}]+)", RegexOptions.CultureInvariant, RegexTimeout);

    // Best-effort redaction covers common credentials. Review exports before sharing.
    public static string Redact(string value)
    {
        try
        {
            value = Credentials.Replace(value, "$1[REDACTED]@");
            value = Bearer.Replace(value, "Bearer [REDACTED]");
            value = Tokens.Replace(value, "[REDACTED]");
            return Assignment.Replace(value, "$1[REDACTED]");
        }
        catch (RegexMatchTimeoutException) { return "[REDACTED]"; }
    }

    public static string Preview(IReadOnlyList<ActivityEvent> events, bool redact = true, int maxCharacters = 4000)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCharacters);
        var result = new StringBuilder();
        foreach (var item in events)
        {
            var line = $"{item.Timestamp:O} {item.Title}\n{item.Detail}\n\n";
            if (redact) line = Redact(line);
            result.Append(line.AsSpan(0, Math.Min(line.Length, maxCharacters - result.Length)));
            if (result.Length == maxCharacters) break;
        }
        return result.ToString();
    }

    public static Task ExportAsync(Stream destination, ExportFormat format,
        IAsyncEnumerable<ActivityEvent> events, UsageSnapshot? usage = null, bool redact = true,
        CancellationToken cancellationToken = default)
    {
        if (format == ExportFormat.Zip) throw new ArgumentException("ZIP requires a replayable event factory.", nameof(format));
        return WriteAsync(destination, format, events, usage, redact, cancellationToken);
    }

    public static async Task ExportAsync(Stream destination, ExportFormat format,
        Func<CancellationToken, IAsyncEnumerable<ActivityEvent>> events, UsageSnapshot? usage = null, bool redact = true,
        CancellationToken cancellationToken = default)
    {
        if (format == ExportFormat.Zip)
        {
            using var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var (name, kind) in new[] { ("session.md", ExportFormat.Markdown), ("session.json", ExportFormat.Json), ("session.html", ExportFormat.Html) })
            {
                await using var entry = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
                await WriteAsync(entry, kind, events(cancellationToken), usage, redact, cancellationToken);
            }
            return;
        }
        await WriteAsync(destination, format, events(cancellationToken), usage, redact, cancellationToken);
    }

    private static async Task WriteAsync(Stream stream, ExportFormat format, IAsyncEnumerable<ActivityEvent> events,
        UsageSnapshot? usage, bool redact, CancellationToken ct)
    {
        string Clean(string value) => redact ? Redact(value) : value;
        if (format == ExportFormat.Json)
        {
            using var json = new Utf8JsonWriter(stream);
            json.WriteStartObject();
            json.WritePropertyName("events");
            json.WriteStartArray();
            await foreach (var item in events.WithCancellation(ct))
            {
                ct.ThrowIfCancellationRequested();
                JsonSerializer.Serialize(json, item with
                {
                    Id = Clean(item.Id), SessionId = Clean(item.SessionId), Kind = Clean(item.Kind),
                    Title = Clean(item.Title), Detail = Clean(item.Detail), Source = Clean(item.Source),
                    TurnId = item.TurnId is null ? null : Clean(item.TurnId)
                });
                if (json.BytesPending > 65536) await json.FlushAsync(ct);
            }
            json.WriteEndArray();
            json.WritePropertyName("usage");
            JsonSerializer.Serialize(json, usage is null ? null : usage with { SessionId = Clean(usage.SessionId), Source = Clean(usage.Source) });
            json.WriteEndObject();
            await json.FlushAsync(ct);
            return;
        }
        if (format is not (ExportFormat.Markdown or ExportFormat.Html)) throw new ArgumentOutOfRangeException(nameof(format));
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        if (format == ExportFormat.Html)
            await writer.WriteAsync("<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>Vantage · Session export</title><style>body{font:16px system-ui;max-width:900px;margin:2em auto;padding:0 1em}pre{white-space:pre-wrap;overflow-wrap:anywhere}article{border-top:1px solid #aaa;padding:1em 0}input{width:100%;padding:.6em}</style><h1>Vantage · Session export</h1><input id=\"search\" aria-label=\"Search events\" placeholder=\"Search events\"><main>");
        else await writer.WriteLineAsync("# Vantage · Session export\n");
        if (usage is not null)
        {
            var summary = JsonSerializer.Serialize(usage with { SessionId = Clean(usage.SessionId), Source = Clean(usage.Source) });
            await writer.WriteLineAsync(format == ExportFormat.Html ? $"<p>{WebUtility.HtmlEncode(summary)}</p>" : $"Usage: {summary}\n");
        }
        await foreach (var item in events.WithCancellation(ct))
        {
            ct.ThrowIfCancellationRequested();
            var heading = Clean($"{item.Timestamp:O} · {item.Kind} · {item.Title}");
            var detail = Clean(item.Detail);
            if (format == ExportFormat.Html)
                await writer.WriteLineAsync($"<article><h2>{WebUtility.HtmlEncode(heading)}</h2><pre>{WebUtility.HtmlEncode(detail)}</pre></article>");
            else
            {
                // Fence length exceeds any run in the content.
                var fence = new string('`', Math.Max(3, LongestBacktickRun(detail) + 1));
                await writer.WriteLineAsync($"## {heading.Replace("\n", " ").Replace("\r", " ")}\n\n{fence}\n{detail}\n{fence}\n");
            }
        }
        if (format == ExportFormat.Html)
            await writer.WriteAsync("</main><script>document.getElementById('search').addEventListener('input',function(){const q=this.value.toLowerCase();document.querySelectorAll('article').forEach(a=>a.hidden=!a.textContent.toLowerCase().includes(q))})</script></html>");
        await writer.FlushAsync(ct);
    }

    private static int LongestBacktickRun(string text)
    {
        int longest = 0, run = 0;
        foreach (var c in text)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return longest;
    }
}
