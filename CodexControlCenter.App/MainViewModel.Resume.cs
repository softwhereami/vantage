using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    public sealed record ChatResume(DateTimeOffset OpenedAt = default, DateTimeOffset? ReviewedThrough = null,
        string Draft = "", string? File = null, int Line = 0, Dictionary<string, string>? WidgetState = null,
        string? CarryNotes = null, bool CarryRecent = false, bool CarryFiles = true, long ReviewedRow = 0,
        ComposerImage[]? Images = null, ContextEntry[]? TextAttachments = null,
        string? ModelId = null, string? Effort = null, string? Access = null,
        DateTimeOffset ModelChosenAt = default, string? TranscriptEnd = null, double TranscriptOffset = 0, AgentPlan? Agents = null, QueuedPrompt[]? Queue = null, Guid[]? Received = null);
    private readonly string ResumePath;
    private const string RecoveredDraftSource = "Local draft";
    private readonly Dictionary<string, ChatResume> _resume = new(StringComparer.Ordinal);
    private DispatcherTimer? _resumeTimer;
    private bool _resumeReadFailed;
    private bool _resumeDirty;

    private void LoadResume()
    {
        try
        {
            if (!File.Exists(ResumePath)) return;
            if (new FileInfo(ResumePath).Length > 16 * 1024 * 1024)
                throw new InvalidDataException("Saved chat state exceeds its size limit.");
            var data = ProtectedData.Unprotect(File.ReadAllBytes(ResumePath), null, DataProtectionScope.CurrentUser);
            try
            {
                foreach (var (id, state) in JsonSerializer.Deserialize<Dictionary<string, ChatResume>>(data) ?? [])
                    if (Guid.TryParse(id, out _) && state is not null) _resume[id] = state;
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        { _resumeReadFailed = true; }
    }

    public ChatResume ResumeFor(string id) => _resume.GetValueOrDefault(id) ?? new();

    private void UpdateResume(string id, ChatResume state)
    {
        if (state == ResumeFor(id)) return;
        _resume[id] = state;
        if (_resumeReadFailed || !Guid.TryParse(id, out _)) return;
        _resumeDirty = true;
        if (_resumeTimer is null)
        {
            _resumeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
            _resumeTimer.Tick += (_, _) => FlushResume();
        }
        if (!_resumeTimer.IsEnabled) _resumeTimer.Start();
    }

    public sealed record QueuedPrompt(Guid Id,string Text,string From,DateTimeOffset Added)
    {
        public override string ToString() => $"{From} · {Added.LocalDateTime:t} · {Text[..Math.Min(90,Text.Length)].ReplaceLineEndings(" ")}";
    }

    internal string PhysicalRecipient(string chat) => ActivePhysicalThread(chat);
    internal string QueueText(string chat,QueuedPrompt entry)
    {
        var state=ResumeFor(chat);
        if(state.Received?.Contains(entry.Id)==true) return "Already queued";
        if((state.Queue?.Length ?? 0)>=20 || entry.Text.Length>16000 || string.IsNullOrWhiteSpace(entry.Text))
            return "Queue full or text invalid";
        var next=state with {Queue=[..state.Queue ?? [],entry],
            Received=(state.Received ?? []).Append(entry.Id).TakeLast(256).ToArray()};
        return SaveQueue(chat,next) ? "Queued for review" : "Queue unavailable";
    }

    internal bool SaveQueue(string chat,ChatResume next)
    {
        if(_resumeReadFailed || !Guid.TryParse(chat,out _) || !Sessions.Any(s=>s.Id==chat && !s.IsSubagent))return false;
        var original=ResumeFor(chat);
        UpdateResume(chat,next);
        FlushResume();
        if(!_resumeDirty) return true;
        UpdateResume(chat,original);
        return false;
    }

    private string DraftFor(string id) => ResumeFor(id).Draft;

    private IEnumerable<SessionInfo> RecoverableDrafts(HashSet<string> knownSessions)
    {
        foreach (var (id, state) in _resume)
        {
            if (state.OpenedAt == default || (string.IsNullOrWhiteSpace(state.Draft) && state.Images is not { Length: > 0 } && state.TextAttachments is not { Length: > 0 } && state.Agents is null && state.Queue is not { Length: > 0 })
                || knownSessions.Contains(id) || IsLinkedSegment(id) || _continuations.ContainsKey(id)) continue;
            yield return new SessionInfo(id, "Recovered draft", "", "", RecoveredDraftSource,
                state.OpenedAt, state.OpenedAt, false);
        }
    }

    private void SaveDraft(string id, string draft) => UpdateResume(id, ResumeFor(id) with { Draft = draft });

    public void SetAgentPlan(string chat,AgentPlan? plan) =>
        UpdateResume(chat,ResumeFor(chat) with { Agents = plan });

    public void StoreAttachments(string chat, ContextEntry[] entries)
    {
        var state = ResumeFor(chat);
        if (!(state.TextAttachments ?? []).SequenceEqual(entries))
            UpdateResume(chat, state with { TextAttachments = entries });
    }

    public void SetDraftImages(string id, ComposerImage[] images) =>
        UpdateResume(id, ResumeFor(id) with { Images = images });

    public void StoreTranscriptPosition(string chat, string? end, double offset)
    {
        if (SelectedSession?.Id == chat) SavePosition(chat,end,offset);
    }

    internal void StoreReaderPosition(string chat,string? end,double offset)
    {
        if (SelectedSession?.Id != chat && Sessions.Any(s => s.Id == chat && !s.IsSubagent)) SavePosition(chat,end,offset);
    }

    private void SavePosition(string chat,string? end,double offset)
    {
        if (!double.IsFinite(offset) || offset < 0) return;
        var state = ResumeFor(chat);
        if (state.TranscriptEnd != end || state.TranscriptOffset != offset)
            UpdateResume(chat, state with { TranscriptEnd = end, TranscriptOffset = offset });
    }

    public void StoreEditorLocation(string chat, string path, int line)
    {
        if (SelectedSession?.Id != chat || line < 1 || !Path.IsPathFullyQualified(path)) return;
        UpdateResume(chat, ResumeFor(chat) with { File = path, Line = line });
    }

    public string? WidgetState(string chat, string key) => ResumeFor(chat).WidgetState?.GetValueOrDefault(key);

    public void SetWidgetState(string chat, string key, string value)
    {
        var previous = ResumeFor(chat);
        var values = new Dictionary<string, string>(previous.WidgetState ?? []);
        if (values.Count >= 128 && !values.ContainsKey(key)) values.Remove(values.Keys.First());
        values[key] = value;
        UpdateResume(chat, previous with { WidgetState = values });
    }

    public void SetCarryOver(string chat, string notes, bool recent, bool files) =>
        UpdateResume(chat, ResumeFor(chat) with { CarryNotes = notes, CarryRecent = recent, CarryFiles = files });

    public void MarkChatReviewed(string chat, long row, DateTimeOffset through)
    {
        if (SelectedSession?.Id != chat || row < 0) return;
        UpdateResume(chat, ResumeFor(chat) with { ReviewedThrough = through, ReviewedRow = row });
        FlushResume();
    }

    private void FlushResume()
    {
        if (!_resumeDirty) return;
        _resumeTimer?.Stop();
        try
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(_resume.Where(entry => Guid.TryParse(entry.Key, out _))
                .ToDictionary(entry => entry.Key, entry => entry.Value));
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(data); }
            if (encrypted.Length > 16 * 1024 * 1024) throw new IOException("Saved chat state is full.");
            Directory.CreateDirectory(Path.GetDirectoryName(ResumePath)!);
            File.WriteAllBytes(ResumePath + ".tmp", encrypted);
            File.Move(ResumePath + ".tmp", ResumePath, overwrite: true);
            _resumeDirty = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        { Status = $"Could not save chat resume state: {error.Message}"; }
    }

    public Task<EventStore.ReviewSnapshot> ReadCatchUpAsync(string chat) =>
        _store.ReviewActivityAsync(PhysicalThreads(chat), ResumeFor(chat).ReviewedRow, _lifetime.Token);

    public Task<ActivityEvent?> ReadChatEventAsync(string chat, string id) =>
        _store.ReadEventAsync(id, PhysicalThreads(chat), _lifetime.Token);
}
