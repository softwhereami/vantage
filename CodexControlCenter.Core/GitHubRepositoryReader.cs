using System.Text.RegularExpressions;

namespace CodexControlCenter.Core;

public static class GitHubRepositoryReader
{
    public static void SetInteractiveProfile(System.Diagnostics.ProcessStartInfo command,string configDirectory)
    {
        command.UseShellExecute = false;
        GitHubVaultStore.ConfigureEnvironment(command.Environment,configDirectory,background:false);
    }

    public static string? ParseOrigin(string origin)
    {
        var match = Regex.Match(origin.Trim(),
            @"\A(?:https://(?:[^/@\s\\?#]+@)?github\.com(?::443)?/|git@github\.com:|ssh://(?:git@)?github\.com(?::22)?/)([a-z0-9_-]+)/([a-z0-9_.-]+)/?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        var repo = match.Groups[2].Value;
        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];
        return repo is "" or "." or ".." ? null : $"{match.Groups[1].Value}/{repo}";
    }

    public static async Task<string> ReadAsync(string directory, string ghPath,
        CancellationToken cancellationToken = default,string? profile = null)
    {
        var origin = await new GitService().RunAsync(directory, ["remote", "get-url", "origin"], cancellationToken);
        if (!origin.Succeeded || ParseOrigin(origin.Output) is not { } repo)
            return "No supported github.com origin found for this project.";

        async Task<string> ReadSection(string endpoint, string filter)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await GitService.RunProcessAsync(ghPath, directory,
                ["api", "--hostname", "github.com", "--method", "GET", endpoint, "--jq", filter],
                TimeSpan.FromSeconds(20), cancellationToken,gitHubProfile:profile);
            if (!result.Succeeded) return "Unavailable. Check GitHub sign-in, access and connectivity.";
            return string.IsNullOrWhiteSpace(result.Output) ? "None" : result.Output.Trim();
        }

        const string title = """ "#\(.number)  \(.title)" """;
        var pulls = await ReadSection($"repos/{repo}/pulls?state=open&per_page=5", ".[] |" + title);
        var issues = await ReadSection($"search/issues?q=repo:{repo}+is:issue+is:open&sort=created&per_page=5",
            ".items[] |" + title);
        var runs = await ReadSection($"repos/{repo}/actions/runs?per_page=5",
            """.workflow_runs[] | "\(.conclusion // .status)  \(.name) #\(.run_number)" """);
        return $"GitHub · {repo} · up to 5 per section\n\nOpen pull requests\n{pulls}"
            + $"\n\nOpen issues\n{issues}\n\nLatest workflow runs\n{runs}";
    }
}
