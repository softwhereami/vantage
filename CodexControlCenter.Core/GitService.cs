using System.Diagnostics;
using System.Text;

namespace CodexControlCenter.Core;

public sealed record GitCommandResult(int ExitCode, string Output, string Error)
{
    public bool Succeeded => ExitCode == 0;
}

public sealed class GitService
{
    private const string OutputTruncated = "\n… output truncated";

    public async Task<GitRepositoryStatus> ReadRepositoryStatusAsync(string directory,
        CancellationToken cancellationToken = default)
    {
        var root = await RunAsync(directory, ["rev-parse", "--show-toplevel"], cancellationToken);
        if (!root.Succeeded) throw new InvalidOperationException(root.Error.Trim());
        var repository = root.Output.TrimEnd('\r', '\n');
        var status = await RunProcessAsync("git", repository, ["--no-optional-locks", "-c", "core.fsmonitor=false",
            "status", "--porcelain=v1", "--branch", "-z", "--untracked-files=all"], TimeSpan.FromSeconds(60),
            cancellationToken, maximumOutputCharacters: 4 * 1024 * 1024);
        if (!status.Succeeded) throw new InvalidOperationException(status.Error.Trim());
        var truncated = status.Output.EndsWith(OutputTruncated, StringComparison.Ordinal);
        return GitRepositoryStatus.Parse(repository, status.Output, truncated);
    }

    public async Task<string> StatusAsync(string directory, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directory)) return "Project directory is unavailable.";
        var root = await RunAsync(directory, ["rev-parse", "--show-toplevel"], cancellationToken);
        if (!root.Succeeded) return "This project is not a Git repository.";
        var status = await RunAsync(directory, ["--no-optional-locks", "-c", "core.fsmonitor=false",
            "status", "--short", "--branch"], cancellationToken);
        var recent = await RunAsync(directory,
            ["log", "-5", "--date=iso-strict", "--pretty=format:%h  %ad  %s"], cancellationToken);
        return $"Repository: {root.Output.Trim()}\n\n{status.Output.Trim()}\n\nRecent commits:\n{recent.Output.Trim()}";
    }

    public Task<GitCommandResult> RunAsync(string directory, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default) => RunProcessAsync("git", directory,
        arguments, TimeSpan.FromSeconds(60), cancellationToken);

    public static async Task<GitCommandResult> RunProcessAsync(string executable, string directory,
        IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default,
        int maximumOutputCharacters = 64 * 1024, string? gitHubProfile = null)
    {
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        process.StartInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (gitHubProfile is not null)
            GitHubVaultStore.ConfigureEnvironment(process.StartInfo.Environment,gitHubProfile,background:true);
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var output = DrainAsync(process.StandardOutput, maximumOutputCharacters, deadline.Token);
        var error = DrainAsync(process.StandardError, 64 * 1024, deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            return new GitCommandResult(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (cancellationToken.IsCancellationRequested) throw;
            return new GitCommandResult(-1, "", "The command timed out.");
        }
    }

    private static async Task<string> DrainAsync(StreamReader reader, int maximumCharacters, CancellationToken cancellationToken)
    {
        var truncated = false;
        var result = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer, cancellationToken)) > 0)
        {
            var written = Math.Min(count, maximumCharacters - result.Length);
            result.Append(buffer, 0, written);
            truncated |= written < count;
        }
        if (truncated) result.Append(OutputTruncated);
        return result.ToString();
    }
}
