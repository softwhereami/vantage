using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record ObservedAgentOverride(string Alias = "", string Notes = "")
{
    public const int MaxAliasLength = 160;
    public const int MaxNotesLength = 6000;
}

public sealed record ObservedAgentChange(string AgentId, string ParentThreadId, string RuntimeName, string? RuntimePath,
    string? Alias, string? Notes)
{
    public static ObservedAgentChange? Between(string agentId, string parentThreadId, string runtimeName,
        string? runtimePath, ObservedAgentOverride original, ObservedAgentOverride current)
    {
        var alias = original.Alias == current.Alias ? null : current.Alias;
        var notes = original.Notes == current.Notes ? null : current.Notes;
        return alias is null && notes is null ? null : new(agentId, parentThreadId, runtimeName, runtimePath, alias, notes);
    }
}

public sealed class ObservedAgentOverrideStore(string directory)
{
    public static string DefaultDirectory => Path.Combine(CodexPaths.AppData, "agent-overrides");

    public ObservedAgentOverride Load(string agentId)
    {
        var path = PathFor(agentId);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > 64 * 1024) throw new InvalidDataException("The saved agent details exceed the size limit.");
            var value = JsonSerializer.Deserialize<ObservedAgentOverride>(file)
                ?? throw new InvalidDataException("The saved agent details are empty.");
            Validate(value);
            return value;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(); }
    }

    public void Save(string agentId, ObservedAgentOverride value)
    {
        Validate(value);
        _ = Load(agentId); // Preserve a damaged record for recovery.
        var path = PathFor(agentId);
        Directory.CreateDirectory(directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private string PathFor(string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(agentId)));
        return Path.Combine(directory, key + ".json");
    }

    private static void Validate(ObservedAgentOverride value)
    {
        if (value.Alias is null || value.Notes is null || value.Alias.Length > ObservedAgentOverride.MaxAliasLength
            || value.Notes.Length > ObservedAgentOverride.MaxNotesLength)
            throw new InvalidDataException("The saved alias or notes are invalid.");
    }
}
