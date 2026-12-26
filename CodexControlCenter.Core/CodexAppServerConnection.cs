using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record AppServerRequest(JsonElement Id, string Method, JsonElement Parameters)
{
    public bool CanDecide => Method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval";
}

public sealed record CodexModel(string Id, string Name, IReadOnlyList<string> Efforts)
{
    public bool SupportsImages { get; init; }
    public string DisplayLabel => SupportsImages ? $"{Name} · Images" : Name;
    public override string ToString() => Name;
}

public sealed partial class CodexAppServerConnection : IAsyncDisposable
{
    internal static string ClientVersion { get; } =
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "unknown";
    internal const string InitialThreadName = "New Vantage session";
    private readonly Process _process;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly ConcurrentDictionary<string, AppServerRequest> _approvals = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly Task _readLoop;
    private readonly Task _stderrDrain;
    private int _nextId;

    private CodexAppServerConnection(Process process)
    {
        _process = process;
        _readLoop = ReadLoopAsync();
        _stderrDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    public event Action<string, JsonElement>? NotificationReceived;
    public event Action<AppServerRequest>? ApprovalRequested;
    public event Action? Disconnected;
    public bool IsConnected => !_readLoop.IsCompleted && !_process.HasExited;

    public static async Task<CodexAppServerConnection> StartAsync(
        CancellationToken cancellationToken = default)
    {
        var executable = CodexAccountUsageReader.FindCodexExecutable()
            ?? throw new FileNotFoundException("Codex CLI was not found.");
        var process = new Process { StartInfo = CreateStartInfo(executable) };
        try { process.Start(); }
        catch { process.Dispose(); throw; }
        var connection = new CodexAppServerConnection(process);
        try
        {
            await connection.RequestAsync("initialize", new
            {
                clientInfo = new { name = "codex-control-center", version = ClientVersion },
                capabilities = new { experimentalApi = true }
            }, cancellationToken);
            await connection.WriteAsync(new { method = "initialized" }, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string executable)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8
        };
        info.ArgumentList.Add("app-server");
        info.ArgumentList.Add("--stdio");
        return info;
    }

    public async Task<string> StartThreadAsync(string directory,
        CancellationToken cancellationToken = default, IReadOnlyList<string>? disabledSkillPaths = null)
    {
        var result = await RequestAsync("thread/start", new
            { cwd = Path.GetFullPath(directory), approvalsReviewer = "user", config = SkillConfiguration(disabledSkillPaths) },
            cancellationToken);
        ReadDisabledPlugins(result);
        return result.GetProperty("thread").GetProperty("id").GetString()
            ?? throw new InvalidDataException("Codex did not return a thread ID.");
    }

    public async Task SaveEmptyThreadAsync(string threadId, CancellationToken cancellationToken = default)
    {
        // Naming the thread makes Codex persist its metadata before the first turn.
        await RequestAsync("thread/name/set", new { threadId, name = InitialThreadName }, cancellationToken);
    }

    public async Task ResumeThreadAsync(string threadId, CancellationToken cancellationToken = default,
        IReadOnlyList<string>? disabledSkillPaths = null)
    {
        var config = SkillConfiguration(disabledSkillPaths);
        var result = await RequestAsync("thread/resume",
            new { threadId, excludeTurns = true, approvalsReviewer = "user", config }, cancellationToken);
        if (result.GetProperty("thread").GetProperty("id").GetString() != threadId)
            throw new InvalidDataException("Codex returned a different thread ID.");
        var loaded = await RequestAsync("thread/loaded/list", new { limit = 100 }, cancellationToken);
        if (!loaded.GetProperty("data").EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == threadId))
            throw new InvalidOperationException("Codex returned a read-only view. The chat may have an active writer in another app.");
        ReadDisabledPlugins(result);
    }

    public async Task<bool> HasRecordedTurnAsync(string threadId, CancellationToken token)
    {
        var result = await RequestAsync("thread/read", new { threadId, includeTurns = true }, token);
        return result.GetProperty("thread").GetProperty("turns").GetArrayLength() > 0;
    }

    private static object? SkillConfiguration(IReadOnlyList<string>? paths) => paths is { Count: > 0 }
        ? new { skills = new { config = paths.Select(path => new { path, enabled = false }).ToArray() } } : null;

    public async Task<string> ForkThreadAsync(string sourceThreadId, CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("thread/fork",
            new { threadId = sourceThreadId, excludeTurns = true, approvalsReviewer = "user" }, cancellationToken);
        ReadDisabledPlugins(result);
        var id = result.GetProperty("thread").GetProperty("id").GetString();
        if (string.IsNullOrWhiteSpace(id) || id == sourceThreadId)
            throw new InvalidDataException("Codex did not return a distinct fork ID.");
        return id;
    }

    public async Task<string> StartTurnAsync(string threadId, string prompt, string? model = null, string? effort = null,
        CancellationToken cancellationToken = default, string? workingDirectory = null, string? access = null,
        IReadOnlyList<SessionResource>? resources = null, IReadOnlyList<string>? disabledPluginIds = null,
        IReadOnlyList<string>? imagePaths = null)
    {
        var sandboxType = access switch
        {
            "Project access" => "workspaceWrite",
            "Read only" => "readOnly",
            "Full access" => "dangerFullAccess",
            _ => null
        };
        var sandbox = sandboxType is null ? null : new Dictionary<string, object> { ["type"] = sandboxType };
        if (sandboxType == "workspaceWrite" && workingDirectory is not null)
            sandbox!["writableRoots"] = new[] { workingDirectory };
        var result = await RequestAsync("turn/start", new
        {
            threadId,
            input = BuildTurnInput(prompt, resources, imagePaths),
            model,
            effort,
            cwd = workingDirectory,
            sandboxPolicy = sandbox,
            disabledPluginIds,
            approvalPolicy = sandboxType is "readOnly" or "workspaceWrite" ? "on-request"
                : sandboxType == "dangerFullAccess" ? "never" : null,
            clientUserMessageId = Guid.NewGuid().ToString("N")
        }, cancellationToken);
        if (disabledPluginIds is not null) DisabledPluginIds = disabledPluginIds.ToArray();
        return result.GetProperty("turn").GetProperty("id").GetString()
            ?? throw new InvalidDataException("Codex did not return a turn ID.");
    }

    public Task<JsonElement> SteerAsync(string threadId, string turnId, string prompt) =>
        RequestAsync("turn/steer", new
        {
            threadId,
            expectedTurnId = turnId,
            input = new[] { new { type = "text", text = prompt, textElements = Array.Empty<object>() } },
            clientUserMessageId = Guid.NewGuid().ToString("N")
        }, CancellationToken.None);

    public async Task<IReadOnlyList<CodexModel>> ListModelsAsync(CancellationToken token = default)
    {
        var result = await RequestAsync("model/list", new { limit = 100 }, token);
        return ParseModels(result);
    }

    internal static IReadOnlyList<CodexModel> ParseModels(JsonElement result)
    {
        var models = new List<CodexModel>();
        foreach (var item in result.GetProperty("data").EnumerateArray())
        {
            if (item.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True) continue;
            var id = item.GetProperty("model").GetString();
            if (string.IsNullOrWhiteSpace(id)) continue;
            var name = item.GetProperty("displayName").GetString() ?? id;
            var efforts = item.GetProperty("supportedReasoningEfforts").EnumerateArray()
                .Select(x => x.GetProperty("reasoningEffort").GetString())
                .OfType<string>()
                .ToArray();
            var supportsImages = item.TryGetProperty("inputModalities", out var modalities) &&
                modalities.ValueKind == JsonValueKind.Array && modalities.EnumerateArray()
                    .Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == "image");
            models.Add(new CodexModel(id, name, efforts) { SupportsImages = supportsImages });
        }
        return models;
    }

    public Task<JsonElement> InterruptAsync(string threadId, string turnId,
        CancellationToken cancellationToken = default) =>
        RequestAsync("turn/interrupt", new { threadId, turnId }, cancellationToken);

    public bool HasPendingRequests => !_approvals.IsEmpty;

    public bool IsApprovalPending(AppServerRequest request) =>
        _approvals.TryGetValue(RequestKey(request.Id), out var pending) && ReferenceEquals(pending, request);

    public async Task RespondApprovalAsync(AppServerRequest request, bool approved,
        CancellationToken cancellationToken = default)
    {
        if (!request.CanDecide || !_approvals.TryRemove(
                new KeyValuePair<string, AppServerRequest>(RequestKey(request.Id), request)))
            throw new InvalidOperationException("This approval request is no longer pending.");
        await WriteAsync(new { id = request.Id, result = new { decision = approved ? "accept" : "decline" } },
            cancellationToken);
    }

    public async Task RespondUserInputAsync(AppServerRequest request,
        IReadOnlyDictionary<string, string> answers, CancellationToken cancellationToken = default)
    {
        if (!UserInputRequest.TryParse(request, out var parsed) || parsed is null)
            throw new InvalidOperationException("This question request is unsupported.");
        var result = parsed.Response(answers);
        if (!_approvals.TryRemove(new KeyValuePair<string, AppServerRequest>(RequestKey(request.Id), request)))
            throw new InvalidOperationException("This question request is no longer pending.");
        await WriteAsync(new { id = request.Id, result }, cancellationToken);
    }

    public async Task RejectUnsupportedRequestAsync(AppServerRequest request)
    {
        if (request.CanDecide || !_approvals.TryRemove(
                new KeyValuePair<string, AppServerRequest>(RequestKey(request.Id), request))) return;
        await WriteAsync(new
        {
            id = request.Id,
            error = new { code = -32601, message = "This client does not support this request." }
        }, CancellationToken.None);
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters,
        CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion)) throw new InvalidOperationException("Duplicate request ID.");
        try
        {
            await WriteAsync(new { id, method, @params = parameters }, cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            return await completion.Task.WaitAsync(timeout.Token);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task WriteAsync(object message, CancellationToken cancellationToken)
    {
        await _writer.WaitAsync(cancellationToken);
        try
        {
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message));
            await _process.StandardInput.FlushAsync(cancellationToken);
        }
        finally { _writer.Release(); }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            string? line;
            while ((line = await _process.StandardOutput.ReadLineAsync()) is not null)
            {
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }
                using (document)
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (root.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String)
                    {
                        var name = method.GetString()!;
                        var parameters = root.TryGetProperty("params", out var p) ? p.Clone() : default;
                        if (root.TryGetProperty("id", out var requestId))
                        {
                            if (requestId.ValueKind is not (JsonValueKind.Number or JsonValueKind.String)) continue;
                            var request = new AppServerRequest(requestId.Clone(), name, parameters);
                            if (_approvals.TryAdd(RequestKey(request.Id), request)) ApprovalRequested?.Invoke(request);
                        }
                        else
                        {
                            if (name == "serverRequest/resolved" && parameters.ValueKind == JsonValueKind.Object
                                && parameters.TryGetProperty("requestId", out var resolved))
                                _approvals.TryRemove(RequestKey(resolved), out _);
                            NotificationReceived?.Invoke(name, parameters);
                        }
                        continue;
                    }
                    if (root.TryGetProperty("id", out var idValue)
                        && idValue.ValueKind == JsonValueKind.Number
                        && idValue.TryGetInt32(out var id) && _pending.TryGetValue(id, out var completion))
                    {
                        if (root.TryGetProperty("error", out var error))
                            completion.TrySetException(new AppServerRpcException(
                                error.TryGetProperty("message", out var message) ? message.GetString() : null));
                        else if (root.TryGetProperty("result", out var result))
                            completion.TrySetResult(result.Clone());
                    }
                }
            }
        }
        catch (Exception ex)
        {
            foreach (var completion in _pending.Values) completion.TrySetException(ex);
        }
        finally
        {
            _approvals.Clear();
            foreach (var completion in _pending.Values)
                completion.TrySetException(new IOException("Codex app-server disconnected."));
            Disconnected?.Invoke();
        }
    }

    private static string RequestKey(JsonElement id) => id.ValueKind == JsonValueKind.String
        ? "string:" + id.GetString()
        : id.GetRawText();

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        try { await _readLoop; } catch { }
        try { await _stderrDrain; } catch { }
        _writer.Dispose();
        _process.Dispose();
    }
}

public sealed class AppServerRpcException(string? message)
    : InvalidOperationException(message ?? "Codex app-server request failed.");
