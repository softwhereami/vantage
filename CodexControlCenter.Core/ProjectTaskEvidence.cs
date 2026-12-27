using System.Text.Json;

namespace CodexControlCenter.Core;

// This is evidence reported by a local process, not proof that it created a file.
public static class ProjectTaskEvidence
{
    public const string OutputMarker = "\n\nProcess output\n";

    public static string Command(string executable, IReadOnlyList<string> args)
    {
        var name = Path.GetFileNameWithoutExtension(executable);
        var isDotnet = name.Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        var first = isDotnet ? "dotnet" : JsonSerializer.Serialize(executable);
        return SessionExporter.Redact(first + string.Concat(args.Select(arg => " " +
            (arg.Length > 0 && !arg.Any(char.IsWhiteSpace) && !arg.Contains('"') ? arg : JsonSerializer.Serialize(arg)))));
    }

    public static string Detail(string command, int exitCode, string stdout, string stderr)
    {
        var output = SessionExporter.Redact(stdout + (stderr.Length == 0 ? "" : "\n" + stderr));
        const int limit = 12000;
        if (output.Length > limit) output = output[..limit] + "\n[output truncated]";
        return $"{command}\nExit code: {exitCode}" + OutputMarker + output;
    }

    public static string? Output(ActivityEvent item)
    {
        if (item.Kind is not ("Build" or "Test") || item.Source != "Vantage" || item.TestRun is null) return null;
        var at = item.Detail.IndexOf(OutputMarker, StringComparison.Ordinal);
        return at < 0 ? null : item.Detail[(at + OutputMarker.Length)..];
    }
}
