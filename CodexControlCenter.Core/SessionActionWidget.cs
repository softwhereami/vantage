using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record SessionActionWidget(
    string Kind, string Title, string Target, string Text,
    string Policy, IReadOnlyList<string> Choices, IReadOnlyList<string> Paths)
{
    public const string Fence = "control-center-widget";
    public const int MaximumManifestLength = 8192;

    public static IReadOnlyList<(int Index, SessionActionWidget Widget)> ParseMessage(string message) =>
        CanContainProposals(message)
            ? FindProposals(message.ReplaceLineEndings("\n").Split('\n')).Select(match => (match.Start, match.Widget)).ToArray()
            : [];

    public static string DisplayMessage(string message)
    {
        if (!CanContainProposals(message)) return message;
        var lines = message.ReplaceLineEndings("\n").Split('\n');
        var matches = FindProposals(lines);
        if (matches.Count == 0) return message;
        var kept = new List<string>(lines.Length);
        var cursor = 0;
        foreach (var match in matches)
        {
            kept.AddRange(lines[cursor..match.Start]);
            cursor = match.End + 1;
        }
        kept.AddRange(lines[cursor..]);
        var display = string.Join('\n', kept).Trim();
        return display.Length > 0 ? display : "Session widget proposal";
    }

    private static bool CanContainProposals(string message) =>
        message.Length <= 200_000 && message.Contains(Fence, StringComparison.Ordinal);

    private static List<(int Start, int End, SessionActionWidget Widget)> FindProposals(string[] lines)
    {
        var result = new List<(int, int, SessionActionWidget)>();
        var marker = "";
        var start = -1;
        for (var index = 0; index < lines.Length && result.Count < 6; index++)
        {
            var line = lines[index].Trim();
            if (marker.Length == 0)
            {
                if (line.Length < 3 || line[0] is not ('`' or '~')) continue;
                var count = line.TakeWhile(character => character == line[0]).Count();
                if (count < 3) continue;
                marker = line[..count];
                start = lines[index].TrimEnd() == "```" + Fence ? index : -1;
            }
            else if (line.Length >= marker.Length && line.All(character => character == marker[0]))
            {
                if (start >= 0 && TryParse(string.Join('\n', lines[(start + 1)..index]), out var widget))
                    result.Add((start, index, widget!));
                marker = "";
            }
        }
        return result;
    }

    public static bool TryParse(string json, out SessionActionWidget? widget)
    {
        widget = null;
        if (json.Length > MaximumManifestLength) return false;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
                if (!fields.TryAdd(property.Name, property.Value)) return false;

            if (!fields.Remove("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var number) || number != 1) return false;
            var kind = ReadString("kind", 40);
            var title = ReadString("title", 180);
            if (title.Length == 0) return false;
            var target = "";
            var text = "";
            var policy = "";
            IReadOnlyList<string> choices = [];
            IReadOnlyList<string> paths = [];

            switch (kind)
            {
                case "create-goal":
                    break;
                case "create-task":
                case "test-reference":
                    target = ReadString("target", 240);
                    if (target.Length == 0) return false;
                    break;
                case "complete-item":
                    target = ReadString("target", 240);
                    policy = fields.ContainsKey("policy") ? ReadString("policy", 12) : "completed";
                    if (target.Length == 0 || policy is not ("completed" or "reopen")) return false;
                    break;
                case "review-filter":
                    target = ReadString("target", 4);
                    if (target is not ("turn" or "all")) return false;
                    break;
                case "skill-policy":
                    target = ReadString("target", 512);
                    policy = ReadString("policy", 12);
                    if (target.Length == 0 || policy is not ("once" or "always" or "when-needed" or "off")) return false;
                    break;
                case "question":
                    choices = ReadList("choices", 6, 240);
                    if (choices.Count < 2) return false;
                    break;
                case "check-files":
                case "open-files":
                case "artifact-locations":
                    paths = ReadList("paths", 10, 512);
                    if (paths.Count == 0) return false;
                    break;
                case "checklist":
                    choices = ReadList("choices", 10, 240);
                    paths = fields.ContainsKey("paths") ? ReadList("paths", 10, 512) : [];
                    target = fields.ContainsKey("target") ? ReadString("target", 240) : "";
                    if (choices.Count == 0) return false;
                    break;
                case "reproduction":
                    target = ReadString("target", 240);
                    text = ReadString("text", 1000, multiline: true);
                    if (target.Length == 0 || text.Length == 0) return false;
                    break;
                case "measurement":
                    target = fields.ContainsKey("target") ? ReadString("target", 240) : "";
                    paths = fields.ContainsKey("paths") ? ReadList("paths", 10, 512) : [];
                    text = fields.ContainsKey("text") ? ReadString("text", 1000, multiline: true) : "";
                    if (text.Length == 0 && target.Length == 0 && paths.Count == 0) return false;
                    break;
                case "checkpoint":
                    text = fields.ContainsKey("text") ? ReadString("text", 1000, multiline: true) : "";
                    break;
                default:
                    return false;
            }
            if (fields.Count != 0) return false;
            widget = new(kind, title, target, text, policy, choices, paths);
            return true;

            string ReadString(string key, int limit, bool multiline = false)
            {
                if (!fields.Remove(key, out var entry)) throw new JsonException();
                return BoundedString(entry, limit, multiline);
            }

            IReadOnlyList<string> ReadList(string key, int limit, int itemLimit)
            {
                if (!fields.Remove(key, out var entry) || entry.ValueKind != JsonValueKind.Array ||
                    entry.GetArrayLength() > limit) throw new JsonException();
                var values = entry.EnumerateArray().Select(value => BoundedString(value, itemLimit, false)).ToArray();
                if (values.Any(string.IsNullOrWhiteSpace) || values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length)
                    throw new JsonException();
                return values;
            }
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static string BoundedString(JsonElement value, int limit, bool multiline)
    {
        if (value.ValueKind != JsonValueKind.String) throw new JsonException();
        var text = value.GetString()!;
        if (text.Length > limit || text.Any(character => char.IsControl(character) &&
            !(multiline && character is '\r' or '\n' or '\t'))) throw new JsonException();
        return text.Trim();
    }
}
