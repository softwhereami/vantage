using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    private CodexAccount? _chatGptAccount;
    private int _accountRevision;
    internal int AccountRevision => _accountRevision;
    private bool _signingIn;
    private bool _readingSavedAccount;
    private bool _explicitAccountCheckPending;

    public bool NeedsChatGptSignIn => SelectedControl?.NeedsAuth == true || _chatGptAccount?.NeedsSignIn == true;
    public bool IsSignedInWithChatGpt => _chatGptAccount?.Type == "chatgpt";
    public string ChatGptAccountLabel => $"{CodexPaths.ProfileName} · " + (_signingIn ? "Signing in…" : _chatGptAccount?.Type switch
    {
        "chatgpt" when _chatGptAccount.Plan is { Length: > 0 } plan && plan != "unknown" =>
            $"ChatGPT · {char.ToUpperInvariant(plan[0])}{plan[1..]}",
        "chatgpt" => "ChatGPT account",
        _ when _chatGptAccount?.NeedsSignIn == true => "Sign in",
        _ => "Accounts"
    });
    public string ChatGptAccountHint => _chatGptAccount?.Email is { Length: > 0 } email
        ? email : "Manage ChatGPT accounts";

    public async Task CheckSavedAccountAsync(bool reportStatus = false)
    {
        if (_signingIn || _lifetime.IsCancellationRequested || (_chatGptAccount is not null && !reportStatus)) return;
        if (_readingSavedAccount)
        {
            _explicitAccountCheckPending |= reportStatus;
            return;
        }
        _readingSavedAccount = true;
        var revision = _accountRevision;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await using var server = await CodexAppServerConnection.StartAsync(timeout.Token);
            var account = await server.ReadAccountAsync(timeout.Token);
            if (revision != _accountRevision || _signingIn) return;
            if (reportStatus)
            {
                // A sign-in done in another Codex client takes effect on the next turn.
                AccountChanged();
                foreach (var state in _connections.Values.Where(state => !state.Busy))
                    state.NeedsAuth = account.NeedsSignIn;
            }
            SetChatGptAccount(account);
            if (reportStatus) ReportStatus(account.Type == "chatgpt" ? "Codex confirmed the saved ChatGPT sign-in."
                : "Codex returned no saved ChatGPT sign-in for this account.");
        }
        catch (Exception error) when (!_lifetime.IsCancellationRequested)
        {
            if (reportStatus) ReportStatus("Could not check saved sign-in. " + CodexTurnFailure.Sanitize(error.Message));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            _readingSavedAccount = false;
            if (_explicitAccountCheckPending)
            {
                _explicitAccountCheckPending = false;
                await CheckSavedAccountAsync(reportStatus: true);
            }
        }
    }

    private async Task<CodexAccount?> ReadConnectionAccountAsync(SessionControl state)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            var account = await state.Connection.ReadAccountAsync(timeout.Token);
            if (state.AccountRevision == _accountRevision && Registered(state))
            {
                state.NeedsAuth = account.NeedsSignIn;
                SetChatGptAccount(account);
            }
            return account;
        }
        catch (Exception error) when (error is OperationCanceledException or AppServerRpcException or System.IO.IOException
            or InvalidOperationException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public async Task SignInWithChatGptAsync(Action<Uri, string?> showSignIn, bool useDeviceCode, CancellationToken token)
    {
        if (_signingIn) return;
        if (HasActiveControlWork)
        {
            ReportStatus("Wait for this account's active Codex work to finish before signing in.");
            return;
        }
        _signingIn = true;
        Changed(nameof(AccountRevision));
        NotifyAccount();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await using (var server = await CodexAppServerConnection.StartAsync(timeout.Token))
                await server.SignInWithChatGptAsync(showSignIn, useDeviceCode, timeout.Token);
            AccountChanged();
            await using var check = await CodexAppServerConnection.StartAsync(timeout.Token);
            var account = await check.ReadAccountAsync(timeout.Token);
            SetChatGptAccount(account);
            if (account.Type != "chatgpt")
            {
                ReportStatus("Sign-in finished, but a fresh Codex process could not load the account. Check Codex credential storage settings.");
                return;
            }
            if (SelectedControl is { } selected)
            {
                selected.NeedsAuth = false;
                if (!selected.Busy && !_preparingSends.ContainsKey(selected.ChatId))
                    UpdateControl(selected, "Signed in with ChatGPT. Send to continue.");
            }
            ReportStatus("Signed in with ChatGPT.");
        }
        catch (OperationCanceledException)
        {
            ReportStatus(token.IsCancellationRequested ? "ChatGPT sign-in canceled." : "ChatGPT sign-in timed out. Try again.");
        }
        catch (Exception error)
        {
            ReportStatus("Could not sign in with ChatGPT: " + CodexTurnFailure.Sanitize(error.Message));
        }
        finally
        {
            _signingIn = false;
            NotifyAccount();
            if (AccountUsage is null && IsSignedInWithChatGpt) _ = RefreshAccountLimitsAsync();
        }
    }

    private void SetChatGptAccount(CodexAccount account)
    {
        _chatGptAccount = account;
        NotifyAccount();
    }

    private void NotifyAccount()
    {
        Changed(nameof(NeedsChatGptSignIn));
        Changed(nameof(ChatGptAccountLabel));
        Changed(nameof(ChatGptAccountHint));
    }
}
