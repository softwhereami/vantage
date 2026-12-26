using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record CodexProjectListing(string Id, string Name, IReadOnlyList<string> Roots);

public sealed partial class CodexAppServerConnection
{
    private const int ProjectListingPageLimit = 20;

    public async Task<IReadOnlyList<CodexProjectListing>> ListProjectsForImportAsync(CancellationToken token)
    {
        var projects = new Dictionary<string, CodexProjectListing>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < ProjectListingPageLimit; page++)
        {
            var result = await RequestAsync("project/list", new { limit = 100, cursor }, token);
            foreach (var project in Entries(result, "data"))
            {
                var id = Text(project, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var name = Text(project, "name");
                var roots = Entries(project, "roots").Select(root => Text(root, "path"))
                    .Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                projects[id] = new(id, string.IsNullOrWhiteSpace(name) ? id : name, roots);
            }
            cursor = Text(result, "nextCursor");
            if (string.IsNullOrEmpty(cursor)) return projects.Values.ToArray();
            if (!cursors.Add(cursor)) throw new InvalidDataException("Codex repeated a project-list cursor.");
        }
        throw new InvalidDataException("The Codex project list exceeded the import page limit.");
    }

    public async Task<IReadOnlyList<string>> ListProjectSessionIdsAsync(string projectId, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var threads = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < ProjectListingPageLimit; page++)
        {
            var result = await RequestAsync("thread/list", new { projectId, limit = 100, cursor, useStateDbOnly = true }, token);
            foreach (var thread in Entries(result, "data"))
            {
                if (!string.Equals(Text(thread, "projectId"), projectId, StringComparison.Ordinal)) continue;
                var id = Text(thread, "id");
                if (!string.IsNullOrWhiteSpace(id)) threads.Add(id);
            }
            cursor = Text(result, "nextCursor");
            if (string.IsNullOrEmpty(cursor)) return threads.ToArray();
            if (!cursors.Add(cursor)) throw new InvalidDataException("Codex repeated a thread-list cursor.");
        }
        throw new InvalidDataException("The Codex project chat list exceeded the import page limit.");
    }
}
