using System.Text.Json;
using System.Threading.Channels;

namespace CodexControlCenter.Core;

public sealed record CodexAccount(string? Type, string? Plan, string? Email, bool RequiresOpenAiAuth)
{
    public bool NeedsSignIn => Type is null && RequiresOpenAiAuth;
}

public sealed partial class CodexAppServerConnection
{
    public async Task<CodexAccount> ReadAccountAsync(CancellationToken token = default)
    {
        var result = await RequestAsync("account/read", new { refreshToken = false }, token);
        result.TryGetProperty("account", out var account);
        var type = Text(account, "type");
        return new CodexAccount(type.Length == 0 ? null : type, Text(account, "planType"), Text(account, "email"),
            Flag(result, "requiresOpenaiAuth"));
    }

    public async Task SignInWithChatGptAsync(Action<Uri, string?> showSignIn, bool useDeviceCode, CancellationToken token)
    {
        var completions = Channel.CreateBounded<JsonElement>(new BoundedChannelOptions(8)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        string? loginId = null;
        var finished = false;
        void Receive(string method, JsonElement payload)
        {
            if (method == "account/login/completed" && payload.ValueKind == JsonValueKind.Object)
                completions.Writer.TryWrite(payload);
        }
        void Lost() => completions.Writer.TryComplete(new IOException("The Codex sign-in process disconnected."));
        NotificationReceived += Receive;
        Disconnected += Lost;
        try
        {
            var login = await RequestAsync("account/login/start",
                new { type = useDeviceCode ? "chatgptDeviceCode" : "chatgpt" }, token);
            loginId = Text(login, "loginId");
            var code = useDeviceCode ? Text(login, "userCode") : null;
            if (loginId.Length == 0 || code is "" ||
                !TryGetChatGptLoginUrl(Text(login, useDeviceCode ? "verificationUrl" : "authUrl"), out var address))
                throw new InvalidDataException("Codex did not return a valid ChatGPT sign-in link.");
            token.ThrowIfCancellationRequested();
            showSignIn(address, code);
            while (true)
            {
                var response = await completions.Reader.ReadAsync(token);
                if (Text(response, "loginId") != loginId) continue;
                finished = true;
                if (!Flag(response, "success"))
                {
                    var reason = Text(response, "error");
                    throw new InvalidOperationException(reason.Length == 0 ? "ChatGPT did not complete sign-in." : reason);
                }
                return;
            }
        }
        finally
        {
            NotificationReceived -= Receive;
            Disconnected -= Lost;
            if (!finished && loginId is { Length: > 0 } && IsConnected)
            {
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await RequestAsync("account/login/cancel", new { loginId }, cancel.Token); }
                catch (Exception error) when (error is AppServerRpcException or OperationCanceledException or IOException or InvalidOperationException) { }
            }
        }
    }

    internal static bool TryGetChatGptLoginUrl(string value, out Uri address)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var result) && result.Scheme == Uri.UriSchemeHttps && result.IsDefaultPort &&
            result.UserInfo.Length == 0 && result.Host is "auth.openai.com" or "auth0.openai.com" or "chatgpt.com")
        {
            address = result;
            return true;
        }
        address = null!;
        return false;
    }
}
