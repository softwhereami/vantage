using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    private sealed record ChatContinuation(string[] Segments, string? PendingBrief);
    private sealed record StoredChain(string[] Segments,string? PendingBrief = null,byte[]? ProtectedBrief = null);
    private readonly Dictionary<string, ChatContinuation> _continuations;
    private bool _continuationsReadFailed;
    private string ContinuationsPath => Path.Combine(Path.GetDirectoryName(ResumePath)!, "chat-continuations.json");
    private static byte[] BriefPurpose(string id,string thread) =>
        Encoding.UTF8.GetBytes($"Vantage handoff · {CodexPaths.ProfileName} · {id} · {thread}");
    internal Func<string, string, string?>? ReviewRollover { get; set; }
    public bool AutoContinueLongChats { get; set; }

    private string ActivePhysicalThread(string chat) =>
        _continuations.GetValueOrDefault(chat)?.Segments.LastOrDefault() ?? chat;

    private bool IsLinkedSegment(string thread) => _continuations.Values.Any(link => link.Segments.Contains(thread));

    private bool IsInChat(string? chat, string thread) => chat is not null &&
        (chat == thread || _continuations.GetValueOrDefault(chat)?.Segments.Contains(thread) == true);

    public bool IsThreadInSelectedChat(string thread) => IsInChat(SelectedSession?.Id, thread);

    private IReadOnlyList<string> PhysicalThreads(string chat) =>
        _continuations.TryGetValue(chat, out var chain) ? [chat, .. chain.Segments] : [chat];

    private string PendingHandoffText(string chat) => _continuations.GetValueOrDefault(chat)?.PendingBrief ?? "";

    private async Task<SessionControl?> PrepareContinuationAsync(SessionControl current, string? directory)
    {
        if (!AutoContinueLongChats || directory is null || PendingHandoffText(current.ChatId).Length > 0) return null;
        var usage = RecordedUsage?.SessionId == current.ThreadId ? RecordedUsage :
            await _store.UsageAsync(current.ThreadId, _lifetime.Token);
        if (usage is not { ContextWindowTokens: > 0 and var limit, LastContextTokens: { } used } || (double)used / limit < .85)
            return null;
        var chain = _continuations.GetValueOrDefault(current.ChatId) ?? new ChatContinuation([], null);
        if (_continuationsReadFailed) throw new IOException("Saved thread links are unreadable. Handoff paused to preserve the original file.");
        if (chain.Segments.Length >= 48) return null;
        var carry = ResumeFor(current.ChatId);
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(carry.CarryNotes)) lines.Add(carry.CarryNotes);
        if (carry.CarryFiles && carry.File is { } file && Path.IsPathFullyQualified(file))
        {
            var relative = Path.GetRelativePath(directory, file);
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar))
                lines.Add($"Last editor location: {relative}:{carry.Line}");
        }
        if (carry.CarryRecent)
        {
            var recent = await _store.RecentMessagesAsync([current.ThreadId], 2, _lifetime.Token);
            foreach (var item in recent)
                lines.Add($"{item.Title}: {item.Detail[..Math.Min(item.Detail.Length, 320)]}");
        }
        var brief = lines.Count == 0 ? "Continuing this chat.\n\n" :
            "Selected carry-over from the previous thread:\n" + string.Join("\n", lines) + "\n\nCurrent request:\n";
        brief = ReviewRollover?.Invoke(current.ChatId, brief);
        if (string.IsNullOrWhiteSpace(brief)) throw new OperationCanceledException("Thread handoff cancelled. Your draft is unchanged.");
        if (SelectedSession?.Id != current.ChatId || ProjectDirectory != directory ||
            !Registered(current) || current.AccountRevision != _accountRevision || MonitorOnly)
            throw new OperationCanceledException("Connection changed during review.");
        var accountRevision = _accountRevision;
        CodexAppServerConnection? candidate = await CodexAppServerConnection.StartAsync(_lifetime.Token);
        try
        {
            var id = await candidate.StartThreadAsync(directory, _lifetime.Token, current.BlockedSkills.ToArray());
            if (!Guid.TryParse(id,out _) || id == current.ThreadId || IsLinkedSegment(id) ||
                Sessions.Any(chat => chat.Id == id) || _connections.ContainsKey(id) || _continuations.ContainsKey(id))
                throw new InvalidDataException("Codex did not create a distinct thread.");
            if (!Registered(current) || current.AccountRevision != _accountRevision || MonitorOnly ||
                SelectedSession?.Id != current.ChatId || ProjectDirectory != directory)
                throw new OperationCanceledException("The recipient or project changed during the handoff.");
            SaveContinuation(current.ChatId, new([.. chain.Segments, id], brief));
            var next = new SessionControl(current.Summary, id, candidate, current.BlockedSkills, accountRevision)
            {
                Ready = true, Sending = true, Status = "Connected"
            };
            Register(next);
            candidate = null;
            return next;
        }
        finally { if (candidate is not null) await DisposeControlAsync(candidate); }
    }

    private async Task RollBackContinuationAsync(SessionControl previous, SessionControl next)
    {
        var chain = _continuations[previous.ChatId];
        SaveContinuation(previous.ChatId, new(chain.Segments[..^1], null));
        _connections[previous.ChatId] = previous;
        next.Sending = false;
        await DisposeControlAsync(next.Connection);
    }

    private static bool MissingContinuation(AppServerRpcException error) =>
        error.Message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
        error.Message.Contains("no rollout", StringComparison.OrdinalIgnoreCase);

    private void MarkHandoffSent(string chat)
    {
        if (!_continuations.TryGetValue(chat, out var chain) || chain.PendingBrief is null) return;
        try { SaveContinuation(chat, chain with { PendingBrief = null }); }
        catch (IOException) { _continuations[chat] = chain with { PendingBrief = null }; }
        catch (UnauthorizedAccessException) { _continuations[chat] = chain with { PendingBrief = null }; }
    }

    private static StoredChain ForStorage(string chat,ChatContinuation value)
    {
        if (value.PendingBrief is null) return new(value.Segments);
        if (value.Segments.Length == 0) throw new IOException("Missing handoff target.");
        var bytes = Encoding.UTF8.GetBytes(value.PendingBrief);
        try
        {
            return new(value.Segments,null,ProtectedData.Protect(bytes,BriefPurpose(chat,value.Segments[^1]),DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException error) { throw new IOException("Unable to protect the handoff.",error); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void CheckLinks(Dictionary<string,StoredChain> chains)
    {
        var seen = new HashSet<string>(chains.Keys,StringComparer.OrdinalIgnoreCase);
        if (seen.Count != chains.Count) throw new IOException("Duplicate chat identity.");
        foreach (var chain in chains.Values)
        {
            if (chain?.Segments is not { Length: <= 48 } ||
                chain.Segments.Any(id => !Guid.TryParse(id,out _) || !seen.Add(id)) ||
                (chain.PendingBrief != null && chain.ProtectedBrief != null) ||
                (chain.Segments.Length == 0 && (chain.PendingBrief != null || chain.ProtectedBrief != null)))
                throw new IOException("Invalid or conflicting thread links.");
        }
    }

    private void SaveContinuation(string chat, ChatContinuation chain)
    {
        if (_continuationsReadFailed) throw new IOException("Saved thread links are unreadable. Original file preserved.");
        var snapshot = new Dictionary<string, ChatContinuation>(_continuations) { [chat] = chain };
        var stored = snapshot.ToDictionary(pair => pair.Key,pair => ForStorage(pair.Key,pair.Value));
        CheckLinks(stored);
        var data = JsonSerializer.SerializeToUtf8Bytes(stored);
        if (data.Length >= 2 * 1024 * 1024) throw new IOException("Saved thread links are full.");
        Directory.CreateDirectory(Path.GetDirectoryName(ContinuationsPath)!);
        File.WriteAllBytes(ContinuationsPath + ".tmp",data);
        File.Move(ContinuationsPath + ".tmp", ContinuationsPath, overwrite: true);
        _continuations[chat] = chain;
    }

    private Dictionary<string, ChatContinuation> ReadContinuations()
    {
        try
        {
            if (!File.Exists(ContinuationsPath)) return [];
            if (new FileInfo(ContinuationsPath).Length >= 2 * 1024 * 1024) throw new IOException();
            var stored = JsonSerializer.Deserialize<Dictionary<string,StoredChain>>(File.ReadAllBytes(ContinuationsPath))
                ?? throw new IOException();
            CheckLinks(stored);
            var result = new Dictionary<string, ChatContinuation>();
            foreach (var (chat,chain) in stored)
            {
                string? brief = chain.PendingBrief;
                if (chain.ProtectedBrief is { } encrypted)
                {
                    var bytes = ProtectedData.Unprotect(encrypted,BriefPurpose(chat,chain.Segments[^1]),DataProtectionScope.CurrentUser);
                    try { brief = Encoding.UTF8.GetString(bytes); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                result[chat] = new(chain.Segments,brief);
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            _continuationsReadFailed = true;
            _status = "Thread links unavailable. Original file preserved. Check the physical thread before sending.";
            return [];
        }
    }
}
