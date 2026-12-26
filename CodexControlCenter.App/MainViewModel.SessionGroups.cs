using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows.Data;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    public sealed record NamedProject(string Id, string Name, string? CodexProjectId = null);
    public sealed record ProjectNavigationData(List<NamedProject> Projects, Dictionary<string, string> Assignments);
    private ProjectNavigationData _navigationData = new([], []);
    private HashSet<string> _recentIds = [];
    private bool _showOlderSessions;
    private static string NavigationPath => Path.Combine(CodexPaths.AppData, "session-projects.json");
    public IReadOnlyList<NamedProject> NamedProjects => _navigationData.Projects;
    public ListCollectionView SessionNavigationView { get; private set; } = null!;
    public bool ShowOlderSessions
    {
        get => _showOlderSessions;
        set
        {
            if (_showOlderSessions == value) return;
            _showOlderSessions = value;
            Changed();
            RefreshNavigationView();
        }
    }

    private void InitializeSessionGroups()
    {
        try
        {
            if (File.Exists(NavigationPath))
                _navigationData = JsonSerializer.Deserialize<ProjectNavigationData>(File.ReadAllText(NavigationPath)) ?? new([], []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { _navigationLoadError = ex.Message; }
        SessionNavigationView = new ListCollectionView((IList)Sessions);
        SessionNavigationView.GroupDescriptions.Add(new SessionGroupDescription(this));
        UpdateGroupNames();
        SessionNavigationView.Filter = item => item is SessionInfo session &&
            (_showOlderSessions || !string.IsNullOrWhiteSpace(SessionFilter) || AnnotationFor(session.Id).Pinned ||
             _recentIds.Contains(session.Id) || session.Id == SelectedSession?.Id);
    }

    private string? ProjectId(SessionInfo session) => _navigationData.Assignments.GetValueOrDefault(session.Id);
    private string SessionGroup(SessionInfo session)
    {
        if (AnnotationFor(session.Id).Pinned) return "Pinned";
        var project = _navigationData.Projects.FirstOrDefault(p => p.Id == ProjectId(session));
        if (project is not null) return project.Name;
        return _recentIds.Contains(session.Id) ? "Recents" : "Earlier";
    }
    private int SessionGroupOrder(SessionInfo session)
    {
        if (AnnotationFor(session.Id).Pinned) return 0;
        var index = _navigationData.Projects.FindIndex(p => p.Id == ProjectId(session));
        return index >= 0 ? index + 1 : _recentIds.Contains(session.Id) ? int.MaxValue - 1 : int.MaxValue;
    }
    private void UpdateRecentIds(IEnumerable<SessionInfo> rows) =>
        _recentIds = rows.Where(session => !AnnotationFor(session.Id).Pinned)
            .OrderByDescending(session => session.LastActivityAt)
            .GroupBy(ProjectId).SelectMany(group => group.Take(group.Key is null ? 10 : 6))
            .Select(session => session.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private void UpdateGroupNames()
    {
        var names = SessionNavigationView.GroupDescriptions[0].GroupNames;
        names.Clear();
        names.Add("Pinned");
        foreach (var project in NamedProjects) names.Add(project.Name);
        names.Add("Recents");
    }

    private void RefreshNavigationView()
    {
        var selected = SelectedSession;
        _refreshingSessionRows = true;
        try
        {
            var ordered = Sessions.OrderBy(SessionGroupOrder).ThenByDescending(s => s.LastActivityAt).ToArray();
            for (var i = 0; i < ordered.Length; i++)
            {
                var current = Sessions.IndexOf(ordered[i]);
                if (current != i) Sessions.Move(current, i);
            }
            using var deferred = SessionNavigationView.DeferRefresh();
            UpdateGroupNames();
        }
        finally { _refreshingSessionRows = false; }
        if (selected is not null) Changed(nameof(SelectedSession));
    }

    private string? _navigationLoadError;
    private void SaveNavigation(ProjectNavigationData data)
    {
        if (_navigationLoadError is not null) throw new IOException($"Could not read project assignments: {_navigationLoadError}");
        Directory.CreateDirectory(Path.GetDirectoryName(NavigationPath)!);
        var temporary = NavigationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(data));
            File.Move(temporary, NavigationPath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        _navigationData = data;
        UpdateRecentIds(Sessions);
        RefreshNavigationView();
        Changed(nameof(NamedProjects));
    }
    public NamedProject CreateNamedProject(string name)
    {
        name = ValidateProjectName(name);
        var project = new NamedProject(Guid.NewGuid().ToString("N"), name);
        SaveNavigation(_navigationData with { Projects = [.. NamedProjects, project] });
        return project;
    }
    public void RenameNamedProject(string id, string name)
    {
        name = ValidateProjectName(name, id);
        SaveNavigation(_navigationData with { Projects = NamedProjects.Select(p => p.Id == id ? p with { Name = name } : p).ToList() });
    }
    private string ValidateProjectName(string name, string? id = null)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Length > 100 || name.Equals("Pinned", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Recents", StringComparison.OrdinalIgnoreCase) || name.Equals("Earlier", StringComparison.OrdinalIgnoreCase) ||
            NamedProjects.Any(p => p.Id != id && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Choose a unique project name of 1–100 characters.");
        return name;
    }
    public void AssignNamedProject(string sessionId, string? projectId)
    {
        var assignments = new Dictionary<string, string>(_navigationData.Assignments, StringComparer.OrdinalIgnoreCase);
        if (projectId is null) assignments.Remove(sessionId);
        else if (NamedProjects.Any(p => p.Id == projectId)) assignments[sessionId] = projectId;
        else throw new ArgumentException("Project was not found.");
        SaveNavigation(_navigationData with { Assignments = assignments });
    }
    private sealed class SessionGroupDescription(MainViewModel owner) : GroupDescription
    {
        public override object GroupNameFromItem(object item, int level, System.Globalization.CultureInfo culture)
            => item is SessionInfo session ? owner.SessionGroup(session) : "Earlier";
    }
}
