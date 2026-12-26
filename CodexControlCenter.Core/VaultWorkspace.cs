using System.Text;
using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record VaultEntry(string RelativePath, string Label, bool IsFolder, VaultNote? Note = null,
    VaultGitHubLink? GitHubLink = null)
{
    public string ParentPath => RelativePath[..Math.Max(0, RelativePath.LastIndexOf('/'))];
}

public sealed record VaultDirectoryPage(IReadOnlyList<VaultEntry> Entries, int? NextOffset);

public sealed class VaultTextDocument
{
    public string Text { get; }
    internal string Path { get; }
    internal byte[] Bytes { get; }
    internal Encoding Encoding { get; }

    internal VaultTextDocument(string path, string text, byte[] bytes, Encoding encoding)
        => (Path, Text, Bytes, Encoding) = (path, text, bytes, encoding);
}

public sealed partial class VaultWorkspace
{
    private const int PageSize = 96;
    private const int InlineLimit = 262144;
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".txt", ".log", ".json", ".csv", ".tsv", ".xml", ".yaml", ".yml", ".toml", ".ini"
    };
    private static readonly HashSet<string> ExternalExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".ico", ".avif", ".heic",
        ".blend", ".obj", ".stl", ".ply", ".fbx", ".glb", ".gltf", ".3mf", ".step", ".stp", ".iges", ".igs"
    };
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding[] EncodingsWithPreamble =
    [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true)
    ];
    private readonly string root;
    public string RootDirectory => root;
    public VaultWorkspace(string root) => this.root = Path.GetFullPath(root);
    public static VaultWorkspace Default() => new(VaultStore.Default().RootDirectory);
    public static VaultEntry Root { get; } = new("", "Vault", true);

    private IEnumerable<string> ChildNames(string branch)
    {
        var directory = CheckedPath(branch);
        if (!Directory.Exists(directory) && branch.Length == 0) return [];
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        return Directory.EnumerateFileSystemEntries(directory, "*", options)
            .Select(Path.GetFileName)
            .Where(name => name is not null && !IsStagingFile(name) && !name.Equals(PointerName, StringComparison.OrdinalIgnoreCase))
            .Select(name => IsGitHubPointerName(name!) ? name![..^PointerName.Length] : name!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public VaultDirectoryPage ReadChildren(string branch, int offset = 0)
    {
        var paths = ChildNames(branch).Skip(offset).Take(PageSize + 1).ToArray();
        var entries = new List<VaultEntry>();
        foreach (var path in paths.Take(PageSize))
        {
            try { entries.Add(Describe(Join(branch, path))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return new(entries.OrderByDescending(entry => entry.IsFolder)
            .ThenBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase).ToArray(),
            paths.Length > PageSize ? offset + PageSize : null);
    }

    // The explorer pages independently. Enumerate each directory once for the graph.
    public IReadOnlyList<VaultEntry> ReadHierarchy(CancellationToken token = default)
    {
        var result = new List<VaultEntry> { Root };
        var branches = new Queue<string>();
        branches.Enqueue("");
        while (branches.TryDequeue(out var branch))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var name in ChildNames(branch))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var entry = Describe(Join(branch, name));
                        result.Add(entry);
                        if (entry.IsFolder) branches.Enqueue(entry.RelativePath);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { }
                }
            }
            catch (Exception e) when (branch.Length > 0 && e is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }

    public VaultEntry Describe(string relativePath, bool includeNoteBody = false)
    {
        if (relativePath.Length == 0) return Root with { GitHubLink = ReadGitHubPointer("", folder: true)?.Link };
        var path = CheckedPath(relativePath);
        var name = Path.GetFileName(path);
        if (Directory.Exists(path)) return new(relativePath, name, true, GitHubLink: ReadGitHubPointer(relativePath, folder: true)?.Link);
        if (!File.Exists(path))
        {
            if (ReadGitHubPointer(relativePath, folder: false) is { } pointer)
                return new(relativePath, pointer.Label, false, GitHubLink: pointer.Link);
            throw new FileNotFoundException("This Vault file is unavailable.");
        }
        var note = ReadLegacyNote(path, includeNoteBody);
        return new(relativePath, note?.Title ?? name, false, note);
    }

    public IReadOnlyList<VaultNote> BrowseNotes(CancellationToken cancellationToken = default)
    {
        var notes = new List<VaultNote>();
        var work = new Queue<(string Branch, int Offset)>();
        work.Enqueue(("", 0));
        for (int visited = 0; work.Count > 0 && visited < 2000;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (branch, offset) = work.Dequeue();
            VaultDirectoryPage page;
            try { page = ReadChildren(branch, offset); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { continue; }
            visited += Math.Max(1, page.Entries.Count);
            foreach (var entry in page.Entries)
            {
                if (entry.IsFolder) work.Enqueue((entry.RelativePath, 0));
                else if (entry.Note is { } note)
                    notes.Add(note with { Id = entry.RelativePath, Body = "" });
                else if (Path.GetExtension(entry.RelativePath) is string extension &&
                    (extension.Equals(".md", StringComparison.OrdinalIgnoreCase) || extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase)))
                    notes.Add(new(entry.RelativePath, entry.Label, [], "", false));
            }
            if (page.NextOffset is int next) work.Enqueue((branch, next));
        }
        return notes;
    }

    public VaultEntry CreateBranch(string parent, string name)
    {
        var relative = Join(parent, ValidateName(name));
        EnsureBranch(parent);
        var path = CheckedPath(relative);
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException("That name is already in use in this branch.");
        Directory.CreateDirectory(path);
        return Describe(relative);
    }

    public VaultEntry SaveNote(string parent, VaultNote? existing, string title, string tags, string body)
    {
        var store = new VaultStore(EnsureBranch(parent));
        var note = existing is null
            ? store.Save(title, tags, body)
            : UpdateNote(store, parent, existing, title, tags, body);
        return new(Join(parent, note.Id + ".md"), note.Title, false, note);
    }

    private VaultNote UpdateNote(VaultStore store, string parent, VaultNote existing, string title, string tags, string body)
    {
        var current = Describe(Join(parent, existing.Id + ".md"), includeNoteBody: true).Note;
        if (current is null || current.Title != existing.Title || current.Body != existing.Body ||
            current.Curated != existing.Curated || !current.Tags.SequenceEqual(existing.Tags))
            throw new IOException("This note changed on disk. Reload it before making more edits.");
        return store.Update(existing.Id, title, tags, body);
    }

    public VaultEntry PromoteNote(VaultEntry entry)
    {
        var current = Describe(entry.RelativePath);
        var note = current.Note ?? throw new IOException("This file is not a Vault note.");
        return current with { Note = new VaultStore(CheckedPath(current.ParentPath)).Promote(note.Id) };
    }

    public VaultEntry Import(string parent, string source)
    {
        var name = ValidateName(Path.GetFileName(source), trim: false);
        var relative = Join(parent, name);
        if ((File.GetAttributes(source) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Select a regular file to import.");
        var directory = EnsureBranch(parent);
        var destination = CheckedPath(relative);
        if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("A file with this name already exists.");
        var staging = Path.Combine(directory, $".vault-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(source, staging, false);
            File.Move(staging, destination);
        }
        finally { File.Delete(staging); }
        return Describe(relative);
    }

    public static bool IsInlineText(VaultEntry entry) => !entry.IsFolder && TextExtensions.Contains(Path.GetExtension(entry.RelativePath));
    public static bool HasAssociatedApp(VaultEntry entry) => !entry.IsFolder && ExternalExtensions.Contains(Path.GetExtension(entry.RelativePath));

    public static bool IsMarkdown(VaultEntry entry) => !entry.IsFolder &&
        Path.GetExtension(entry.RelativePath).ToLowerInvariant() is ".md" or ".markdown";

    public static bool IsImage(VaultEntry entry) => !entry.IsFolder &&
        Path.GetExtension(entry.RelativePath).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".ico" or ".avif" or ".heic";

    public static bool IsVideo(VaultEntry entry) => !entry.IsFolder &&
        Path.GetExtension(entry.RelativePath).ToLowerInvariant() is ".mp4" or ".m4v" or ".wmv" or ".mov" or ".webm" or ".avi" or ".mkv";

    public string PathForMedia(VaultEntry entry)
    {
        if ((!IsImage(entry) && !IsVideo(entry)) || entry.GitHubLink is not null)
            throw new IOException("This Vault file has no media preview.");
        var path = CheckedPath(entry.RelativePath);
        if (!File.Exists(path)) throw new FileNotFoundException("This Vault file is missing.");
        return path;
    }

    public VaultEntry ResolveMarkdownFile(VaultEntry document, string reference)
    {
        if (!IsMarkdown(document) || Path.IsPathRooted(reference) || reference.Contains(':'))
            throw new IOException("Local links must point to files in Vault.");
        var directory = Path.GetDirectoryName(CheckedPath(document.RelativePath))!;
        var target = Path.GetRelativePath(root, Path.GetFullPath(reference, directory)).Replace('\\', '/');
        if (Path.IsPathRooted(target) || target == ".." || target.StartsWith("../", StringComparison.Ordinal))
            throw new IOException("Local links must point to files in Vault.");
        var entry = Describe(target);
        if (entry.IsFolder || entry.GitHubLink is not null ||
            (!IsInlineText(entry) && !IsImage(entry) && !IsVideo(entry)))
            throw new IOException("This Vault link has no supported preview.");
        return entry;
    }

    public string ReadText(VaultEntry entry) => ReadTextDocument(entry).Text;

    public VaultTextDocument ReadTextDocument(VaultEntry entry)
    {
        if (!IsInlineText(entry)) throw new IOException("This file has no text preview.");
        var path = CheckedPath(entry.RelativePath);
        var bytes = ReadInlineBytes(path);
        var encoding = EncodingsWithPreamble.FirstOrDefault(value => bytes.AsSpan().StartsWith(value.Preamble)) ?? Utf8;
        var text = encoding.GetString(bytes.AsSpan(encoding.Preamble.Length));
        if (text.Contains('\0')) throw new IOException("The file is not readable as text.");
        return new(entry.RelativePath, text, bytes, encoding);
    }

    public VaultEntry SaveText(VaultTextDocument original, string text)
    {
        var current = Describe(original.Path);
        if (!IsInlineText(current) || current.Note is not null)
            throw new IOException("Open this file through its Vault note editor.");
        if (text.Contains('\0') || original.Encoding.GetByteCount(text) > InlineLimit - original.Encoding.Preamble.Length)
            throw new ArgumentException("The text is invalid or exceeds the inline editor limit.");
        var path = CheckedPath(current.RelativePath);
        var staging = Path.Combine(Path.GetDirectoryName(path)!, $".vault-{Guid.NewGuid():N}.tmp");
        try
        {
            if (text != original.Text) File.WriteAllText(staging, text, original.Encoding);
            if (!ReadInlineBytes(path).AsSpan().SequenceEqual(original.Bytes))
                throw new IOException("This file changed on disk. Copy your draft before leaving the editor.");
            if (text != original.Text) File.Replace(staging, CheckedPath(current.RelativePath), null);
        }
        finally { File.Delete(staging); }
        return current;
    }

    public VaultEntry Rename(VaultEntry entry, string name)
    {
        if (entry.RelativePath.Length == 0) throw new ArgumentException("The Vault root name is fixed.");
        var current = Describe(entry.RelativePath);
        if (current.Note is not null) throw new IOException("Change the note title in its editor.");
        var fileName = ValidateName(name);
        if (!current.IsFolder) fileName = ValidateName(fileName + Path.GetExtension(current.RelativePath));
        var relative = Join(current.ParentPath, fileName);
        if (relative == current.RelativePath) return current;
        var source = CheckedPath(current.RelativePath);
        var destination = CheckedPath(relative);
        if (!OperatingSystem.IsWindows() || !relative.Equals(current.RelativePath, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(destination) || File.Exists(destination))
                throw new IOException("That name is already in use in this branch.");
        }
        if (current.IsFolder) Directory.Move(source, destination);
        else File.Move(source, destination);
        return Describe(relative);
    }

    private static byte[] ReadInlineBytes(string path)
    {
        using var stream = File.OpenRead(path);
        var length = stream.Length;
        if (length > InlineLimit) throw new IOException("This file is too large for the inline editor.");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("This file changed while it was being read.");
        return bytes;
    }

    public string PathForAssociatedApp(VaultEntry entry)
    {
        var current = Describe(entry.RelativePath);
        return HasAssociatedApp(current) ? CheckedPath(current.RelativePath) : throw new IOException("This file type cannot be opened in another app.");
    }

    private string EnsureBranch(string branch)
    {
        var path = CheckedPath(branch);
        if (branch.Length == 0) Directory.CreateDirectory(path);
        else if (!Directory.Exists(path)) throw new DirectoryNotFoundException("This Vault branch is unavailable.");
        return CheckedPath(branch);
    }

    private string CheckedPath(string relative)
    {
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            RejectReparsePoint(directory.FullName);
        var path = root;
        if (relative.Length == 0) return path;
        foreach (var part in relative.Split('/'))
        {
            // Join accepts only names, making every component remain below the checked root.
            path = Path.Combine(path, ValidateName(part, trim: false));
            RejectReparsePoint(path);
        }
        return path;
    }

    private static void RejectReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked files and folders are unavailable in Vault.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static string ValidateName(string name, bool trim = true)
    {
        if (trim) name = name.Trim();
        if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)) || IsStagingFile(name) || IsGitHubPointerName(name))
            throw new ArgumentException("Enter a valid file or branch name.");
        var device = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            device.Length == 4 && (device.StartsWith("COM") || device.StartsWith("LPT")) && "0123456789¹²³".Contains(device[3]))
            throw new ArgumentException("Windows reserves this name.");
        return name;
    }

    private static string Join(string parent, string name) => parent.Length == 0 ? name : parent + "/" + name;
    private static bool IsStagingFile(string name) => name.StartsWith(".vault-", StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    private static VaultNote? ReadLegacyNote(string path, bool includeBody)
    {
        var id = Path.GetFileNameWithoutExtension(path);
        // VaultStore addresses its original notes by an N-format GUID and lower-case extension.
        if (!Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact(id, "N", out _))
            return null;
        try { return new VaultStore(Path.GetDirectoryName(path)!).ReadNote(id, includeBody); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or JsonException or ArgumentException or UnauthorizedAccessException) { return null; }
    }
}
