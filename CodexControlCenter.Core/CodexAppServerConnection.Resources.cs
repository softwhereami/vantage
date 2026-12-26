using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed partial class CodexAppServerConnection
{
    public IReadOnlyList<string>? DisabledPluginIds { get; private set; }

    private void ReadDisabledPlugins(JsonElement result)
    {
        DisabledPluginIds = result.TryGetProperty("disabledPluginIds", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!).ToArray()
            : null;
    }

    internal static object[] BuildTurnInput(string prompt, IReadOnlyList<SessionResource>? resources,
        IReadOnlyList<string>? imagePaths = null)
    {
        var input = new List<object>();
        if (prompt.Length > 0 || imagePaths is not { Count: > 0 })
            input.Add(new { type = "text", text = prompt, textElements = Array.Empty<object>() });
        foreach (var path in imagePaths ?? [])
            input.Add(new { type = "localImage", path });
        foreach (var resource in resources ?? [])
        {
            if (resource.Kind == "skill")
                input.Add(new { type = "skill", name = resource.Name, path = resource.Target });
            else if (resource.Kind == "plugin")
                input.Add(new { type = "mention", name = resource.Name, path = $"plugin://{resource.Id}" });
        }
        return input.ToArray();
    }

    public async Task<SessionResourceCatalog> ReadResourceCatalogAsync(string directory, CancellationToken cancellationToken = default)
    {
        var cwd = Path.GetFullPath(directory);
        var resources = new List<SessionResource>();
        var warnings = new List<string>();
        try
        {
            var result = await RequestAsync("skills/list", new { cwds = new[] { cwd }, forceReload = true }, cancellationToken);
            foreach (var group in Entries(result, "data"))
            foreach (var skill in Entries(group, "skills"))
            {
                var name = Text(skill, "name");
                var path = Text(skill, "path");
                if (name.Length > 0 && Path.IsPathFullyQualified(path))
                    resources.Add(new SessionResource("skill", path, name, path, Flag(skill, "enabled")));
            }
        }
        catch (AppServerRpcException) { warnings.Add("Skill catalog unavailable."); }
        try
        {
            var result = await RequestAsync("plugin/installed", new { cwds = new[] { cwd } }, cancellationToken);
            foreach (var market in Entries(result, "marketplaces"))
            foreach (var plugin in Entries(market, "plugins"))
            {
                var id = Text(plugin, "id");
                var name = PluginLabel(plugin);
                if (name.Length > 0 && id.Length > 0 && Flag(plugin, "installed"))
                    resources.Add(new SessionResource("plugin", id, name, id, Flag(plugin, "enabled")));
            }
        }
        catch (AppServerRpcException) { warnings.Add("Installed plugin catalog unavailable."); }
        return new(resources.DistinctBy(item => item.Key).OrderBy(item => item.Kind).ThenBy(item => item.Name).ToArray(),
            warnings.Count == 0 ? null : string.Join(" ", warnings));
    }

    internal static string PluginLabel(JsonElement plugin)
    {
        var name = plugin.ValueKind == JsonValueKind.Object && plugin.TryGetProperty("interface", out var ui)
            ? Text(ui, "displayName").Trim() : "";
        if (name.Length == 0) name = Text(plugin, "name").Trim();
        if (name.Length == 0) name = Text(plugin, "id").Split('@')[0].Trim();
        return name;
    }

    private static IEnumerable<JsonElement> Entries(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static string Text(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private static bool Flag(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
}
