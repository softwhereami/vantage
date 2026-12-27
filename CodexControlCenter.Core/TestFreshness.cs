using System.Text.RegularExpressions;

namespace CodexControlCenter.Core;

public sealed record RecordedTestRun(string Command, string WorkingDirectory, DateTimeOffset? StartedAt);

public static class TestFreshness
{
    private static readonly Regex TestCommand = new(@"(?:^|\s)(?:dotnet\s+test|npm\s+(?:run\s+)?test|pnpm\s+test|yarn\s+test|cargo\s+test|pytest|python(?:3)?\s+-m\s+pytest)(?:\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex ProjectTarget = new(@"^[a-zA-Z0-9_./\\-]+\.(?:slnx?|csproj)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static bool IsTestResult(ActivityEvent item)
    {
        if (item.Kind is not ("CommandExecution" or "Test") || item.Id.EndsWith(":started", StringComparison.Ordinal))
            return false;
        var lines = item.Detail.Split('\n', 3);
        return lines.Length >= 2 && (item.Kind == "Test" && item.Source == "Vantage" && item.TestRun is not null ||
            TestCommand.IsMatch(item.TestRun?.Command ?? lines[0].TrimEnd('\r'))) &&
            Regex.IsMatch(lines[1].TrimEnd('\r'), @"^Exit code: -?\d+$", RegexOptions.CultureInvariant);
    }

    // The caller establishes that both events belong to the selected chat and workspace.
    public static bool MayBeStale(ActivityEvent test, ActivityEvent edit) =>
        IsTestResult(test) && edit.Kind == "FileChange" && !edit.Id.EndsWith(":started", StringComparison.Ordinal) &&
        edit.Timestamp > (test.TestRun?.StartedAt ?? test.Timestamp);

    public static bool TryParseDotnetTest(string command, out string[] arguments)
    {
        arguments = [];
        if (command.Length > 1024 || command.Any(char.IsControl)) return false;
        var tokens = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length is < 2 or > 3 || tokens[0] != "dotnet" || tokens[1] != "test") return false;
        if (tokens.Length == 3)
        {
            // Only a local project or solution is accepted. Flags, shell syntax, and response files are excluded.
            var target = tokens[2];
            if (!ProjectTarget.IsMatch(target) || target.StartsWith('-') ||
                target.Split('/', '\\').Any(segment => segment == "..") || Path.IsPathRooted(target)) return false;
        }
        arguments = tokens[1..];
        return true;
    }
}
