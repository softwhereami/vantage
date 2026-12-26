using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record CodexTurnFailure(string Reason, bool SignInRequired)
{
    public static CodexTurnFailure? Read(JsonElement envelope)
    {
        if (envelope.ValueKind != JsonValueKind.Object || !envelope.TryGetProperty("error", out var error) ||
            error.ValueKind != JsonValueKind.Object) return null;
        var reason = ReadText(error, "message");
        var extra = ReadText(error, "additionalDetails");
        error.TryGetProperty("codexErrorInfo", out var info);
        var code = info.ValueKind == JsonValueKind.String ? info.GetString() : null;
        var signIn = code == "unauthorized" || info.ValueKind == JsonValueKind.Object && info.EnumerateObject()
            .Any(entry => entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("httpStatusCode", out var status)
                && status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var number) && number == 401);
        if (reason.Length == 0)
            reason = signIn ? "Codex could not authenticate." : code switch
            {
                "modelNotFound" => "The selected model is unavailable to this Codex account.",
                "usageLimitExceeded" => "This Codex account has reached its usage limit.",
                "rateLimitExceeded" => "Codex reached a rate limit.",
                _ => "Codex reported a failure without a reason."
            };
        if (extra.Length > 0 && !reason.Contains(extra, StringComparison.Ordinal)) reason += "\n\n" + extra;
        return new CodexTurnFailure(Sanitize(reason), signIn);
    }

    public static string Sanitize(string text) => SessionExporter.Redact(ActivityText.Clean(text, 4000));

    private static string ReadText(JsonElement value, string property) =>
        value.TryGetProperty(property, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString()?.Trim() ?? "" : "";
}
