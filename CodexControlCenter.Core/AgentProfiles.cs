using System.Text.Json;

namespace CodexControlCenter.Core;

public enum ResourcePolicy { Always, WhenNeeded, Once, Off, Ask }

public sealed record AgentProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Model { get; init; } = "";
    public string Effort { get; init; } = "";
    public string Persona { get; init; } = "";
    public string Scope { get; init; } = "";
    public string Vault { get; init; } = "";
    public string Tools { get; init; } = "";
    public string Budget { get; init; } = "";
    public string Environment { get; init; } = "";
    public string Role { get; init; } = "";
    public string Lifetime { get; init; } = "One task";
    public Dictionary<string, ResourcePolicy> Resources { get; init; } = new();
    public override string ToString() => Name;
}

public sealed record AgentPlan(AgentProfile[] Profiles, Dictionary<Guid,string> Tasks, int Concurrency)
{
    public int RequestedConcurrency => Math.Clamp(Concurrency,1,Math.Max(1,Profiles.Length));
}

public sealed class AgentProfileStore(string path)
{
    public string? LoadError { get; private set; }

    public static string DefaultPath => Path.Combine(CodexPaths.AppData, "agent-profiles.json");

    public List<AgentProfile> Load()
    {
        LoadError = null;
        try
        {
            if (!File.Exists(path)) return new();
            return JsonSerializer.Deserialize<List<AgentProfile>>(File.ReadAllText(path))
                ?? throw new JsonException("Expected a profile list.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadError = ex.Message;
            return new();
        }
    }

    public void Save(IReadOnlyList<AgentProfile> profiles)
    {
        if (LoadError != null) throw new IOException("Existing profiles could not be read. Restore the file before saving.");
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(profiles, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, full, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
