using System.IO;
using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    private sealed record SavedResourceRules(SessionResourceRule[] Rules, string[] OwnedPluginDisables);
    private readonly Dictionary<string, SavedResourceRules> _sessionRules = ReadSavedResourceRules();
    private const string GlobalResourceRules = "global-resource-defaults";
    private static string? ProjectResourceKey(string? directory) => directory is not null && Path.IsPathFullyQualified(directory)
        ? "project-resource-defaults:" + Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant() : null;

    private IReadOnlyList<SessionResourceRule> ProjectRules(string? directory) =>
        ProjectResourceKey(directory) is { } key ? _sessionRules.GetValueOrDefault(key)?.Rules ?? [] : [];
    private readonly Dictionary<string, (string Directory, DateTimeOffset ReadAt, SessionResourceCatalog Value)> _sessionCatalogs = [];
    private static string SessionRulesPath => Path.Combine(CodexPaths.AppData, "session-resources.json");
    private static string SkillUsagePath => Path.Combine(CodexPaths.AppData, "sent-skill-usage.json");
    private readonly Dictionary<string, int> _sentSkillUsage = ReadSentSkillUsage();

    public int SentSkillUsage(string id) => _sentSkillUsage.GetValueOrDefault(id);

    public void RecordSentSkillUsage(IReadOnlyList<SessionResource> resources)
    {
        var skills = resources.Where(resource => resource.Kind == "skill").Select(resource => resource.Id).Distinct().ToArray();
        if (skills.Length == 0) return;
        foreach (var id in skills) _sentSkillUsage[id] = Math.Min(1_000_000, _sentSkillUsage.GetValueOrDefault(id) + 1);
        foreach (var key in _sentSkillUsage.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Skip(2000).Select(pair => pair.Key).ToArray()) _sentSkillUsage.Remove(key);
        try
        {
            Directory.CreateDirectory(CodexPaths.AppData);
            File.WriteAllText(SkillUsagePath + ".tmp", JsonSerializer.Serialize(_sentSkillUsage));
            File.Move(SkillUsagePath + ".tmp", SkillUsagePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Dictionary<string, int> ReadSentSkillUsage()
    {
        try
        {
            if (File.Exists(SkillUsagePath) && new FileInfo(SkillUsagePath).Length < 2 * 1024 * 1024)
                return (JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(SkillUsagePath)) ?? [])
                    .Where(pair => pair.Value > 0).OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
                    .Take(2000).ToDictionary(pair => pair.Key, pair => Math.Min(pair.Value, 1_000_000));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return [];
    }

    public IReadOnlyList<SessionResourceRule> RulesForSession(string? id, string? directory = null)
    {
        if (id is null) return [];
        var local = _sessionRules.GetValueOrDefault(id)?.Rules ?? [];
        var global = _sessionRules.GetValueOrDefault(GlobalResourceRules)?.Rules ?? [];
        var hasCatalog = _sessionCatalogs.TryGetValue(id, out var catalog);
        directory ??= id == SelectedSession?.Id ? ProjectDirectory : hasCatalog ? catalog.Directory : null;
        var project = ProjectRules(directory);
        var known = hasCatalog && string.Equals(directory, catalog.Directory, StringComparison.OrdinalIgnoreCase) ? catalog.Value.Resources : [];
        var policies = local.Concat(project).Concat(global).DistinctBy(rule => rule.Resource.Key)
            .ToDictionary(rule => rule.Resource.Key, StringComparer.Ordinal);
        return known.Concat(local.Select(rule => rule.Resource)).Concat(project.Select(rule => rule.Resource)).Concat(global.Select(rule => rule.Resource))
            .DistinctBy(resource => resource.Key)
            .Select(resource => new SessionResourceRule(resource,
                policies.TryGetValue(resource.Key,out var saved) && saved.Resource.Target==resource.Target
                    ? saved.Policy : ResourcePolicy.Off)).ToArray();
    }

    public bool SetResourcePolicy(string id, SessionResource resource, ResourcePolicy policy)
    {
        var before = _sessionRules.GetValueOrDefault(id) ?? new([], []);
        if (!resource.Enabled && (policy is ResourcePolicy.Always or ResourcePolicy.Once))
        {
            ReportStatus($"{resource.Name} is disabled in Codex.");
            return false;
        }
        var rules = before.Rules.Where(item => item.Resource.Key != resource.Key).ToArray();
        if (policy != ResourcePolicy.WhenNeeded)
            return SaveResourceRules(id, before with { Rules = [.. rules, new(resource, policy)] });

        var defaults = _sessionRules.GetValueOrDefault(GlobalResourceRules) ?? new([], []);
        var updatedDefaults = defaults.Rules.Where(item => item.Resource.Key != resource.Key)
            .Append(new SessionResourceRule(resource, ResourcePolicy.WhenNeeded)).ToArray();
        return SaveResourceRules(id, before with { Rules = rules }, defaults with { Rules = updatedDefaults });
    }

    public bool SetProjectResourcePolicy(string id, SessionResource resource, ResourcePolicy policy)
    {
        if (ProjectResourceKey(ProjectDirectory) is not { } key || policy is not (ResourcePolicy.WhenNeeded or ResourcePolicy.Off)) return false;
        if (!resource.Enabled && policy == ResourcePolicy.WhenNeeded) return false;
        var local = _sessionRules.GetValueOrDefault(id) ?? new([], []);
        var project = _sessionRules.GetValueOrDefault(key) ?? new([], []);
        var rules = project.Rules.Where(rule => rule.Resource.Key != resource.Key)
            .Append(new SessionResourceRule(resource, policy)).ToArray();
        return SaveResourceRules(id, local with { Rules = local.Rules.Where(rule => rule.Resource.Key != resource.Key).ToArray() },
            projectKey: key, projectRules: project with { Rules = rules });
    }

    internal bool RemoveResourceOverride(string chat,SessionResource resource,string scope)
    {
        if (SelectedSession?.Id!=chat) return false;
        var key=scope switch { "chat"=>chat, "project"=>ProjectResourceKey(ProjectDirectory),
            "all chats"=>GlobalResourceRules, _=>null };
        if(key is null || !_sessionRules.TryGetValue(key,out var before))return false;
        return SaveResourceRules(key,before with { Rules=before.Rules.Where(r=>r.Resource.Key!=resource.Key).ToArray() });
    }

    public string ResourceScope(SessionResource resource)
    {
        if (SelectedSession is not { } chat) return "unknown";
        bool Includes(IEnumerable<SessionResourceRule> rules) => rules.Any(x => x.Resource.Key == resource.Key);
        if (Includes(_sessionRules.GetValueOrDefault(chat.Id)?.Rules ?? [])) return "chat";
        if (Includes(ProjectRules(ProjectDirectory))) return "project";
        return Includes(_sessionRules.GetValueOrDefault(GlobalResourceRules)?.Rules ?? []) ? "all chats" : "default";
    }

    public string ResourceAvailability(SessionResource resource)
    {
        if (SelectedSession is not { } chat || !_sessionCatalogs.TryGetValue(chat.Id,out var catalog) ||
            !string.Equals(ProjectDirectory,catalog.Directory,StringComparison.OrdinalIgnoreCase) ||
            !catalog.Value.Resources.Any(item => item.Key == resource.Key && item.Target == resource.Target))
            return "Saved rule · availability unknown";
        return $"Catalog {catalog.ReadAt.ToLocalTime():HH:mm} · {(resource.Enabled ? "enabled" : "disabled")}";
    }

    public bool SetChatResourcePolicy(string id, SessionResource resource, ResourcePolicy policy)
    {
        if (SelectedSession?.Id != id || (!resource.Enabled && policy != ResourcePolicy.Off))
            return false;
        var before = _sessionRules.GetValueOrDefault(id) ?? new([], []);
        var rules = before.Rules.Where(item => item.Resource.Key != resource.Key).Append(new(resource, policy)).ToArray();
        return SaveResourceRules(id, before with { Rules = rules });
    }

    public IReadOnlyList<SessionResource> OutgoingResources(string? id, WorkspaceAction action = WorkspaceAction.None) =>
        SessionResourcePolicy.Outbound(RulesForSession(id), action);

    public async Task<SessionResourceCatalog> LoadSessionResourcesAsync(string id, string directory, bool force = false)
    {
        if (!force && _sessionCatalogs.TryGetValue(id, out var previous) && previous.Directory == directory &&
            DateTimeOffset.UtcNow - previous.ReadAt < TimeSpan.FromMinutes(1)) return previous.Value;
        var existing = _connections.GetValueOrDefault(id)?.Connection;
        var revision=_accountRevision;
        await using var temporary = existing?.IsConnected == true ? null : await CodexAppServerConnection.StartAsync(_lifetime.Token);
        var result = await (temporary ?? existing!).ReadResourceCatalogAsync(directory, _lifetime.Token);
        if (revision!=_accountRevision) throw new InvalidOperationException("Account changed. Refresh resources again.");
        if (_sessionCatalogs.Count >= 12 && !_sessionCatalogs.ContainsKey(id))
            _sessionCatalogs.Remove(_sessionCatalogs.MinBy(entry => entry.Value.ReadAt).Key);
        _sessionCatalogs[id] = (directory, DateTimeOffset.UtcNow, result);
        return result;
    }

    public async Task ApplySkillBlocksAsync()
    {
        if (SelectedSession?.Id is not { } id || IsViewingSubagent) return;
        if (SelectedControlBusy || _connecting.ContainsKey(id)) { ReportStatus("Finish this chat’s turn before reconnecting."); return; }
        if (IsConnectedToSelection)
        {
            if (SelectedControl!.BlockedSkills.SetEquals(SkillBlocks(id))) { ReportStatus("Skill rules are already loaded for this chat."); return; }
            await DisconnectAsync();
        }
        if (SelectedSession?.Id == id) await TakeOverSelectedAsync();
    }

    private string[] SkillBlocks(string id, string? directory = null) => RulesForSession(id, directory)
        .Where(item => item.Policy == ResourcePolicy.Off && item.Resource.Kind == "skill"
            && Path.IsPathFullyQualified(item.Resource.Target))
        .Select(item => item.Resource.Target).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private bool SaveResourceRules(string id, SavedResourceRules next, SavedResourceRules? defaults = null,
        string? projectKey = null, SavedResourceRules? projectRules = null)
    {
        var previous = _sessionRules.GetValueOrDefault(id);
        var oldDefaults = _sessionRules.GetValueOrDefault(GlobalResourceRules);
        var oldProject = projectKey is null ? null : _sessionRules.GetValueOrDefault(projectKey);
        if (projectKey is not null && projectRules is not null) _sessionRules[projectKey] = projectRules;
        if (defaults is not null) _sessionRules[GlobalResourceRules] = defaults;
        if (next.Rules.Length == 0 && next.OwnedPluginDisables.Length == 0) _sessionRules.Remove(id);
        else _sessionRules[id] = next;
        try
        {
            Directory.CreateDirectory(CodexPaths.AppData);
            File.WriteAllText(SessionRulesPath + ".tmp", JsonSerializer.Serialize(_sessionRules));
            File.Move(SessionRulesPath + ".tmp", SessionRulesPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (projectKey is not null)
            {
                if (oldProject is null) _sessionRules.Remove(projectKey);
                else _sessionRules[projectKey] = oldProject;
            }
            if (previous is not null) _sessionRules[id] = previous;
            else _sessionRules.Remove(id);
            if (defaults is not null)
            {
                if (oldDefaults is null) _sessionRules.Remove(GlobalResourceRules);
                else _sessionRules[GlobalResourceRules] = oldDefaults;
            }
            ReportStatus($"Could not save session resources: {ex.Message}");
            return false;
        }
    }

    private static Dictionary<string, SavedResourceRules> ReadSavedResourceRules()
    {
        try
        {
            if (File.Exists(SessionRulesPath) && new FileInfo(SessionRulesPath).Length < 2 * 1024 * 1024)
                return (JsonSerializer.Deserialize<Dictionary<string, SavedResourceRules>>(File.ReadAllText(SessionRulesPath)) ?? [])
                    .Where(entry => entry.Value?.Rules is not null && entry.Value.OwnedPluginDisables is not null
                        && entry.Value.Rules.All(rule => rule?.Resource is not null))
                    .ToDictionary();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return [];
    }
}
