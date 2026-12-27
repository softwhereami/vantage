namespace CodexControlCenter.Core;

public sealed record VaultLedgerEntry(string Id, string Session, string? Turn, DateTimeOffset Timestamp,
    string Operation, string Title, string Detail, string? RelativePath, string Source)
{
    public string Layer => RelativePath is null ? "Other" : VaultGraph.LayerOfPath(RelativePath) ?? "Other";
    public string Header => $"{Layer} · {Title}";
    public string Evidence => $"{Timestamp:g} · {Source} · {Session} · {Turn ?? "turn unknown"}\n{Title}\n{Detail}";

    public static VaultLedgerEntry? From(ActivityEvent e, string root) => Entries(e,root).FirstOrDefault();

    public static IEnumerable<VaultLedgerEntry> Entries(ActivityEvent e, string root)
    {
        if (e.Id.EndsWith(":started",StringComparison.Ordinal)) yield break;
        if (e.Kind == "FileChange" && e.ChangedPaths is { } paths)
        {
            // A diff or file body may itself contain text that looks like a change header.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths.Split('\n',StringSplitOptions.RemoveEmptyEntries))
                if (Build(e,root,path) is { RelativePath: { } relative } entry && seen.Add(relative))
                    yield return entry;
            yield break;
        }
        if (Build(e,root,null) is { } single) yield return single;
    }

    private static VaultLedgerEntry? Build(ActivityEvent e, string root, string? changedPath)
    {
        var path = changedPath ?? e.Detail.Split('\n',2)[0].Trim();
        string? relative = null;
        string op, title = e.Title, detail;
        if (e.Kind == "Vault" && e.Source == "Vantage")
        {
            op = title switch
            {
                "Vault WIKI draft saved" => "Optimize",
                "Vault lesson saved" => "Learn",
                "Vault note saved" or "Vault text saved" or "Vault file imported" => "Write",
                "Vault file opened" => "Open",
                "Vault item selected" => "Select",
                "Vault note marked curated" => "Curate",
                "Vault excerpt attached" => "Attach",
                _ => "Other"
            };
            if (op is "Optimize" or "Learn" or "Write" or "Open" or "Select" or "Curate" &&
                path.Length > 0 && !Path.IsPathRooted(path) && !path.Contains(':') &&
                !path.Replace('\\','/').Split('/').Any(p => p is ".." or "." or ""))
                relative = path.Replace('\\','/');
            detail = Operations.Safe(e.Detail,1600);
        }
        else if (e.Kind is "FileRead" or "FileChange")
        {
            if (e.Kind == "FileChange")
            {
                if (changedPath is null && !e.TryGetEditedFile(out path,out _)) return null;
                op = "Write";
                title = "Recorded file change";
            }
            else { op = "Read"; title = "Recorded file read"; }
            if (!Path.IsPathFullyQualified(path)) return null;
            try { relative = Path.GetRelativePath(root,path).Replace('\\','/'); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
            if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Split('/').Any(p => p is "." or ".." or "")) return null;
            detail = Operations.Safe(relative,1024);
        }
        else return null;
        return new(e.Id,e.SessionId,e.TurnId,e.Timestamp,op,Operations.Safe(title,180),detail,relative,e.Source);
    }
}
