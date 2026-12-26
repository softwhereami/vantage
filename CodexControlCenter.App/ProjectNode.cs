using System.Collections.ObjectModel;
using System.IO;

namespace CodexControlCenter.App;

public sealed class ProjectNode
{
    public ProjectNode(string fullPath, bool isDirectory, bool placeholder = false)
    {
        FullPath = fullPath;
        Name = placeholder ? "Loading…" : Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(Name)) Name = fullPath;
        IsDirectory = isDirectory;
        IsPlaceholder = placeholder;
        if (isDirectory && !placeholder) Children.Add(new ProjectNode("", false, true));
    }

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public bool IsPlaceholder { get; }
    public bool IsLoaded { get; private set; }
    public ObservableCollection<ProjectNode> Children { get; } = [];

    public async Task LoadChildrenAsync(bool refresh = false)
    {
        if (!IsDirectory || (IsLoaded && !refresh)) return;
        IsLoaded = true;
        try
        {
            var children = await Task.Run(() => Directory.EnumerateFileSystemEntries(FullPath)
                .Where(path => !Ignored(Path.GetFileName(path)))
                .Select(path => new { Path = path, Directory = Directory.Exists(path) })
                .OrderByDescending(x => x.Directory)
                .ThenBy(x => Path.GetFileName(x.Path), StringComparer.OrdinalIgnoreCase)
                .Take(5000)
                .ToArray());
            var previous = Children.Where(child => !child.IsPlaceholder)
                .ToDictionary(child => child.FullPath, StringComparer.OrdinalIgnoreCase);
            Children.Clear();
            foreach (var child in children)
                Children.Add(previous.TryGetValue(child.Path, out var existing) && existing.IsDirectory == child.Directory
                    ? existing : new ProjectNode(child.Path, child.Directory));
        }
        catch (Exception ex)
        {
            Children.Clear();
            Children.Add(new ProjectNode("", false, true));
            IsLoaded = false;
            throw new IOException($"Could not read {FullPath}: {ex.Message}", ex);
        }
    }

    private static readonly HashSet<string> Exclusions = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", ".git", "build", "dist", "bin", "obj", "target", ".venv", "__pycache__" };

    private static bool Ignored(string name) => Exclusions.Contains(name);
}
