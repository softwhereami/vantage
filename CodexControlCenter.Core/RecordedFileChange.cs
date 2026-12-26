using System.Globalization;
using System.Text.RegularExpressions;

namespace CodexControlCenter.Core;

public sealed partial record RecordedFileChange(string Path, int Line, string Diff, int Added, int Removed, bool IsUpdate)
{
    public string AddLabel => Added == 0 ? "" : $"+{Added}";
    public string RemoveLabel => Removed == 0 ? "" : $"-{Removed}";
    private int PathSeparator => Math.Max(Path.LastIndexOf('/'), Path.LastIndexOf('\\'));
    public string DirectoryLabel => Path[..(PathSeparator + 1)];
    public string FileLabel => Path[(PathSeparator + 1)..];
    public bool CanPreviewUndo => IsUpdate && HunkLine().IsMatch(Diff);

    public static IReadOnlyList<RecordedFileChange> From(ActivityEvent item)
    {
        if (item.Kind != "FileChange" || item.Id.EndsWith(":started", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(item.Detail)) return [];
        var result = new List<RecordedFileChange>();
        foreach (var entry in item.Detail.ReplaceLineEndings("\n").Split("\n\n"))
        {
            var parts = entry.Split('\n', 2);
            var header = EntryHeader().Match(parts[0]);
            if (!header.Success) continue;
            var diff = parts.Length > 1 ? parts[1] : "";
            var line = 1;
            var hunk = HunkLine().Match(diff);
            if (hunk.Success && int.TryParse(hunk.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var found))
                line = Math.Max(1, found);
            var adds = 0;
            var removes = 0;
            var insideHunk = false;
            foreach (var changed in diff.Split('\n'))
            {
                if (changed.StartsWith("@@ ", StringComparison.Ordinal)) { insideHunk = true; continue; }
                if (!insideHunk || changed.Length == 0) continue;
                if (changed[0] == '+') adds++;
                if (changed[0] == '-') removes++;
            }
            var operation = header.Groups[1].Value.ToLowerInvariant();
            result.Add(new(header.Groups[2].Value, line, diff, adds, removes, operation is "update" or "updated" or "modify"));
        }
        return result;
    }

    [GeneratedRegex(@"^(add|delete|update|change|modify|create|remove|rename|added|updated|deleted) (.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex EntryHeader();

    [GeneratedRegex(@"(?m)^@@ -[0-9,]+ \+([0-9]+)")]
    private static partial Regex HunkLine();
}
