using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record CodeFileList(IReadOnlyList<string> Files, bool Truncated, string? Error);
public sealed record CodeMatch(string Path, int Line, int Column, string Text);
public sealed record CodeSearchResult(IReadOnlyList<CodeMatch> Matches, bool Truncated, string? Error);

public sealed class ProjectCodeSearch
{
    public static string? FindRipgrep()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(dir)) continue;
            var candidate = Path.Combine(dir, OperatingSystem.IsWindows() ? "rg.exe" : "rg");
            if (File.Exists(candidate)) return candidate;
        }
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var codexBin = Path.Combine(local, "OpenAI", "Codex", "bin");
            if (Directory.Exists(codexBin))
            {
                try
                {
                    return Directory.EnumerateDirectories(codexBin)
                        .Where(dir => Path.GetFileName(dir) is { Length: 16 } name && name.All(Uri.IsHexDigit))
                        .OrderByDescending(Directory.GetLastWriteTimeUtc)
                        .Select(dir => Path.Combine(dir, "rg.exe")).FirstOrDefault(File.Exists);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return null;
    }

    public async Task<CodeFileList> ListFilesAsync(string root, CancellationToken ct = default)
    {
        var result = await RunAsync(root, ["--files", "--null", "--no-config"], ct);
        var files = result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return new(files.Take(10000).ToArray(), result.Truncated || files.Length > 10000, result.Error);
    }

    public async Task<CodeSearchResult> SearchAsync(string root, string query, bool regex = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return new([], false, "Enter a search query.");
        var args = new List<string> { "--json", "--line-number", "--no-config", "--color", "never", "--max-columns", "2000" };
        if (!regex) args.Add("--fixed-strings");
        args.Add("--");
        args.Add(query);
        args.Add(".");
        var result = await RunAsync(root, args, ct);
        var matches = new List<CodeMatch>();
        foreach (var line in result.Output.Split('\n'))
        {
            if (line.Length == 0) continue;
            try
            {
                using var json = JsonDocument.Parse(line);
                var item = json.RootElement;
                if (item.GetProperty("type").GetString() != "match") continue;
                var data = item.GetProperty("data");
                var path = data.GetProperty("path").GetProperty("text").GetString()!;
                if (path.StartsWith("./") || path.StartsWith(".\\")) path = path[2..];
                var text = data.GetProperty("lines").GetProperty("text").GetString() ?? "";
                var number = data.GetProperty("line_number").GetInt32();
                foreach (var sub in data.GetProperty("submatches").EnumerateArray())
                {
                    var offset = sub.GetProperty("start").GetInt32();
                    var bytes = Encoding.UTF8.GetBytes(text);
                    var column = Encoding.UTF8.GetString(bytes, 0, Math.Clamp(offset, 0, bytes.Length)).Length + 1;
                    matches.Add(new(path, number, column, text.TrimEnd('\r', '\n')));
                    if (matches.Count == 1000) return new(matches, true, result.Error);
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                if (!result.Truncated) return new(matches, false, "Unexpected ripgrep output.");
            }
        }
        return new(matches, result.Truncated, result.Error);
    }

    private sealed record ProcessOutput(string OutputText, bool Truncated, string? Error)
    {
        public string Output => OutputText;
    }

    private static async Task<ProcessOutput> RunAsync(string root, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (!Directory.Exists(root)) return new("", false, "Project directory is unavailable.");
        var executable = FindRipgrep();
        if (executable == null) return new("", false, "ripgrep (rg) was not found on PATH.");
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable)
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            }
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        try { process.Start(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        { return new("", false, ex.Message); }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var output = ReadBoundedAsync(process.StandardOutput, 2_000_000, deadline.Token);
        var error = ReadBoundedAsync(process.StandardError, 8192, deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            var stdout = await output;
            var stderr = await error;
            return new(stdout.Text, stdout.Truncated, process.ExitCode > 1 ? stderr.Text.Trim() : null);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            try { await Task.WhenAll(output, error); } catch (OperationCanceledException) { }
            ct.ThrowIfCancellationRequested();
            return new("", true, "Search timed out.");
        }
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(StreamReader reader, int limit, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            var take = Math.Min(count, limit - text.Length);
            if (take > 0) text.Append(buffer, 0, take);
            if (take < count) truncated = true;
        }
        return (text.ToString(), truncated);
    }
}


