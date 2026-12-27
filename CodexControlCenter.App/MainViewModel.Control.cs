using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    private sealed class SessionControl(SessionInfo summary, string physicalId, CodexAppServerConnection connection,
        IEnumerable<string> blockedSkills, int accountRevision)
    {
        public SessionInfo Summary { get; } = summary;
        public string ChatId => Summary.Id;
        public string ThreadId { get; } = physicalId;
        public CodexAppServerConnection Connection { get; } = connection;
        public HashSet<string> BlockedSkills { get; } = new(blockedSkills, StringComparer.OrdinalIgnoreCase);
        public bool Ready;
        public bool Sending;
        public bool Unconfirmed;
        private string? activeTurn;
        public string? ActiveTurn
        {
            get => activeTurn;
            set
            {
                if (value == activeTurn) return;
                activeTurn = value;
                TurnObservedAt = value is null ? null : DateTimeOffset.UtcNow;
            }
        }
        public DateTimeOffset? TurnObservedAt { get; private set; }
        public string? CompletedTurn;
        public Guid? ControlledFollow;
        public string? FollowTurnId;
        public bool NeedsAuth;
        public int AccountRevision { get; } = accountRevision;
        public Task<CodexAccount?>? AccountCheck;
        public string Status = "Connecting…";
        public DateTimeOffset LastUsed = DateTimeOffset.UtcNow;
        public readonly StringBuilder Live = new();
        public bool LiveQueued;
        public string LiveText = "";
        public bool Busy => Sending || Unconfirmed || ActiveTurn is not null || Connection.HasPendingRequests;
    }

    private readonly Dictionary<string, SessionControl> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _connecting = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _releasing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object> _preparingSends = new(StringComparer.OrdinalIgnoreCase);
    private bool _startingThread;
    private SessionControl? SelectedControl => SelectedSession is { } session ? _connections.GetValueOrDefault(session.Id) : null;
    private CodexAppServerConnection? _control => SelectedControl is { Ready: true } selected && selected.Connection.IsConnected
        ? selected.Connection : null;

    public bool HasTurnToStop => SelectedControl?.ActiveTurn is not null;
    public bool IsConnectedToSelection => _control is not null;
    public DateTimeOffset? SelectedTurnObservedAt => SelectedControl?.TurnObservedAt;
    public bool CanRecoverSelectedDraft => SelectedSession?.CodexVersion == RecoveredDraftSource;
    public bool SelectedControlBusy => SelectedControl?.Busy == true || SelectedSession is { } selected && _preparingSends.ContainsKey(selected.Id);
    public bool HasActiveControlWork => _startingThread || _connecting.Count > 0 || _preparingSends.Count > 0 ||
        _connections.Values.Any(state => state.Busy) || _utilityCalls > 0;
    public bool HasUnconfirmedTurn => _connections.Values.Any(state => state.Unconfirmed);
    public string LiveResponse => SelectedControl?.LiveText ?? "";

    private void RefreshSelectionControl()
    {
        if (SelectedControl is { } state)
        {
            state.LastUsed = DateTimeOffset.UtcNow;
            ControlState = state.Status;
        }
        else if (SelectedSession is { } session && !_connecting.ContainsKey(session.Id))
        {
            ControlState = CanRecoverSelectedDraft ? "The draft was saved. Open it in a new chat to continue."
                : MonitorOnly ? "Monitor only" : session.LogPath.Length == 0
                ? "Cached chat · its local Codex log is unavailable in this profile."
                : "Ready to connect";
        }
        else if (SelectedSession is null) ControlState = "Choose a chat to connect.";
        NotifyControlBindings();
    }

    private void NotifyControlBindings()
    {
        Changed(nameof(IsConnectedToSelection));
        Changed(nameof(HasTurnToStop));
        Changed(nameof(LiveResponse));
        Changed(nameof(NeedsChatGptSignIn));
        Changed(nameof(CanRecoverSelectedDraft));
    }

    private void UpdateControl(SessionControl state, string status)
    {
        state.Status = status;
        if (!ReferenceEquals(SelectedControl, state)) return;
        ControlState = status;
        NotifyControlBindings();
    }

    public Task CreateThreadAsync(string? directory = null) => CreateThreadAsync(directory, draftSource: null);

    public Task RecoverSelectedDraftAsync() => CanRecoverSelectedDraft && SelectedSession is { } session
        ? CreateThreadAsync(ProjectDirectory, session.Id)
        : Task.CompletedTask;

    private async Task CreateThreadAsync(string? directory, string? draftSource)
    {
        if (directory is not null && !Directory.Exists(directory))
        {
            ControlState = "Choose an existing project directory.";
            return;
        }
        if (_startingThread) return;
        _startingThread = true;
        var accountRevision = _accountRevision;
        CodexAppServerConnection? candidate = null;
        try
        {
            candidate = await CodexAppServerConnection.StartAsync(_lifetime.Token);
            directory ??= Directory.CreateDirectory(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Codex Control Center Workspaces", Guid.NewGuid().ToString("N"))).FullName;
            var id = await candidate.StartThreadAsync(directory, _lifetime.Token);
            await candidate.SaveEmptyThreadAsync(id, _lifetime.Token);
            var now = DateTimeOffset.UtcNow;
            var session = new SessionInfo(id, "New session", directory, "", "App server", now, now, false);
            Register(new SessionControl(session, id, candidate, [], accountRevision) { Ready = true, Status = "Connected" });
            candidate = null;
            ProjectPreset? preset = null;
            try { preset = ProjectPreset.Read(directory); }
            catch { ReportStatus("Could not load project model preset."); }
            if (preset?.Model is not null)
                UpdateResume(id, ResumeFor(id) with { ModelId = preset.Model, Effort = preset.Effort });
            else InheritModel(id);
            if (draftSource is not null)
            {
                var recovered = ResumeFor(draftSource);
                UpdateResume(id, ResumeFor(id) with { Draft = recovered.Draft, Images = recovered.Images,
                    TextAttachments = recovered.TextAttachments, Access = recovered.Access, Agents = recovered.Agents,
                    ModelId = recovered.ModelId ?? ResumeFor(id).ModelId,
                    Effort = recovered.ModelId is null ? ResumeFor(id).Effort : recovered.Effort });
                UpdateResume(draftSource, recovered with { Draft = "", Images = null, TextAttachments = null, Agents = null });
                FlushResume();
            }
            _selectAfterRefresh = id;
            await RefreshAsync();
            await TrimIdleControlsAsync();
        }
        catch (Exception ex) { ControlState = $"Could not create chat: {ex.Message}"; }
        finally
        {
            if (candidate is not null) await candidate.DisposeAsync();
            _startingThread = false;
        }
    }

    public async Task TakeOverSelectedAsync()
    {
        if (SelectedSession is not { IsSubagent: false } session) return;
        await ConnectChatAsync(session);
    }

    private async Task ConnectChatAsync(SessionInfo session)
    {
        if (session.CodexVersion == RecoveredDraftSource)
        {
            if (SelectedSession?.Id == session.Id) RefreshSelectionControl();
            return;
        }
        if (_connections.TryGetValue(session.Id, out var existing) &&
            (existing.Unconfirmed || existing.Ready && existing.Connection.IsConnected)) return;
        if (_connecting.TryGetValue(session.Id, out var pending)) { await pending; return; }
        _lastAutomaticConnection = session.Id;
        var connect = ConnectCoreAsync(session);
        _connecting[session.Id] = connect;
        try { await connect; }
        finally
        {
            _connecting.Remove(session.Id);
            QueueAutomaticConnection();
        }
    }

    private async Task ConnectCoreAsync(SessionInfo session)
    {
        var chat = session.Id;
        if (SelectedSession?.Id == chat) ControlState = $"Connecting to {session.Name}…";
        SessionControl? state = null;
        CodexAppServerConnection? candidate = null;
        try
        {
            if (_releasing.TryGetValue(chat, out var released)) await released;
            if (_connections.TryGetValue(chat, out var stale)) await ReleaseChatAsync(stale);
            var target = ActivePhysicalThread(chat);
            var accountRevision = _accountRevision;
            candidate = await CodexAppServerConnection.StartAsync(_lifetime.Token);
            var blocks = SkillBlocks(chat, _chosenFolders.GetValueOrDefault(chat) ?? session.WorkingDirectory);
            try { await candidate.ResumeThreadAsync(target, _lifetime.Token, blocks); }
            catch (AppServerRpcException error) when (PendingHandoffText(chat).Length > 0 && MissingContinuation(error))
            {
                var chain = _continuations[chat];
                var prior = chain.Segments.Length > 1 ? chain.Segments[^2] : chat;
                await candidate.ResumeThreadAsync(prior, _lifetime.Token, blocks);
                SaveContinuation(chat, new(chain.Segments[..^1], null));
                target = prior;
                RecordLocal("Error", "Handoff recovered", "Codex could not find the new chat. The previous chat was restored.", chat);
            }
            state = new SessionControl(session, target, candidate, blocks, accountRevision);
            Register(state);
            if (PendingHandoffText(chat).Length > 0 && await candidate.HasRecordedTurnAsync(target, _lifetime.Token))
                MarkHandoffSent(chat);
            state.Ready = true;
            UpdateControl(state, state.ActiveTurn is null ? "Connected" : "Codex is working");
            candidate = null;
            await TrimIdleControlsAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (AppServerRpcException ex) when (ex.Message.Contains("no rollout found", StringComparison.OrdinalIgnoreCase))
        {
            if (SelectedSession?.Id == chat)
                ControlState = "Codex has no saved history file for this chat. Your draft stays here.";
        }
        catch (Exception ex)
        {
            if (SelectedSession?.Id == chat) ControlState =
                ex.Message.Contains("active writer", StringComparison.OrdinalIgnoreCase)
                    ? "This chat is open in another Codex app. Close it there to connect here."
                    : $"Could not connect: {ex.Message}";
        }
        finally
        {
            if (candidate is not null)
            {
                if (state is not null && Registered(state)) await ReleaseChatAsync(state, updateBinding: false);
                else await candidate.DisposeAsync();
            }
        }
    }

    public async Task ForkAsync(SessionInfo source)
    {
        if (SelectedSession?.Id != source.Id || _startingThread) return;
        _startingThread = true;
        var accountRevision = _accountRevision;
        CodexAppServerConnection? candidate = null;
        try
        {
            candidate = await CodexAppServerConnection.StartAsync(_lifetime.Token);
            var id = await candidate.ForkThreadAsync(ActivePhysicalThread(source.Id), _lifetime.Token);
            var original = ResumeFor(source.Id);
            UpdateResume(id, ResumeFor(id) with { ModelId = original.ModelId, Effort = original.Effort, Access = original.Access });
            var copy = source with { Id = id, Name = $"Fork of {source.Name}", LogPath = "", CreatedAt = DateTimeOffset.UtcNow };
            Register(new SessionControl(copy, id, candidate, [], accountRevision) { Ready = true, Status = "Fork connected" });
            candidate = null;
            _selectAfterRefresh = id;
            RecordLocal("Fork", $"Forked {source.Name}", $"Source chat: {source.Id}", id);
            await RefreshAsync();
            await TrimIdleControlsAsync();
        }
        catch (Exception ex) { ControlState = $"Could not fork the chat: {ex.Message}"; }
        finally
        {
            if (candidate is not null) await candidate.DisposeAsync();
            _startingThread = false;
        }
    }

    public async Task<bool> SendPromptAsync(string sessionId, string draft, string payload, WorkspaceAction action = WorkspaceAction.None,
        IReadOnlyList<ComposerImage>? images = null)
    {
        if (MonitorOnly) { ControlState = "Turn off Monitor only to send."; return false; }
        if (_signingIn) { ControlState = "Finish signing in before sending. Your draft is still here."; return false; }

        if ((payload.Length == 0 && images is not { Count: > 0 }) ||
            SelectedSession is not { IsSubagent: false } session || session.Id != sessionId) return false;
        if (DeliveryBlocked(sessionId)) return false;
        if (_connections.GetValueOrDefault(sessionId)?.Unconfirmed == true)
        {
            ReportStatus("Delivery is uncertain. Check the transcript and disconnect before retrying.");
            return false;
        }
        if (PromptModel is null && ResumeFor(sessionId).ModelId is { Length: > 0 })
        {
            ReportStatus("Waiting for the saved model. Load models before sending.");
            return false;
        }
        var preparation = new object();
        if (!_preparingSends.TryAdd(sessionId, preparation)) return false;
        try { return await SendChatAsync(session, preparation, draft, payload, ProjectDirectory, PromptModel?.Id, PromptEffort, AccessMode, action, images); }
        finally
        {
            if (ReferenceEquals(_preparingSends.GetValueOrDefault(sessionId), preparation)) _preparingSends.Remove(sessionId);
        }
    }

    private async Task<bool> SendChatAsync(SessionInfo session, object preparation, string draft, string payload,
        string? directory, string? model, string? effort, string access, WorkspaceAction action,
        IReadOnlyList<ComposerImage>? images)
    {
        var sessionId = session.Id;
        var revision=_accountRevision;
        bool MaySend() => !_signingIn && revision==_accountRevision && !MonitorOnly && SelectedSession?.Id == sessionId && ProjectDirectory == directory &&
            AccessMode == access && !_lifetime.IsCancellationRequested &&
            ReferenceEquals(_preparingSends.GetValueOrDefault(sessionId), preparation);
        var resourceFolder = directory ?? session.WorkingDirectory;
        var reviewedResources=SessionResourcePolicy.Outbound(RulesForSession(sessionId,resourceFolder),action);
        bool verified=reviewedResources.Count==0;
        if (Directory.Exists(resourceFolder))
        {
            try
            {
                var catalog = await LoadSessionResourcesAsync(sessionId, resourceFolder,force:reviewedResources.Count>0);
                verified=reviewedResources.All(r=>catalog.Resources.Any(item=>item.Enabled && r.Key==item.Key && r.Target==item.Target));
                if (catalog.Unavailable is { } unavailable && SelectedSession?.Id == sessionId)
                    ReportStatus(unavailable);
            }
            catch (Exception error) when (!_lifetime.IsCancellationRequested)
            {
                if (SelectedSession?.Id == sessionId) ReportStatus($"Some resource defaults could not be checked: {error.Message}");
            }
        }
        if (!MaySend()) return false;
        if (!verified || !reviewedResources.SequenceEqual(SessionResourcePolicy.Outbound(RulesForSession(sessionId,resourceFolder),action)))
        {
            ReportStatus("A reviewed skill or plugin changed or could not be confirmed. Refresh Resources and review again.");
            return false;
        }
        if (_connections.GetValueOrDefault(sessionId) is { Ready: true, Busy: false } existing &&
            (existing.AccountRevision != _accountRevision || !existing.BlockedSkills.SetEquals(SkillBlocks(sessionId, resourceFolder))))
            await ReleaseChatAsync(existing);
        if (!MaySend()) return false;
        await ConnectChatAsync(session);
        if (!MaySend() || !_connections.TryGetValue(sessionId, out var state) || !state.Ready || state.Busy) return false;

        state.Sending = true;
        var submitted = false;
        PendingDelivery? delivery = null;
        var previous = state;
        var reviewedImages = new List<FileStream>();
        var projectChanges = PrepareProjectPathChanges(sessionId);
        try
        {
            var account = await (state.AccountCheck ??= ReadConnectionAccountAsync(state));
            if (!MaySend() || !Registered(state)) return false;
            if (state.AccountRevision != _accountRevision)
            {
                UpdateControl(state, "The Codex account changed. Send again to use it.");
                return false;
            }
            if (account?.NeedsSignIn == true)
            {
                state.NeedsAuth = true;
                UpdateControl(state, "Sign in with ChatGPT to send. Your draft is still here.");
                return false;
            }
            if (!state.BlockedSkills.SetEquals(SkillBlocks(sessionId, resourceFolder)))
            {
                UpdateControl(state, "Reconnect from Resources to apply this chat’s skill changes.");
                return false;
            }
            if (images is { Count: > 0 })
            {
                var catalog = await state.Connection.ListModelsAsync(_lifetime.Token);
                if (!MaySend() || !Registered(state) || previous.AccountRevision != _accountRevision) return false;
                if (!catalog.Any(item => item.Id == model && item.SupportsImages))
                {
                    UpdateControl(state, "The connected Codex runtime did not confirm image input for this model. Your images are still in the draft.");
                    return false;
                }
                foreach (var image in images)
                {
                    reviewedImages.Add(image.LockReviewedImage());
                }
            }
            var rules = _sessionRules.GetValueOrDefault(sessionId) ?? new([], []);
            var effective = RulesForSession(sessionId, resourceFolder);
            var resources = SessionResourcePolicy.Outbound(effective, action);
            if(!resources.SequenceEqual(reviewedResources)) {UpdateControl(state,"Resource policy changed. Review the draft again.");return false;}
            var inherited = state.Connection.DisabledPluginIds;
            string[]? disabledPlugins = null;
            var ownedDisables = rules.OwnedPluginDisables;
            if (ownedDisables.Length > 0 || effective.Any(rule => rule.Resource.Kind == "plugin" && rule.Policy == ResourcePolicy.Off))
            {
                if (inherited is null)
                {
                    if (ownedDisables.Length > 0 || rules.Rules.Concat(ProjectRules(resourceFolder))
                        .Any(rule => rule.Resource.Kind == "plugin" && rule.Policy == ResourcePolicy.Off))
                    {
                        UpdateControl(state, "This Codex version cannot confirm your plugin switches. Review them under Resources.");
                        return false;
                    }
                    if (SelectedSession?.Id == sessionId) ReportStatus("Codex did not report its plugin switches. Default plugin limits may be unavailable.");
                }
                else (disabledPlugins, ownedDisables) = SessionResourcePolicy.PluginDisables(inherited, ownedDisables, effective);
            }

            if (PendingHandoffText(sessionId) is { Length: > 0 } recovered)
            {
                var reviewed = ReviewRollover?.Invoke(sessionId,recovered);
                if (string.IsNullOrWhiteSpace(reviewed) || !MaySend() || !Registered(state) || state.AccountRevision != _accountRevision)
                { UpdateControl(state,"Pending handoff cancelled. Your draft is unchanged."); return false; }
                if (reviewed != recovered) SaveContinuation(sessionId,_continuations[sessionId] with { PendingBrief=reviewed });
            }
            else if (reviewedImages.Count == 0 && inherited is not null && await PrepareContinuationAsync(state, directory) is { } continuation)
            {
                state = continuation;
                // Keep inherited native plugin exclusions on the new physical thread.
                disabledPlugins ??= inherited.ToArray();
            }

            if (!MaySend() || !Registered(state) || previous.AccountRevision != _accountRevision ||
                !state.BlockedSkills.SetEquals(SkillBlocks(sessionId,resourceFolder)) ||
                !SessionResourcePolicy.Outbound(RulesForSession(sessionId,resourceFolder),action).SequenceEqual(resources))
            {
                if (!ReferenceEquals(previous, state))
                {
                    await RollBackContinuationAsync(previous, state);
                    state = previous;
                }
                if (previous.AccountRevision != _accountRevision)
                    UpdateControl(state, "The Codex account changed. Send again to use it.");
                return false;
            }
            state.CompletedTurn = null;
            state.LiveText = "";
            lock (state.Live) state.Live.Clear();
            UpdateControl(state, "Sending…");
            RequestWorkspaceView(sessionId, action, state, startsTurn: true);
            FlushResume();
            delivery = BeginDelivery(sessionId,state.ThreadId,false);
            CountModelRequest();
            submitted = true;
            var turnId = await state.Connection.StartTurnAsync(state.ThreadId,
                PendingHandoffText(sessionId) + payload + (projectChanges.Text.Length == 0 ? "" : "\n\n" + projectChanges.Text),
                string.IsNullOrEmpty(model) ? null : model, effort, _lifetime.Token, directory, access, resources, disabledPlugins,
                reviewedImages.Select(stream => stream.Name).ToArray());
            submitted = false;
            if (images is { Count: > 0 })
            {
                var sent = images.Select(image => image.Id).ToHashSet();
                SetDraftImages(sessionId, (ResumeFor(sessionId).Images ?? []).Where(image => !sent.Contains(image.Id)).ToArray());
                RecordAcceptedImages(state.ThreadId, turnId, images);
            }
            var settings = ResumeFor(sessionId);
            if (settings.ModelId == model && settings.Effort == effort)
                UpdateResume(sessionId, settings with { ModelChosenAt = DateTimeOffset.UtcNow });
            _acceptedTurns[sessionId] = (state.ThreadId, turnId);
            RecordAcceptedPrompt(state.ThreadId, turnId, draft);
            RecordSentSkillUsage(resources);
            if (state.ControlledFollow is not null)
            {
                state.FollowTurnId = turnId;
                if (state.CompletedTurn == turnId) EndControlledFollow(state);
            }
            MarkHandoffSent(sessionId);
            if (!ReferenceEquals(previous, state)) await DisposeControlAsync(previous.Connection);
            ConsumeProjectPathChanges(projectChanges);
            SaveAcceptedResourceRules(sessionId, rules, resources, disabledPlugins, ownedDisables);
            ClearAcceptedDraft(sessionId, draft);
            FlushResume();
            if (!_resumeDirty && !_resumeReadFailed) ResolveDelivery(delivery);
            if (Registered(state) && state.CompletedTurn != turnId)
            {
                state.ActiveTurn = turnId;
                UpdateControl(state, "Codex is working");
            }
            await RefreshAsync();
            return true;
        }
        catch (AppServerRpcException ex)
        {
            if (submitted) ResolveDelivery(delivery);
            EndControlledFollow(state);
            if (!ReferenceEquals(previous, state))
            {
                try { await RollBackContinuationAsync(previous, state); state = previous; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { await DisposeControlAsync(previous.Connection); }
            }
            var reason = CodexTurnFailure.Sanitize(ex.Message);
            UpdateControl(state, $"Codex rejected the turn: {reason}");
            RecordLocal("Error", "Codex rejected the turn", reason, sessionId);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(previous, state)) await DisposeControlAsync(previous.Connection);
            state.Unconfirmed = submitted && Registered(state);
            if (state.ActiveTurn is null) EndControlledFollow(state);
            UpdateControl(state, submitted ? "Codex did not confirm the turn. Check the chat before resending." : $"Could not send: {ex.Message}");
        }
        finally
        {
            foreach (var image in reviewedImages) image.Dispose();
            state.Sending = false;
            previous.Sending = false;
        }
        return false;
    }

    private void SaveAcceptedResourceRules(string chat, SavedResourceRules before, IReadOnlyList<SessionResource> resources,
        string[]? disabled, string[] owned)
    {
        if (resources.Count == 0 && disabled is null) return;
        var attached = resources.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var used = before.Rules.Where(rule => rule.Policy == ResourcePolicy.Once && attached.Contains(rule.Resource.Key)).ToHashSet();
        var current = _sessionRules.GetValueOrDefault(chat) ?? before;
        SaveResourceRules(chat, current with
        {
            Rules = current.Rules.Where(rule => !used.Contains(rule)).ToArray(),
            OwnedPluginDisables = owned
        });
    }

    private void ClearAcceptedDraft(string chat, string draft)
    {
        if (SelectedSession?.Id == chat && PromptText == draft) PromptText = "";
        if (DraftFor(chat) == draft) SaveDraft(chat, "");
    }

    private void CountModelRequest()
    {
        _applicationAiRequests++;
        Changed(nameof(ApplicationAiRequests));
    }

    public async Task<bool> SteerTurnAsync(string sessionId, string draft, string payload, WorkspaceAction action = WorkspaceAction.None)
    {
        if (MonitorOnly || payload.Length == 0 || SelectedControl is not { Ready: true, ActiveTurn: { } turn } state
            || state.ChatId != sessionId || state.Sending || state.Unconfirmed || DeliveryBlocked(sessionId)) return false;
        PendingDelivery? delivery = null;
        state.Sending = true;
        try
        {
            RequestWorkspaceView(sessionId, action, state);
            FlushResume();
            delivery = BeginDelivery(sessionId,state.ThreadId,true);
            CountModelRequest();
            await state.Connection.SteerAsync(state.ThreadId, turn, payload);
            ClearAcceptedDraft(sessionId, draft);
            FlushResume();
            if (!_resumeDirty && !_resumeReadFailed) ResolveDelivery(delivery);
            if (state.ActiveTurn == turn) UpdateControl(state, "Steering message accepted.");
            return true;
        }
        catch (AppServerRpcException ex) { ResolveDelivery(delivery); UpdateControl(state, $"Codex rejected the steering message: {CodexTurnFailure.Sanitize(ex.Message)}"); return false; }
        catch (Exception) when (delivery is null)
        {
            UpdateControl(state, "Could not record delivery. Nothing sent.");
            return false;
        }
        catch (Exception)
        {
            state.Unconfirmed = Registered(state);
            UpdateControl(state, "Steering was not confirmed. Check the transcript before disconnecting and retrying.");
            return false;
        }
        finally { state.Sending = false; }
    }

    public async Task InterruptAsync()
    {
        if (SelectedControl is not { ActiveTurn: { } turn } state) return;
        try
        {
            await state.Connection.InterruptAsync(state.ThreadId, turn, _lifetime.Token);
            if (state.ActiveTurn == turn) UpdateControl(state, "Stopping…");
        }
        catch (Exception ex) { UpdateControl(state, $"Could not interrupt: {ex.Message}"); }
    }

    public async Task DisconnectAsync()
    {
        if (SelectedSession is not { } session) return;
        _preparingSends.Remove(session.Id);
        if (_connecting.ContainsKey(session.Id)) return;
        _lastAutomaticConnection = session.Id;
        if (SelectedControl is { Sending: false } state) await ReleaseChatAsync(state);
        if (SelectedSession?.Id == session.Id) ControlState = "Disconnected · history is still visible";
    }

    public SessionInfo? RequestOwner(CodexAppServerConnection connection) =>
        _connections.Values.FirstOrDefault(s => ReferenceEquals(s.Connection, connection))?.Summary;

    public bool OwnsSelectedConnection(CodexAppServerConnection connection) => ReferenceEquals(SelectedControl?.Connection, connection);

    private bool Registered(SessionControl state) => ReferenceEquals(_connections.GetValueOrDefault(state.ChatId), state);

    private void Register(SessionControl state)
    {
        _connections[state.ChatId] = state;
        var connection = state.Connection;
        state.AccountCheck = ReadConnectionAccountAsync(state);
        connection.NotificationReceived += (method, parameters) => HandleNotification(state, method, parameters);
        connection.ApprovalRequested += request => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (!Registered(state) || !connection.IsApprovalPending(request)) return;
            if (LiveActivityParser.Parse(request.Method, request.Parameters, DateTimeOffset.UtcNow) is { } action)
                AddObservation(action);
            ApprovalRequested?.Invoke(connection, request);
        });
        connection.Disconnected += () => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (!Registered(state)) return;
            state.Ready = false;
            state.ActiveTurn = null;
            EndControlledFollow(state);
            UpdateControl(state, state.Unconfirmed ? "Connection lost before the turn was confirmed." : "Connection lost · history is still visible");
        });
    }

    private void HandleNotification(SessionControl state, string method, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object) return;
        if (method == "item/agentMessage/delta")
        {
            if (parameters.TryGetProperty("threadId", out var thread) && thread.GetString() == state.ThreadId
                && parameters.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.String)
                QueueLiveText(state, delta.GetString()!);
            return;
        }
        if (method == "error" && parameters.TryGetProperty("threadId", out var errorThread) &&
            errorThread.ValueKind == JsonValueKind.String && errorThread.GetString() == state.ThreadId)
        {
            if (parameters.TryGetProperty("willRetry", out var willRetry) && willRetry.ValueKind == JsonValueKind.True) return;
            var failed = CodexTurnFailure.Read(parameters);
            var failedId = parameters.TryGetProperty("turnId", out var failureTurnId) && failureTurnId.ValueKind == JsonValueKind.String
                ? failureTurnId.GetString() : null;
            if (failed is not null)
                Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    if (Registered(state) && (state.ActiveTurn is null || failedId is null || state.ActiveTurn == failedId))
                        ShowTurnFailure(state, failed, failedId ?? state.ActiveTurn);
                });
            return;
        }
        if (LiveActivityParser.Parse(method, parameters, DateTimeOffset.UtcNow) is { } observed)
            QueueObservation(state, observed);
        if (method is not ("turn/started" or "turn/completed") ||
            !parameters.TryGetProperty("threadId", out var owner) || owner.GetString() != state.ThreadId ||
            !parameters.TryGetProperty("turn", out var turn) || !turn.TryGetProperty("id", out var id)) return;
        var turnId = id.GetString();
        var status = turn.TryGetProperty("status", out var result) ? result.GetString() : null;
        var failedTurn = status == "failed" ? CodexTurnFailure.Read(turn) : null;
        Application.Current.Dispatcher.BeginInvoke(async () =>
        {
            if (!Registered(state)) return;
            if (method == "turn/started")
            {
                state.ActiveTurn = turnId;
                if (state.ControlledFollow is not null && state.FollowTurnId is null)
                    state.FollowTurnId = turnId;
                UpdateControl(state, "Codex is working");
                return;
            }
            if (state.ActiveTurn is not null && state.ActiveTurn != turnId) return;
            state.ActiveTurn = null;
            state.CompletedTurn = turnId;
            if (status == "completed")
                AddObservation(new ActivityEvent($"{state.ThreadId}:turn:{turnId}:done", state.ThreadId, "TurnComplete",
                    "Turn completed", "", DateTimeOffset.UtcNow, turnId, "Codex live activity"));
            if (state.FollowTurnId == turnId) EndControlledFollow(state);
            if (status == "failed")
            {
                var eventId = $"{state.ThreadId}:turn:{turnId}:error";
                if (failedTurn is not null || !_recentObservations.ContainsKey(eventId))
                    ShowTurnFailure(state, failedTurn ?? new CodexTurnFailure("Codex reported a failure without a reason.", false), turnId);
            }
            else UpdateControl(state, state.Unconfirmed ? "Submission not confirmed. Check the transcript before retrying."
                : status == "interrupted" ? "Turn stopped." : "Connected");
            await RefreshAsync();
            await TrimIdleControlsAsync();
        });
    }

    private void ShowTurnFailure(SessionControl state, CodexTurnFailure failure, string? turnId)
    {
        state.NeedsAuth |= failure.SignInRequired;
        var reason = failure.Reason.Split('\n', 2)[0].Trim();
        if (reason.Length > 250) reason = reason[..250] + "…";
        UpdateControl(state, "Turn failed · " + reason);
        if (turnId is null) return;
        var id = $"{state.ThreadId}:turn:{turnId}:error";
        if (_recentObservations.ContainsKey(id)) return;
        var activity = new ActivityEvent(id, state.ThreadId, "Error", "Codex turn failed", failure.Reason,
            DateTimeOffset.UtcNow, turnId, "Codex live activity");
        AddObservation(activity);
        _ = PersistLocalAsync(activity);
    }

    private void QueueLiveText(SessionControl state, string delta)
    {
        lock (state.Live)
        {
            state.Live.Append(delta.AsSpan(0, Math.Min(delta.Length, Math.Max(0, 200_000 - state.Live.Length))));
            if (state.LiveQueued) return;
            state.LiveQueued = true;
        }
        _ = FlushLiveAsync(state);
    }

    private async Task FlushLiveAsync(SessionControl state)
    {
        await Task.Delay(40).ConfigureAwait(false);
        string text;
        lock (state.Live)
        {
            text = state.Live.ToString();
            state.LiveQueued = false;
        }
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (!Registered(state)) return;
            state.LiveText = text;
            if (ReferenceEquals(SelectedControl, state)) Changed(nameof(LiveResponse));
        });
    }

    private async Task TrimIdleControlsAsync()
    {
        foreach (var state in _connections.Values.Where(state => state.Ready && !state.Busy &&
                     !_preparingSends.ContainsKey(state.ChatId) && !ReferenceEquals(state, SelectedControl)).OrderByDescending(state => state.LastUsed).Skip(2).ToArray())
            if (Registered(state) && !state.Busy && !ReferenceEquals(state, SelectedControl)) await ReleaseChatAsync(state);
    }

    private async Task ReleaseChatAsync(SessionControl state, bool updateBinding = true)
    {
        if (Registered(state)) _connections.Remove(state.ChatId);
        EndControlledFollow(state);
        if (updateBinding && SelectedSession?.Id == state.ChatId) NotifyControlBindings();
        var release = DisposeControlAsync(state.Connection);
        _releasing[state.ChatId] = release;
        try { await release; }
        finally { if (ReferenceEquals(_releasing.GetValueOrDefault(state.ChatId), release)) _releasing.Remove(state.ChatId); }
    }

    private static async Task DisposeControlAsync(CodexAppServerConnection connection)
    {
        try { await connection.DisposeAsync(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private async Task CloseConnectionsAsync()
    {
        await Task.WhenAll(_connecting.Values.ToArray());
        await Task.WhenAll(_connections.Values.ToArray().Select(state => ReleaseChatAsync(state)));
        await Task.WhenAll(_releasing.Values.ToArray());
    }
}
