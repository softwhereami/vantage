using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexControlCenter.Core;

public sealed record VaultGitHubLink(string Repository, string Prefix, string Commit, string Tree, string Name, bool IsFolder);
public sealed record VaultGitHubFile(string Path, string Sha, long Size);

public sealed partial class GitHubVaultStore(string ghExecutable)
{
    private const int MaxFiles = 400;
    private const long MaxFileBytes = 32 * 1024 * 1024;
    private const long MaxTotalBytes = 100 * 1024 * 1024;
    private const string EmptyBranch = ".vault-empty";
    public static string ConfigDirectory => Path.Combine(CodexPaths.AppData, "vault-github");

    public ProcessStartInfo SignInCommand()
    {
        Directory.CreateDirectory(ConfigDirectory);
        var command = NewCommand(false);
        foreach (var argument in new[] { "auth", "login", "--hostname", "github.com", "--web", "--git-protocol", "https", "--clipboard" })
            command.ArgumentList.Add(argument);
        return command;
    }

    public async Task<VaultGitHubLink> PublishAsync(string repositoryUrl, string sourcePath, CancellationToken token = default)
    {
        var repository = ParseRepository(repositoryUrl);
        var repo = await RequirePrivateAsync(repository, token);
        var branch = RequiredText(repo, "default_branch");
        var files = ReadSource(sourcePath);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourcePath)));
        var prefix = $"vault/{DateTimeOffset.UtcNow:yyyyMMdd}-{Guid.NewGuid():N}";
        var url = "repos/" + repository;
        var reference = url + "/git/ref/heads/" + Uri.EscapeDataString(branch);
        string parent;
        try { parent = RequiredSha((await ApiAsync(reference, token)).GetProperty("object"), "sha"); }
        catch (GitHubVaultException error) when (error.Status is 404 or 409)
        {
            await RequirePrivateAsync(repository, token);
            await ApiAsync(url + "/contents/" + prefix + "/.vault-start", token, "PUT", new
            { message = "Initialize Vault storage", content = Convert.ToBase64String("Vault snapshot"u8.ToArray()) });
            parent = RequiredSha((await ApiAsync(reference, token)).GetProperty("object"), "sha");
        }

        var entries = new List<object>(files.Count);
        foreach (var item in files)
        {
            token.ThrowIfCancellationRequested();
            var data = item.Source is null ? Array.Empty<byte>() : await ReadLocalFileAsync(item.Source, token);
            var response = await ApiAsync(url + "/git/blobs", token, "POST", new { content = Convert.ToBase64String(data), encoding = "base64" });
            var sha = RequiredSha(response, "sha");
            if (sha != GitBlobSha(data)) throw new IOException("GitHub returned a different file checksum.");
            entries.Add(new { path = item.Relative, mode = "100644", type = "blob", sha });
        }
        var sourceTree = RequiredSha(await ApiAsync(url + "/git/trees", token, "POST", new { tree = entries }), "sha");
        var baseTree = RequiredSha((await ApiAsync(url + "/git/commits/" + parent, token)).GetProperty("tree"), "sha");
        var fullTree = RequiredSha(await ApiAsync(url + "/git/trees", token, "POST", new
        {
            base_tree = baseTree,
            tree = new[] { new { path = prefix + "/files", mode = "040000", type = "tree", sha = sourceTree } }
        }), "sha");
        var commit = RequiredSha(await ApiAsync(url + "/git/commits", token, "POST", new
        { message = $"Save Vault snapshot: {name}", tree = fullTree, parents = new[] { parent } }), "sha");
        await RequirePrivateAsync(repository, token);
        await ApiAsync(url + "/git/refs/heads/" + Uri.EscapeDataString(branch), token, "PATCH", new { sha = commit, force = false });
        var updated = RequiredSha((await ApiAsync(reference, token)).GetProperty("object"), "sha");
        if (updated != commit) throw new IOException("Could not confirm the new Vault commit on the branch. Local data was kept.");
        return new(repository, prefix + "/files", commit, sourceTree, name, Directory.Exists(sourcePath));
    }

    public async Task<IReadOnlyList<VaultGitHubFile>> ListAsync(VaultGitHubLink link, CancellationToken token = default)
    {
        VerifyLink(link);
        await RequirePrivateAsync(link.Repository, token);
        var tree = await ApiAsync($"repos/{link.Repository}/git/trees/{link.Tree}?recursive=1", token);
        if (tree.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True)
            throw new IOException("The linked Vault tree is too large to display.");
        var files = new List<VaultGitHubFile>();
        foreach (var item in tree.GetProperty("tree").EnumerateArray())
        {
            if (RequiredText(item, "type") != "blob" || RequiredText(item, "mode") != "100644") continue;
            var path = RequiredText(item, "path");
            if (!ValidRelativePath(path)) throw new InvalidDataException("The linked Vault contains an unsafe path.");
            if (Path.GetFileName(path) == EmptyBranch) continue;
            files.Add(new(path, RequiredSha(item, "sha"), item.GetProperty("size").GetInt64()));
            if (files.Count > MaxFiles) throw new IOException("The linked Vault contains more than 400 files.");
        }
        return files;
    }

    public async Task<byte[]> ReadAsync(VaultGitHubLink link, VaultGitHubFile file, CancellationToken token = default)
    {
        VerifyLink(link);
        if (!ValidRelativePath(file.Path) || !CommitSha().IsMatch(file.Sha) || file.Size is < 0 or > MaxFileBytes)
            throw new InvalidDataException("This Vault file is too large or has an invalid link.");
        var result = await ApiAsync($"repos/{link.Repository}/git/blobs/{file.Sha}", token);
        if (RequiredText(result, "encoding") != "base64") throw new InvalidDataException("GitHub returned an unsupported file format.");
        var encoded = RequiredText(result, "content");
        if (encoded.Length > MaxFileBytes * 2) throw new IOException("The linked file is too large.");
        var bytes = Convert.FromBase64String(encoded);
        if (bytes.LongLength != file.Size || GitBlobSha(bytes) != file.Sha)
            throw new IOException("The linked Vault file failed its checksum.");
        return bytes;
    }

    internal static string ParseRepository(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var url) || url.Scheme != "https" || url.Host != "github.com" ||
            !url.IsDefaultPort || url.UserInfo.Length > 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
            throw new InvalidDataException("Enter the HTTPS URL of a private GitHub repository.");
        var name = url.AbsolutePath.Trim('/');
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (!RepositoryName().IsMatch(name) || name.Split('/')[1] is "." or "..")
            throw new InvalidDataException("Enter the repository’s main GitHub URL.");
        return name;
    }

    private static void VerifyLink(VaultGitHubLink link)
    {
        if (!RepositoryName().IsMatch(link.Repository) || !CommitSha().IsMatch(link.Tree) || !CommitSha().IsMatch(link.Commit) ||
            !ValidRelativePath(link.Prefix) || !link.Prefix.StartsWith("vault/", StringComparison.Ordinal))
            throw new InvalidDataException("This GitHub Vault link is invalid.");
    }

    private static List<(string Relative, string? Source)> ReadSource(string source)
    {
        var path = Path.GetFullPath(source);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Vault export cannot follow a linked file or folder.");
        if (File.Exists(path))
        {
            if (!ValidRelativePath(Path.GetFileName(path))) throw new IOException("The selected file name cannot be exported.");
            return [(Path.GetFileName(path), path)];
        }
        var folders = new Queue<string>([path]);
        var files = new List<(string, string?)>();
        var scanned = 0;
        long bytes = 0;
        while (folders.TryDequeue(out var folder))
        {
            var empty = true;
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
            {
                if (++scanned > MaxFiles) throw new IOException("Select a smaller Vault branch. This upload supports 400 entries.");
                var name = Path.GetFileName(entry);
                if (name is ".git" or ".vault-link.json" || name.EndsWith(".vault-link.json", StringComparison.OrdinalIgnoreCase)) continue;
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Vault export cannot follow a linked file or folder.");
                empty = false;
                if ((attributes & FileAttributes.Directory) != 0) { folders.Enqueue(entry); continue; }
                var size = new FileInfo(entry).Length;
                bytes += size;
                if (size > MaxFileBytes || bytes > MaxTotalBytes) throw new IOException("Vault GitHub uploads support 32 MB per file and 100 MB per snapshot.");
                var relative = Path.GetRelativePath(path, entry).Replace('\\', '/');
                if (!ValidRelativePath(relative)) throw new IOException("A Vault path cannot be exported.");
                files.Add((relative, entry));
            }
            if (empty)
            {
                var relative = Path.GetRelativePath(path, folder).Replace('\\', '/');
                files.Add((relative == "." ? EmptyBranch : relative + "/" + EmptyBranch, null));
            }
        }
        return files;
    }

    private static bool ValidRelativePath(string path) => path.Length is > 0 and < 1000 && path.Split('/').All(part =>
        part.Length > 0 && part is not ("." or "..") && !part.Contains('\\') &&
        part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && part == part.TrimEnd('.', ' '));

    private static async Task<byte[]> ReadLocalFileAsync(string path, CancellationToken token)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        if (file.Length > MaxFileBytes) throw new IOException("This file exceeds the Vault upload limit.");
        var data = new byte[(int)file.Length];
        await file.ReadExactlyAsync(data, token);
        return data;
    }

    internal static string GitBlobSha(byte[] data)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(Encoding.ASCII.GetBytes($"blob {data.LongLength}\0"));
        sha.AppendData(data);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private async Task<JsonElement> RequirePrivateAsync(string repository, CancellationToken token)
    {
        var repo = await ApiAsync("repos/" + repository, token);
        if (!repo.TryGetProperty("private", out var secret) || secret.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("Vault uploads and links require a private repository.");
        return repo;
    }

    private ProcessStartInfo NewCommand(bool background)
    {
        var command = new ProcessStartInfo(ghExecutable) { UseShellExecute = false, CreateNoWindow = background,
            RedirectStandardOutput = background, RedirectStandardError = background, RedirectStandardInput = background };
        ConfigureEnvironment(command.Environment, ConfigDirectory, background);
        return command;
    }

    internal static void ConfigureEnvironment(IDictionary<string, string?> environment, string configDirectory, bool background)
    {
        environment["GH_CONFIG_DIR"] = configDirectory;
        foreach (var key in new[] { "GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN", "GH_REPO", "GH_HOST" })
            environment.Remove(key);
        if (background) environment["GH_PROMPT_DISABLED"] = "1";
        else environment.Remove("GH_PROMPT_DISABLED");
    }

    private async Task<JsonElement> ApiAsync(string endpoint, CancellationToken token, string? method = null, object? data = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var command = NewCommand(true);
        foreach (var arg in new[] { "api", "--hostname", "github.com", endpoint }) command.ArgumentList.Add(arg);
        if (method is not null) { command.ArgumentList.Add("--method"); command.ArgumentList.Add(method); }
        if (data is not null) { command.ArgumentList.Add("--input"); command.ArgumentList.Add("-"); }
        using var proc = Process.Start(command) ?? throw new IOException("Could not open GitHub CLI.");
        try
        {
            var response = proc.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = proc.StandardError.ReadToEndAsync(deadline.Token);
            if (data is not null) await JsonSerializer.SerializeAsync(proc.StandardInput.BaseStream, data, cancellationToken: deadline.Token);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(deadline.Token);
            var text = await response;
            var details = await error;
            if (proc.ExitCode != 0)
            {
                var status = HttpStatus().Match(details);
                throw new GitHubVaultException(status.Success ? int.Parse(status.Groups[1].Value) : 0);
            }
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        finally { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
    }

    private static string RequiredText(JsonElement value, string name) => value.GetProperty(name).GetString()
        ?? throw new InvalidDataException("GitHub returned an invalid Vault response.");

    private static string RequiredSha(JsonElement value, string field)
    {
        var sha = RequiredText(value, field);
        return CommitSha().IsMatch(sha) ? sha : throw new InvalidDataException("GitHub returned an invalid object checksum.");
    }

    private sealed class GitHubVaultException(int status) : IOException(status == 0
        ? "GitHub CLI is unavailable or you need to sign in from the Vault." : $"GitHub refused the Vault operation (HTTP {status}).")
    { public int Status => status; }

    [GeneratedRegex("^[A-Za-z0-9-]{1,39}/[A-Za-z0-9_.-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryName();

    [GeneratedRegex("^[a-f0-9]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex CommitSha();

    [GeneratedRegex(@"\(HTTP (\d{3})\)", RegexOptions.CultureInvariant)]
    private static partial Regex HttpStatus();
}
