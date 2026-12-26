using System.Text.RegularExpressions;

namespace CodexControlCenter.Core;

public static class RecordedFileUndo
{
    private static readonly Regex Header = new(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@(?: .*)?$",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static string PreviewReverse(string diff) => string.Join("\n",
        diff.ReplaceLineEndings("\n").Split('\n').SkipWhile(line => !line.StartsWith("@@ ", StringComparison.Ordinal))
            .Select(line =>
            {
                if (Header.Match(line) is { Success: true } hunk)
                {
                    var oldRange = hunk.Groups[2].Success ? hunk.Groups[1].Value + "," + hunk.Groups[2].Value : hunk.Groups[1].Value;
                    var newRange = hunk.Groups[4].Success ? hunk.Groups[3].Value + "," + hunk.Groups[4].Value : hunk.Groups[3].Value;
                    return $"@@ -{newRange} +{oldRange} @@";
                }
                if (line.StartsWith('+')) return "-" + line[1..];
                if (line.StartsWith('-')) return "+" + line[1..];
                return line;
            }));

    // Accept only a complete unified patch for an existing text file.
    public static bool TryCreate(string current, string diff, out string restored, out string error)
    {
        restored = "";
        error = "This recorded change is not a supported complete single-file text diff.";
        if (diff.Length > 1_000_000 || current.Length > 5_000_000) return false;
        var eol = current.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (current.Length > 0 && !current.EndsWith('\n') || diff.Contains("[redacted]", StringComparison.OrdinalIgnoreCase))
            return false;
        var normalized = current.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalized.Contains('\r') || (eol == "\r\n" && current.Replace("\r\n", "", StringComparison.Ordinal).Contains('\n')))
            return false;
        var lines = normalized.Split('\n').ToList();
        lines.RemoveAt(lines.Count - 1);
        var patch = diff.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var hunks = new List<(int Index, List<string> Before, List<string> After)>();
        var i = 0;
        if (i < patch.Length && patch[i].StartsWith("diff --git ", StringComparison.Ordinal))
        {
            i++;
            if (i < patch.Length && patch[i].StartsWith("index ", StringComparison.Ordinal)) i++;
        }
        if (i < patch.Length && patch[i].StartsWith("--- ", StringComparison.Ordinal))
        {
            if (patch[i].Contains("/dev/null", StringComparison.Ordinal) || i + 1 >= patch.Length ||
                !patch[i + 1].StartsWith("+++ ", StringComparison.Ordinal) ||
                patch[i + 1].Contains("/dev/null", StringComparison.Ordinal)) return false;
            i += 2;
        }
        long delta = 0;
        long previousEnd = 0;
        while (i < patch.Length)
        {
            if (i == patch.Length - 1 && patch[i] == "") break;
            var match = Header.Match(patch[i++]);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out var oldStart) ||
                !int.TryParse(match.Groups[3].Value, out var newStart)) return false;
            int Count(int group) => !match.Groups[group].Success ? 1 :
                int.TryParse(match.Groups[group].Value, out var count) ? count : -1;
            var oldCount = Count(2);
            var newCount = Count(4);
            if (oldCount < 0 || newCount < 0 || oldStart < (oldCount == 0 ? 0 : 1) ||
                newStart < (newCount == 0 ? 0 : 1)) return false;
            long oldIndex = oldCount == 0 ? oldStart : oldStart - 1;
            long newIndex = newCount == 0 ? newStart : newStart - 1;
            if (oldIndex < previousEnd || newIndex != oldIndex + delta || newIndex + newCount > lines.Count)
                return false;
            var before = new List<string>();
            var after = new List<string>();
            var changed = false;
            while (i < patch.Length && !patch[i].StartsWith("@@ ", StringComparison.Ordinal))
            {
                var line = patch[i++];
                if (line.Length == 0)
                {
                    if (i == patch.Length) break;
                    return false;
                }
                if (line[0] is not (' ' or '+' or '-')) return false;
                if (line[0] != '+') before.Add(line[1..]);
                if (line[0] != '-') after.Add(line[1..]);
                changed |= line[0] != ' ';
                if (before.Count > oldCount || after.Count > newCount) return false;
            }
            if (!changed || before.Count != oldCount || after.Count != newCount) return false;
            var index = (int)newIndex;
            if (!lines.Skip(index).Take(newCount).SequenceEqual(after, StringComparer.Ordinal))
            {
                error = "The file no longer matches the recorded change at its exact position.";
                return false;
            }
            hunks.Add((index, before, after));
            previousEnd = oldIndex + oldCount;
            delta += (long)newCount - oldCount;
        }
        if (hunks.Count == 0) return false;
        foreach (var hunk in hunks.AsEnumerable().Reverse())
        {
            lines.RemoveRange(hunk.Index, hunk.After.Count);
            lines.InsertRange(hunk.Index, hunk.Before);
        }
        restored = lines.Count == 0 ? "" : string.Join(eol, lines) + eol;
        error = "";
        return true;
    }
}
