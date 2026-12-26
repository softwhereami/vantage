using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;

namespace CodexControlCenter.Core;

public sealed record SkillPackageFile(string Path, long Bytes, string Sha256);
public sealed record SkillPackageReview(string Source, string Destination, IReadOnlyList<SkillPackageFile> Files);

public static partial class SkillPackageInstaller
{
    private const long MaxBytes = 60 * 1024 * 1024;
    private const int MaxFiles = 2000;
    private static readonly HttpClient Download = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(45) };
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".github", "node_modules", ".gitmodules" };

    public static async Task<IReadOnlyList<string>> InstallAsync(string input, bool remote, Func<SkillPackageReview,bool> review)
    {
        var destination = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agents", "skills");
        return await InstallToAsync(input, remote, destination, review ?? throw new ArgumentNullException(nameof(review)));
    }

    internal static async Task<IReadOnlyList<string>> InstallToAsync(string input, bool remote, string destination, Func<SkillPackageReview,bool>? review = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var stage = Directory.CreateTempSubdirectory("ccc-skill-");
        try
        {
            string source;
            if (remote)
            {
                var archive = Path.Combine(stage.FullName, "source.zip");
                await DownloadArchiveAsync(GitHubArchive(input), archive, timeout.Token);
                source = ExtractArchive(archive, stage.CreateSubdirectory("files").FullName);
            }
            else
            {
                var path = Path.GetFullPath(input);
                source = Directory.Exists(path) ? path : Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase)
                    ? ExtractArchive(path, stage.CreateSubdirectory("files").FullName)
                    : Path.GetFileName(path).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                        ? Path.GetDirectoryName(path)! : throw new InvalidDataException("Choose a ZIP, a skill folder, or a SKILL.md file.");
            }
            var skills = FindSkills(source);
            if (skills.Count == 0) throw new InvalidDataException("This package does not contain a valid SKILL.md.");
            var files = PackageFiles(skills);
            var origin = remote ? GitHubArchive(input).AbsoluteUri : Path.GetFullPath(input);
            if (review != null && !review(new(origin,destination,files.AsReadOnly()))) return [];
            Directory.CreateDirectory(destination);
            var installStage = Path.Combine(destination, ".ccc-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(installStage);
            try
            {
                foreach (var (name, folder) in skills)
                {
                    var target = Path.Combine(destination, name);
                    if (Directory.Exists(target) || File.Exists(target)) throw new IOException($"A skill named {name} is already installed.");
                    CopySkill(folder, Path.Combine(installStage, name));
                }
                var staged = skills.Keys.ToDictionary(name => name,name => Path.Combine(installStage,name));
                if (!PackageFiles(staged).SequenceEqual(files))
                    throw new IOException("The package changed during review. Nothing was installed.");
                foreach (var name in skills.Keys) Directory.Move(Path.Combine(installStage, name), Path.Combine(destination, name));
                return skills.Keys.ToArray();
            }
            finally { Directory.Delete(installStage, recursive: true); }
        }
        finally { stage.Delete(recursive: true); }
    }

    private static List<SkillPackageFile> PackageFiles(Dictionary<string,string> skills)
    {
        var files = new List<SkillPackageFile>();
        long total = 0;
        int entries = 0;
        foreach (var (name,root) in skills)
        {
            var pending = new Queue<string>([root]);
            while (pending.TryDequeue(out var directory))
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked skill directories cannot be reviewed.");
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++entries > MaxFiles) throw new IOException("This skill package has too many entries.");
                    var attributes = File.GetAttributes(path);
                    if (Ignored.Contains(Path.GetFileName(path)) || (attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0) { pending.Enqueue(path); continue; }
                    using var stream = File.OpenRead(path);
                    total += stream.Length;
                    if (total > MaxBytes) throw new IOException("This skill package is too large.");
                    var relative = name + "/" + Path.GetRelativePath(root,path).Replace(Path.DirectorySeparatorChar,'/');
                    files.Add(new(relative,stream.Length,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream))));
                }
            }
            if (!files.Any(file => file.Path.Equals(name+"/SKILL.md",StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Missing skill instructions.");
        }
        files.Sort((x,y) => string.CompareOrdinal(x.Path,y.Path));
        return files;
    }

    internal static Uri GitHubArchive(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(link.Host, "github.com", StringComparison.OrdinalIgnoreCase) || !link.IsDefaultPort || link.UserInfo.Length > 0)
            throw new InvalidDataException("Enter an HTTPS GitHub repository URL.");
        var parts = link.AbsolutePath.Trim('/').Split('/');
        if (parts.Length != 2) throw new InvalidDataException("Use the repository’s main GitHub URL.");
        var repo = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
        if (!RepoPart().IsMatch(parts[0]) || !RepoPart().IsMatch(repo) || repo is "." or "..")
            throw new InvalidDataException("This GitHub URL is invalid.");
        return new Uri($"https://api.github.com/repos/{parts[0]}/{repo}/zipball");
    }

    private static async Task DownloadArchiveAsync(Uri address, string target, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.UserAgent.ParseAdd("CodexControlCenter/0.6");
        using var redirect = await Download.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (redirect.StatusCode != HttpStatusCode.Found || redirect.Headers.Location is not { IsAbsoluteUri: true } next ||
            next.Scheme != Uri.UriSchemeHttps || next.Host != "codeload.github.com" || !next.IsDefaultPort || next.UserInfo.Length > 0)
            throw new IOException("GitHub did not provide a public repository archive.");
        using var response = await Download.GetAsync(next, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxBytes) throw new IOException("This skill archive is too large.");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        var buffer = new byte[64 * 1024];
        int amount;
        long total = 0;
        while ((amount = await input.ReadAsync(buffer, token)) != 0)
        {
            total += amount;
            if (total > MaxBytes) throw new IOException("This skill archive is too large.");
            await output.WriteAsync(buffer.AsMemory(0, amount), token);
        }
    }

    private static string ExtractArchive(string file, string destination)
    {
        if (new FileInfo(file).Length > MaxBytes) throw new IOException("This skill archive is too large.");
        using var zip = ZipFile.OpenRead(file);
        if (zip.Entries.Count > MaxFiles) throw new IOException("This skill archive contains too many entries.");
        long total = 0;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var relative = entry.FullName.Replace('\\', '/');
            var parts = relative.TrimEnd('/').Split('/');
            if (parts.Any(part => part.Length == 0 || part is "." or ".." || part != part.TrimEnd('.', ' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsReservedWindowsName(part)) || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new InvalidDataException("This skill archive contains an unsafe path.");
            if (parts.Any(Ignored.Contains)) continue;
            var target = Path.Combine(destination, Path.Combine(parts));
            if (!paths.Add(target)) throw new InvalidDataException("This skill archive contains duplicate paths.");
            if (relative.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
            total += entry.Length;
            if (total > MaxBytes) throw new IOException("This skill archive is too large after extraction.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            var buffer = new byte[16384];
            long written = 0;
            int count;
            while ((count = input.Read(buffer)) != 0)
            {
                written += count;
                if (written > entry.Length) throw new InvalidDataException("This skill archive contains an invalid file length.");
                output.Write(buffer.AsSpan(0, count));
            }
            if (written != entry.Length) throw new InvalidDataException("This skill archive contains an incomplete file.");
        }
        return destination;
    }

    private static Dictionary<string, string> FindSkills(string root)
    {
        var results = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>([root]);
        var visited = 0;
        while (pending.TryDequeue(out var folder))
        {
            if (++visited > MaxFiles) throw new IOException("This skill package has too many directories.");
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) continue;
            var path = Path.Combine(folder, "SKILL.md");
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            {
                var name = ReadSkillName(path);
                if (!results.TryAdd(name, folder)) throw new InvalidDataException($"The package contains more than one skill called {name}.");
                continue;
            }
            foreach (var item in Directory.EnumerateDirectories(folder))
                if (!Ignored.Contains(Path.GetFileName(item))) pending.Enqueue(item);
        }
        return results;
    }

    private static string ReadSkillName(string path)
    {
        if (new FileInfo(path).Length > 256 * 1024) throw new InvalidDataException("SKILL.md exceeds 256 KB.");
        var lines = File.ReadLines(path).Take(80).ToArray();
        if (lines.FirstOrDefault()?.Trim() != "---") throw new InvalidDataException("SKILL.md must have frontmatter.");
        var name = lines.Skip(1).TakeWhile(line => line.Trim() != "---").FirstOrDefault(line => line.StartsWith("name:", StringComparison.Ordinal));
        var value = name?[5..].Trim().Trim('\'', '"').ToLowerInvariant() ?? "";
        if (!SkillName().IsMatch(value) || IsReservedWindowsName(value)) throw new InvalidDataException("SKILL.md needs a name using letters, digits, and hyphens.");
        return value;
    }

    private static void CopySkill(string source, string target)
    {
        var folders = new Queue<(string Source, string Target)>([(source, target)]);
        var entries = 0;
        long bytes = 0;
        while (folders.TryDequeue(out var pair))
        {
            Directory.CreateDirectory(pair.Target);
            foreach (var item in Directory.EnumerateFileSystemEntries(pair.Source))
            {
                if (++entries > MaxFiles) throw new IOException("This skill contains too many entries.");
                var attributes = File.GetAttributes(item);
                var name = Path.GetFileName(item);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || Ignored.Contains(name)) continue;
                var result = Path.Combine(pair.Target, name);
                if ((attributes & FileAttributes.Directory) != 0) folders.Enqueue((item, result));
                else
                {
                    bytes += new FileInfo(item).Length;
                    if (bytes > MaxBytes) throw new IOException("This skill is too large.");
                    File.Copy(item, result);
                }
            }
        }
        if (!File.Exists(Path.Combine(target, "SKILL.md"))) throw new IOException("The skill changed while it was being copied.");
    }

    private static bool IsReservedWindowsName(string name) => WindowsDevice().IsMatch(name.Split('.')[0]);

    [GeneratedRegex("^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsDevice();

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex RepoPart();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SkillName();
}
