using System.Text.Json;

namespace CodexControlCenter.Core;

public record LocalPlanItem(Guid Id, string Title, string Kind, Guid? ParentId, string Assignee, bool Completed, List<Guid> DependsOn);

public sealed class LocalTaskPlanStore(string path)
{
    private static readonly object Gate = new();

    public List<LocalPlanItem> Load(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (Gate)
        {
            return SessionItems(Read(), sessionId);
        }
    }

    public void Save(string sessionId, IReadOnlyList<LocalPlanItem> items)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(items);
        Update(sessionId, _ => items.ToList());
    }

    public List<LocalPlanItem> Update(string sessionId, Func<List<LocalPlanItem>, List<LocalPlanItem>> change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(change);
        lock (Gate)
        {
            var plans = Read();
            var items = change(SessionItems(plans, sessionId));
            Validate(items);
            plans[sessionId] = items;
            var fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(plans));
                File.Move(temp, fullPath, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return items;
        }
    }

    public List<LocalPlanItem> CreateItem(string sessionId, Guid id, string title, Guid? goalId) =>
        Update(sessionId, items =>
        {
            var item = new LocalPlanItem(id, title.Trim(), goalId is null ? "Goal" : "Task", goalId, "", false, []);
            if (items.FirstOrDefault(existing => existing.Id == id) is { } existing)
            {
                if (existing.Title != item.Title || existing.Kind != item.Kind || existing.ParentId != item.ParentId)
                    throw new InvalidOperationException("This proposal already has an item in the plan.");
                return items;
            }
            items.Add(item);
            return items;
        });

    public List<LocalPlanItem> SetCompleted(string sessionId, Guid id, bool completed) =>
        Update(sessionId, items =>
        {
            var index = items.FindIndex(item => item.Id == id);
            if (index < 0) throw new InvalidOperationException("This item is no longer in the plan.");
            items[index] = items[index] with { Completed = completed };
            return items;
        });

    public static bool IsBlocked(LocalPlanItem item, IReadOnlyList<LocalPlanItem> items) =>
        item.DependsOn.Any(id => !items.Any(other => other.Id == id && other.Completed));

    private static List<LocalPlanItem> SessionItems(Dictionary<string, List<LocalPlanItem>> plans, string sessionId)
    {
        if (!plans.TryGetValue(sessionId, out var items)) return [];
        if (items is null || items.Any(item => item is null || item.DependsOn is null || item.Title is null))
            throw new InvalidDataException("Invalid task plan data.");
        return items;
    }

    private Dictionary<string, List<LocalPlanItem>> Read() => File.Exists(path)
        ? JsonSerializer.Deserialize<Dictionary<string, List<LocalPlanItem>>>(File.ReadAllText(path))
          ?? throw new InvalidDataException("Invalid task plan data.")
        : new();

    private static void Validate(IReadOnlyList<LocalPlanItem> items)
    {
        if (items.Any(x => x.Id == Guid.Empty || string.IsNullOrWhiteSpace(x.Title) || x.DependsOn is null))
            throw new ArgumentException("Each plan item needs an ID, title and dependency list.");
        if (items.Select(x => x.Id).Distinct().Count() != items.Count)
            throw new ArgumentException("Plan item IDs must be unique.");
        var byId = items.ToDictionary(x => x.Id);
        foreach (var item in items)
        {
            var parentKind = item.Kind switch { "Goal" => null, "Task" => "Goal", "Subtask" => "Task", _ => throw new ArgumentException("Unknown plan item kind.") };
            if (parentKind is null ? item.ParentId is not null : item.ParentId is null || !byId.TryGetValue(item.ParentId.Value, out var parent) || parent.Kind != parentKind)
                throw new ArgumentException("Invalid plan hierarchy.");
            if (item.DependsOn.Distinct().Count() != item.DependsOn.Count || item.DependsOn.Any(id => id == item.Id || !byId.ContainsKey(id)))
                throw new ArgumentException("Dependencies must refer to other items in this session.");
            if (item.Completed && IsBlocked(item, items))
                throw new ArgumentException("A blocked item cannot be completed.");
        }
        var visiting = new HashSet<Guid>();
        var visited = new HashSet<Guid>();
        void Visit(Guid id)
        {
            if (visited.Contains(id)) return;
            if (!visiting.Add(id)) throw new ArgumentException("Dependency cycle detected.");
            foreach (var dependency in byId[id].DependsOn) Visit(dependency);
            visiting.Remove(id);
            visited.Add(id);
        }
        foreach (var item in items) Visit(item.Id);
    }
}
