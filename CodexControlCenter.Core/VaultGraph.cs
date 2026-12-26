using System.Text.RegularExpressions;

namespace CodexControlCenter.Core;

public sealed record VaultNode(string Id, string Label, string Type, string? Project, bool Curated, string[] Tags, bool IsProject = false);
public sealed record VaultEdge(string From, string To, string Kind);
public sealed record VaultGraph(IReadOnlyList<VaultNode> Nodes, IReadOnlyList<VaultEdge> Edges)
{
    public static string? LayerOfPath(string path)
    {
        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Equals("01_RAW", StringComparison.OrdinalIgnoreCase)) return "RAW";
            if (part.Equals("02_WIKI", StringComparison.OrdinalIgnoreCase)) return "WIKI";
            if (part.Equals("03_VAULT", StringComparison.OrdinalIgnoreCase)) return "VAULT";
        }
        return null;
    }

    public static IReadOnlyList<VaultEdge> ReferencesFrom(VaultEntry source, string text, IReadOnlyList<VaultEntry> entries)
    {
        var files = entries.Where(entry => !entry.IsFolder && entry.GitHubLink is null).ToArray();
        var paths = files.ToDictionary(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase);
        var names = files.GroupBy(entry => Path.GetFileNameWithoutExtension(entry.RelativePath), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().RelativePath, StringComparer.OrdinalIgnoreCase);
        var result = new HashSet<VaultEdge>();
        foreach (Match match in Regex.Matches(text, @"\[\[([^\]|#]+)(?:[^\]]*)\]\]|(?<!!)\[[^\]]*\]\(([^)]+)\)"))
        {
            var wiki = match.Groups[1].Success;
            var target = (wiki ? match.Groups[1].Value : match.Groups[2].Value).Trim().Trim('<', '>');
            target = target.Split('#', 2)[0];
            if (target.Length == 0 || target.Contains(':') || target.StartsWith('/') || target.StartsWith('\\')) continue;
            try { target = Uri.UnescapeDataString(target).Replace('\\', '/'); }
            catch (UriFormatException) { continue; }
            var components = source.ParentPath.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
            bool valid = true;
            foreach (var component in target.Split('/'))
            {
                if (component is "" or ".") continue;
                if (component == "..")
                {
                    if (components.Count == 0) { valid = false; break; }
                    components.RemoveAt(components.Count - 1);
                }
                else components.Add(component);
            }
            if (!valid) continue;
            var relative = string.Join('/', components);
            string? resolved = paths.GetValueOrDefault(relative)?.RelativePath;
            if (resolved is null && wiki && !Path.HasExtension(relative))
                resolved = paths.GetValueOrDefault(relative + ".md")?.RelativePath;
            if (resolved is null && wiki && !target.Contains('/')) names.TryGetValue(target, out resolved);
            if (resolved is not null && !resolved.Equals(source.RelativePath, StringComparison.OrdinalIgnoreCase))
                result.Add(new(source.RelativePath, resolved, "Reference"));
        }
        return result.ToArray();
    }

    public static VaultGraph Build(IEnumerable<VaultNote> source, string? project, bool allProjects)
    {
        var notes = source.Where(n => allProjects || n.Project is null ||
            string.Equals(n.Project, project, StringComparison.OrdinalIgnoreCase)).ToArray();
        var nodes = notes.Select(n => new VaultNode(n.Id, n.Title, TypeOf(n.Tags), n.Project, n.Curated, n.Tags)).ToList();
        var edges = new HashSet<VaultEdge>();
        var titles = notes.GroupBy(n => n.Title, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        var ids = notes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var note in notes)
        {
            if (note.Project is not null)
            {
                var id = "project:" + note.Project.ToUpperInvariant();
                if (!nodes.Any(n => n.Id == id))
                    nodes.Add(new(id, Path.GetFileName(note.Project), "Project", note.Project, false, [], true));
                edges.Add(new(note.Id, id, "Ownership"));
            }
            foreach (Match match in Regex.Matches(note.Body, @"\[\[([^\]|#]+)(?:[^\]]*)\]\]|\]\((?:vault:)?([a-fA-F0-9]{32})(?:\.md)?\)"))
            {
                var target = match.Groups[1].Success ? match.Groups[1].Value.Trim() : match.Groups[2].Value;
                var id = ids.Contains(target) ? target.ToLowerInvariant() : titles.GetValueOrDefault(target);
                if (id is not null && id != note.Id) edges.Add(new(note.Id, id, "Reference"));
            }
        }
        return new(nodes, edges.ToArray());
    }

    public VaultGraph Neighborhood(string? center, int depth, int limit = 80, string? type = null, string? trust = null, string? project = null)
    {
        var eligible = Nodes.Where(n => (type is null || n.Type == type) &&
            (trust is null || !n.IsProject && n.Curated == (trust == "Curated")) &&
            (project is null || (project.Length == 0 ? n.Project is null : string.Equals(n.Project, project, StringComparison.OrdinalIgnoreCase)))).ToDictionary(n => n.Id);
        var chosen = new HashSet<string>();
        if (center is not null && Nodes.Any(n => n.Id == center))
        {
            var queue = new Queue<(string Id, int Depth)>();
            queue.Enqueue((center, 0)); chosen.Add(center);
            while (queue.Count > 0 && chosen.Count < limit)
            {
                var (id, d) = queue.Dequeue();
                if (d >= depth) continue;
                foreach (var next in Edges.Where(e => e.From == id || e.To == id).Select(e => e.From == id ? e.To : e.From).Order(StringComparer.Ordinal))
                    if (chosen.Count < limit && chosen.Add(next)) queue.Enqueue((next, d + 1));
            }
            chosen.RemoveWhere(id => !eligible.ContainsKey(id));
        }
        else foreach (var n in eligible.Values.OrderBy(n => n.IsProject).ThenBy(n => n.Label, StringComparer.OrdinalIgnoreCase).Take(limit)) chosen.Add(n.Id);
        return new(Nodes.Where(n => chosen.Contains(n.Id)).ToArray(), Edges.Where(e => chosen.Contains(e.From) && chosen.Contains(e.To)).ToArray());
    }

    private static string TypeOf(string[] tags)
    {
        foreach (var tag in tags)
            if (tag.ToLowerInvariant() switch
            {
                "architecture" => "Architecture", "instruction" or "instructions" => "Instructions",
                "solution" or "verified solution" => "Solution", "problem" or "known problem" => "Problem",
                "decision" => "Decision", "research" or "reference" => "Reference",
                "workflow" => "Workflow", "agent" => "Agent", "requirement" => "Requirement",
                "archive" or "outdated" => "Archived", _ => null
            } is string type) return type;
        return "Note";
    }
}
