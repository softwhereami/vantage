using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexControlCenter.Core;

public sealed record VaultNote(string Id, string Title, string[] Tags, string Body, bool Curated, string? Project = null);
public sealed class VaultStore
{
    private readonly string root;
    public string RootDirectory => root;
    public VaultStore(string root) { this.root = Path.GetFullPath(root); }
    public static VaultStore Default() => new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexControlCenter", "Vault"));
    private string FileFor(string id) => Guid.TryParseExact(id, "N", out _) ? Path.Combine(root, id + ".md") : throw new ArgumentException("Invalid note ID.");
    public IReadOnlyList<VaultNote> Read() => ReadEntries(true);
    public IReadOnlyList<VaultNote> Browse() => ReadEntries(false);

    private IReadOnlyList<VaultNote> ReadEntries(bool includeBody)
    {
        if (!Directory.Exists(root)) return [];
        var notes = new List<VaultNote>();
        foreach (var path in Directory.EnumerateFiles(root, "*.md").Order(StringComparer.Ordinal).Take(2000))
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Length > 150000 || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                using var reader = new StreamReader(path);
                var note = ParseHeader(reader.ReadLine(), Path.GetFileNameWithoutExtension(path));
                if (note is not null)
                    notes.Add(note with { Body = includeBody ? reader.ReadToEnd() : "" });
            }
            catch (Exception e) when (e is IOException or FormatException or JsonException or ArgumentException) { }
        }
        return notes;
    }

    public VaultNote ReadNote(string id) => ReadNote(id, true);

    internal VaultNote ReadNote(string id, bool includeBody)
    {
        var path = FileFor(id);
        var info = new FileInfo(path);
        if (info.Length > 150000 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unsupported note file.");
        using var reader = new StreamReader(path);
        var note = ParseHeader(reader.ReadLine(), id) ?? throw new InvalidDataException("Vault note metadata is invalid.");
        return note with { Body = includeBody ? reader.ReadToEnd() : "" };
    }

    internal static VaultNote? ParseHeader(string? header, string id)
    {
        if (header is not { Length: > 15 } ||
            !header.StartsWith("<!-- vault:", StringComparison.Ordinal) ||
            !header.EndsWith(" -->", StringComparison.Ordinal)) return null;
        var data = Convert.FromBase64String(header[11..^4]);
        var note = JsonSerializer.Deserialize<VaultNote>(data);
        return note is { Title.Length: > 0 and <= 200, Tags: not null } && note.Id == id ? note : null;
    }
    public VaultNote Save(string title, string tags, string body, string? project = null)
    {
        title = title.Trim();
        if (title.Length is < 1 or > 200 || body.Length > 32000 || tags.Length > 500) throw new ArgumentException("Title, tags or body exceeds the allowed length.");
        var note = new VaultNote(Guid.NewGuid().ToString("N"), title, tags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), body, false,
            string.IsNullOrWhiteSpace(project) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)));
        Write(note);
        return note;
    }
    public VaultNote Promote(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new FileNotFoundException("Note not found.");
        var note = ReadNote(id);
        if (note.Curated) return note;
        note = note with { Curated = true };
        Write(note);
        return note;
    }
    public VaultNote Update(string id, string title, string tags, string body)
    {
        title = title.Trim();
        if (title.Length is < 1 or > 200 || body.Length > 32000 || tags.Length > 500)
            throw new ArgumentException("Title, tags or body exceeds the allowed length.");
        var old = ReadNote(id);
        var parsed = tags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var changed = old.Title != title || old.Body != body || !old.Tags.SequenceEqual(parsed);
        var note = old with { Title = title, Tags = parsed, Body = body, Curated = old.Curated && !changed };
        Write(note);
        return note;
    }
    internal static string Serialize(VaultNote note)
    {
        var header = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(note with { Body = "" }));
        return "<!-- vault:" + header + " -->\n" + note.Body;
    }

    private void Write(VaultNote note)
    {
        Directory.CreateDirectory(root);
        var path = FileFor(note.Id);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, Serialize(note), new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public IReadOnlyList<VaultNote> Search(string query) => Search(Read(), query);

    public IReadOnlyList<VaultNote> SearchScoped(string query, string? project, bool otherProjects,
        CancellationToken cancellationToken)
    {
        var q = query.Trim();
        bool Visible(VaultNote note) => otherProjects || note.Project is null ||
            string.Equals(note.Project, project, StringComparison.OrdinalIgnoreCase);
        var catalog = Browse().Where(Visible);
        if (q.Length == 0) return Search(catalog, q, project, otherProjects);
        var matches = new List<VaultNote>();
        foreach (var note in catalog)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (note.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                note.Tags.Any(tag => tag?.Contains(q, StringComparison.OrdinalIgnoreCase) == true))
                matches.Add(note);
            else
            {
                try
                {
                    var body = ReadNote(note.Id).Body;
                    if (body.Contains(q, StringComparison.OrdinalIgnoreCase)) matches.Add(note with { Body = q });
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or JsonException) { }
            }
        }
        return Search(matches, q, project, otherProjects).Select(x => x with { Body = "" }).ToArray();
    }

    public static IReadOnlyList<VaultNote> Search(IEnumerable<VaultNote> notes, string query, string? project = null,
        bool otherProjects = true)
    {
        var q = query.Trim();
        int Score(VaultNote n) => q.Length == 0 ? 1 :
            n.Title.Equals(q, StringComparison.OrdinalIgnoreCase) ? 4 :
            n.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ? 3 :
            n.Tags.Any(t => t?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) ? 2 :
            n.Body.Contains(q, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        return notes.Where(n => otherProjects || n.Project is null || string.Equals(n.Project, project, StringComparison.OrdinalIgnoreCase))
            .Select(n => (Note: n, Score: Score(n))).Where(x => x.Score > 0)
            .OrderByDescending(x => x.Note.Project is not null && string.Equals(x.Note.Project, project, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.Score).ThenBy(x => x.Note.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Note.Id, StringComparer.Ordinal).Select(x => x.Note).ToArray();
    }
}

