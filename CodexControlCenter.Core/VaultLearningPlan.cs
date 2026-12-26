namespace CodexControlCenter.Core;

public sealed record VaultLearningPlan(string Destination, string Title, string Body, IReadOnlyList<string> Sources)
{
    public static VaultLearningPlan Prepare(VaultEntry source, string sourceText, IReadOnlyList<VaultEntry> entries)
    {
        var sourceLayer = VaultGraph.LayerOfPath(source.RelativePath);
        if (source.IsFolder || source.GitHubLink is not null || !VaultWorkspace.IsMarkdown(source) ||
            sourceLayer is not ("RAW" or "WIKI"))
            throw new IOException("Select a local Markdown file in 01_RAW or 02_WIKI.");
        var parts = source.RelativePath.Split('/');
        var index = Array.FindIndex(parts, part => part.Equals(sourceLayer == "RAW" ? "01_RAW" : "02_WIKI", StringComparison.OrdinalIgnoreCase));
        var destination = string.Join('/', parts.Take(index).Append(sourceLayer == "RAW" ? "02_WIKI" : "03_VAULT"));
        if (!entries.Any(entry => entry.IsFolder && entry.GitHubLink is null && entry.RelativePath.Equals(destination, StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"Create the {destination} branch before preparing a draft.");
        var sources = new List<string> { source.RelativePath };
        if (sourceLayer == "WIKI")
        {
            sources.AddRange(VaultGraph.ReferencesFrom(source, sourceText, entries)
                .Select(edge => edge.To).Where(path => VaultGraph.LayerOfPath(path) == "RAW"));
            if (sources.Count == 1)
                throw new IOException("This WIKI note has no resolvable RAW evidence link. Add and review its evidence first.");
        }
        var heading = sourceLayer == "RAW" ? "Sourced findings" : "Reviewed lesson";
        var body = $"# {heading}\n\nDescribe the finding here and distinguish evidence, inference and uncertainty.\n\n## Sources\n\n" +
            string.Join("\n", sources.Select(path => $"- [Source]({RelativeLink(destination, path)})")) + "\n";
        return new(destination, "Review: " + source.Label[..Math.Min(source.Label.Length, 180)], body, sources);
    }

    private static string RelativeLink(string fromDirectory, string target)
    {
        var from = fromDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var to = target.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var common = 0;
        while (common < from.Length && common < to.Length && from[common].Equals(to[common], StringComparison.OrdinalIgnoreCase)) common++;
        return string.Join('/', Enumerable.Repeat("..", from.Length - common).Concat(to.Skip(common).Select(Uri.EscapeDataString)));
    }
}
