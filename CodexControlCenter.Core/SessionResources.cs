namespace CodexControlCenter.Core;

public sealed record SessionResource(string Kind, string Id, string Name, string Target, bool Enabled)
{
    public string Key => $"{Kind}:{Id}";
}

public sealed record SessionResourceRule(SessionResource Resource, ResourcePolicy Policy);

public sealed record SessionResourceCatalog(IReadOnlyList<SessionResource> Resources, string? Unavailable);

public static class SessionResourcePolicy
{
    public static IReadOnlyList<SessionResource> ExplicitAttachments(IEnumerable<SessionResourceRule> rules) =>
        rules.Where(rule => rule.Resource.Enabled && rule.Policy is ResourcePolicy.Always or ResourcePolicy.Once)
            .Select(rule => rule.Resource).DistinctBy(resource => resource.Key).ToArray();

    public static IReadOnlyList<SessionResource> Outbound(IEnumerable<SessionResourceRule> rules, WorkspaceAction action)
    {
        var snapshot = rules as IReadOnlyList<SessionResourceRule> ?? rules.ToArray();
        var skill = action switch
        {
            WorkspaceAction.FollowEdits => "control-center-follow",
            WorkspaceAction.ReviewChanges => "control-center-review",
            _ => null
        };
        var explicitResources = ExplicitAttachments(snapshot);
        if (skill is null) return explicitResources;
        return explicitResources.Concat(snapshot.Where(rule => rule.Policy == ResourcePolicy.WhenNeeded && rule.Resource.Enabled
            && rule.Resource.Kind == "skill" && rule.Resource.Name.Equals(skill, StringComparison.OrdinalIgnoreCase))
            .Select(rule => rule.Resource)).DistinctBy(resource => resource.Key).ToArray();
    }

    public static (string[] Disabled, string[] Owned) PluginDisables(
        IEnumerable<string> inherited, IEnumerable<string> previouslyOwned, IEnumerable<SessionResourceRule> rules)
    {
        var external = inherited.Except(previouslyOwned, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var desired = rules.Where(rule => rule.Resource.Kind == "plugin" && rule.Policy == ResourcePolicy.Off)
            .Select(rule => rule.Resource.Id).ToHashSet(StringComparer.Ordinal);
        return (external.Union(desired).Order(StringComparer.Ordinal).ToArray(),
            desired.Except(external).Order(StringComparer.Ordinal).ToArray());
    }
}
