using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record UserInputOption(string Label, string Description);
public sealed record UserInputQuestion(string Id, string Header, string Question, bool IsOther, bool IsSecret, IReadOnlyList<UserInputOption> Options);
public sealed record UserInputRequest(string ThreadId, bool IsBlocking, IReadOnlyList<UserInputQuestion> Questions)
{
    public static bool TryParse(AppServerRequest request, out UserInputRequest? parsed)
    {
        parsed = null;
        if (request.Method != "item/tool/requestUserInput" || request.Parameters.ValueKind != JsonValueKind.Object) return false;
        var p = request.Parameters;
        if (!Text(p, "threadId", out var thread) || !p.TryGetProperty("isBlocking", out var blocking) || blocking.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !p.TryGetProperty("questions", out var list) || list.ValueKind != JsonValueKind.Array) return false;
        var questions = new List<UserInputQuestion>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var q in list.EnumerateArray())
        {
            if (q.ValueKind != JsonValueKind.Object || !Text(q, "id", out var id) || !ids.Add(id)
                || !Text(q, "header", out var header) || !Text(q, "question", out var question)) return false;
            var options = new List<UserInputOption>();
            if (q.TryGetProperty("options", out var values) && values.ValueKind != JsonValueKind.Null)
            {
                if (values.ValueKind != JsonValueKind.Array) return false;
                foreach (var value in values.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.Object || !Text(value, "label", out var label) || !value.TryGetProperty("description", out var detail) || detail.ValueKind != JsonValueKind.String) return false;
                    options.Add(new(label, detail.GetString()!));
                }
            }
            if (q.TryGetProperty("isSecret", out var secret) && secret.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            questions.Add(new(id, header, question, Flag(q, "isOther"), Flag(q, "isSecret"), options));
        }
        if (questions.Count == 0) return false;
        parsed = new(thread, blocking.GetBoolean(), questions);
        return true;
    }

    public object Response(IReadOnlyDictionary<string, string> values)
    {
        if (values.Count != Questions.Count || Questions.Any(q => !values.TryGetValue(q.Id, out var v) || string.IsNullOrWhiteSpace(v)))
            throw new ArgumentException("Every question must have an answer.", nameof(values));
        foreach (var q in Questions)
            if (q.Options.Count > 0 && !q.IsOther && !q.Options.Any(o => o.Label == values[q.Id]))
                throw new ArgumentException("An answer is not an available option.", nameof(values));
        return new { answers = Questions.ToDictionary(q => q.Id, q => new { answers = new[] { values[q.Id] } }, StringComparer.Ordinal) };
    }

    private static bool Flag(JsonElement element, string key) => element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
    private static bool Text(JsonElement element, string key, out string result)
    {
        result = element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        return !string.IsNullOrWhiteSpace(result);
    }
}
