using System.Text.RegularExpressions;

namespace CodexControlCenter.Core;

public sealed record ReportedArtifact(string Path, ActivityEvent Source);

public static partial class ReportedArtifacts
{
    public static IReadOnlyList<ReportedArtifact> Extract(IEnumerable<ActivityEvent> events)
    {
        var results = new List<ReportedArtifact>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in events.OrderByDescending(item => item.Timestamp))
        {
            var source = item.Kind == "AgentMessage" ? item.Detail : ProjectTaskEvidence.Output(item);
            if (source is null) continue;
            foreach (Match match in PathPattern().Matches(source))
            {
                var reference = match.Groups["markdown"].Success ? match.Groups["markdown"].Value : match.Value;
                var path = Uri.UnescapeDataString(reference);
                if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile && !uri.IsUnc)
                    path = uri.LocalPath;
                var withoutDrive = path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
                    path[2] is '/' or '\\' ? path[2..] : path;
                if (withoutDrive.Contains(':') || path.StartsWith("//") || path.StartsWith(@"\\") ||
                    path.Any(char.IsControl)) continue;
                if (item.Kind is "Build" or "Test")
                {
                    try
                    {
                        if (!Path.IsPathFullyQualified(item.TestRun!.WorkingDirectory)) continue;
                        path = Path.GetFullPath(path, item.TestRun.WorkingDirectory);
                        var relative = Path.GetRelativePath(item.TestRun.WorkingDirectory,path);
                        if (Path.IsPathRooted(relative) || relative == ".." ||
                            relative.StartsWith(".." + Path.DirectorySeparatorChar,StringComparison.Ordinal)) continue;
                    }
                    catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { continue; }
                }
                if (!seen.Add(path.Replace('\\', '/'))) continue;
                results.Add(new ReportedArtifact(path, item));
            }
        }
        return results;
    }

    private const string Extension = """(?:jar|zip|png|jpe?g|gif|webp|bmp|pdf|html|txt|md)""";

    private const string DirectPathStart = """(?<![\w.@+%:/\\-])(?:[A-Za-z]:[\\/](?:[\w.@+%-]+[\\/])*|(?:\.{1,2}[\\/])?(?:[\w.@+%-]+[\\/])+)""";

    [GeneratedRegex("""\]\(<?(?<markdown>[^<>\r\n)]+\.""" + Extension + """)>?\)|""" + DirectPathStart +
        """[\w.@+%-]+\.""" + Extension + """(?![\w./\\-])|(?<![\w.@+%:/\\-])[\w.@+%-]+\.(?:jar|zip|png|jpe?g|pdf)(?![\w./\\-])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PathPattern();
}
