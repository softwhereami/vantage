using System.Diagnostics;
using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record AccountUsageSnapshot(
    RateWindow? FiveHour, RateWindow? Weekly, string? Plan,
    DateTimeOffset ObservedAt, string Source);

public sealed class CodexAccountUsageReader
{
    public async Task<AccountUsageSnapshot> ReadAsync(CancellationToken cancellationToken = default)
    {
        var executable = FindCodexExecutable()
            ?? throw new FileNotFoundException("Codex CLI was not found.");
        using var process = new Process { StartInfo = CodexAppServerConnection.CreateStartInfo(executable) };
        process.Start();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        // Stderr is drained but never surfaced because it may contain private local paths.
        var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await SendAsync(process, 1, "initialize", new
            {
                clientInfo = new { name = "codex-control-center", version = CodexAppServerConnection.ClientVersion }
            });
            await ReceiveAsync(process, 1, deadline.Token);
            await process.StandardInput.WriteLineAsync("{\"method\":\"initialized\"}");
            await SendAsync(process, 2, "account/rateLimits/read",
                new { excludeResetCreditDetails = true });
            using var response = await ReceiveAsync(process, 2, deadline.Token);
            if (!response.RootElement.TryGetProperty("result", out var result))
                throw new InvalidDataException("Codex did not return account limits.");
            return Parse(result, DateTimeOffset.UtcNow);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            try { await stderr; } catch (OperationCanceledException) { }
        }
    }

    public static AccountUsageSnapshot Parse(JsonElement result, DateTimeOffset observedAt)
    {
        var limits = result.GetProperty("rateLimits");
        if (result.TryGetProperty("rateLimitsByLimitId", out var byId)
            && byId.ValueKind == JsonValueKind.Object
            && byId.TryGetProperty("codex", out var codex)) limits = codex;
        var primary = ParseWindow(limits, "primary");
        var secondary = ParseWindow(limits, "secondary");
        var windows = new[] { primary, secondary };
        return new AccountUsageSnapshot(
            windows.FirstOrDefault(x => x?.WindowMinutes == 300),
            windows.FirstOrDefault(x => x?.WindowMinutes == 10080),
            limits.TryGetProperty("planType", out var plan) && plan.ValueKind == JsonValueKind.String
                ? plan.GetString() : null,
            observedAt, "Codex app-server account limits");
    }

    private static RateWindow? ParseWindow(JsonElement limits, string property)
    {
        if (!limits.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("usedPercent", out var percent)) return null;
        var minutes = value.TryGetProperty("windowDurationMins", out var duration)
            && duration.ValueKind == JsonValueKind.Number && duration.TryGetInt32(out var m) ? m : (int?)null;
        var reset = value.TryGetProperty("resetsAt", out var resetValue)
            && resetValue.ValueKind == JsonValueKind.Number && resetValue.TryGetInt64(out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null;
        return new RateWindow(percent.GetDouble(), minutes, reset);
    }

    private static async Task SendAsync(Process process, int id, string method, object parameters)
    {
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
        {
            id, method, @params = parameters
        }));
        await process.StandardInput.FlushAsync();
    }

    private static async Task<JsonDocument> ReceiveAsync(Process process, int expectedId,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync(cancellationToken)
                ?? throw new IOException("Codex app-server exited before replying.");
            JsonDocument message;
            try { message = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            var root = message.RootElement;
            if (!root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
                || id.GetInt32() != expectedId)
            {
                message.Dispose();
                continue;
            }
            if (root.TryGetProperty("error", out var error))
            {
                var text = error.TryGetProperty("message", out var value) ? value.GetString() : "Unknown error";
                message.Dispose();
                throw new InvalidOperationException($"Codex app-server: {text}");
            }
            return message;
        }
    }

    public static string? FindCodexExecutable()
    {
        foreach (var process in Process.GetProcessesByName("codex"))
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (path is not null && path.Contains("\\OpenAI\\Codex\\bin\\", StringComparison.OrdinalIgnoreCase)
                    && !path.Contains("\\Programs\\", StringComparison.OrdinalIgnoreCase)) return path;
            }
            catch (Exception) { /* The process may have exited or be inaccessible. */ }
            finally { process.Dispose(); }
        }
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "OpenAI", "Codex", "bin", "codex.exe");
        return File.Exists(installed) ? installed : null;
    }
}
