using System.IO;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    public async Task<IReadOnlyList<CodexProjectListing>> DiscoverNamedProjectsAsync()
    {
        await using var connection = await CodexAppServerConnection.StartAsync(_lifetime.Token);
        return (await connection.ListProjectsForImportAsync(_lifetime.Token)).Where(project =>
            !string.IsNullOrWhiteSpace(project.Name) && project.Name.Trim().Length <= 100 &&
            !new[] { "Pinned", "Recents", "Earlier" }.Contains(project.Name.Trim(), StringComparer.OrdinalIgnoreCase)).ToArray();
    }

    public async Task<(int Projects, int Chats, int FolderMatches)> ImportNamedProjectsAsync(IReadOnlyList<CodexProjectListing> chosen, bool includeFolderSuggestions = false)
    {
        if (chosen.Count == 0) return (0, 0, 0);
        await using var connection = await CodexAppServerConnection.StartAsync(_lifetime.Token);
        var exact = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var project in chosen)
        {
            try { exact[project.Id] = await connection.ListProjectSessionIdsAsync(project.Id, _lifetime.Token); }
            catch (AppServerRpcException) { exact[project.Id] = []; }
        }

        var projects = _navigationData.Projects.ToList();
        var assignments = new Dictionary<string, string>(_navigationData.Assignments, StringComparer.OrdinalIgnoreCase);
        var oldCount = assignments.Count;
        var map = new Dictionary<string, NamedProject>(StringComparer.Ordinal);
        foreach (var entry in chosen)
        {
            var label = entry.Name.Trim();
            var project = projects.FirstOrDefault(candidate => candidate.CodexProjectId == entry.Id);
            if (project is null)
            {
                var index = projects.FindIndex(candidate => candidate.CodexProjectId is null &&
                    candidate.Name.Equals(label, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    project = projects[index] with { CodexProjectId = entry.Id };
                    projects[index] = project;
                }
                else
                {
                    var uniqueName = label;
                    for (var suffix = 2; projects.Any(candidate => candidate.Name.Equals(uniqueName, StringComparison.OrdinalIgnoreCase)); suffix++)
                        uniqueName = $"{label} ({suffix})";
                    project = new NamedProject(Guid.NewGuid().ToString("N"), uniqueName, entry.Id);
                    projects.Add(project);
                }
            }
            map[entry.Id] = project;
            foreach (var id in exact[entry.Id].Where(id => Guid.TryParse(id, out _)))
                assignments.TryAdd(id, project.Id);
        }

        var beforeFolderMatches = assignments.Count;
        // Folder matches are suggestions only and require explicit opt-in.
        if (includeFolderSuggestions)
        {
        var roots = chosen.SelectMany(entry => entry.Roots.Select(root => (Path: NormalizeProjectRoot(root), Project: map[entry.Id].Id)))
            .Where(entry => entry.Path is not null)
            .GroupBy(entry => entry.Path!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(entry => entry.Project).Distinct().Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().Project, StringComparer.OrdinalIgnoreCase);
        // Exclude relative folders and roots shared by multiple projects.
        foreach (var session in Sessions.Concat(_discoveredSessions).Where(session => !session.IsSubagent).DistinctBy(session => session.Id))
        {
            if (NormalizeProjectRoot(session.WorkingDirectory) is { } path && roots.TryGetValue(path, out var project))
                assignments.TryAdd(session.Id, project);
        }
        }
        _lifetime.Token.ThrowIfCancellationRequested();
        SaveNavigation(new ProjectNavigationData(projects, assignments));
        return (map.Count, assignments.Count - oldCount, assignments.Count - beforeFolderMatches);
    }

    private static string? NormalizeProjectRoot(string path)
    {
        try { return Path.IsPathFullyQualified(path) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : null; }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return null; }
    }
}
