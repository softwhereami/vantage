using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexControlCenter.Core;

public enum ProjectPathChangeKind { Rename, RootRename, FolderOverride }

public sealed record ProjectPathChangeSnapshot(string ChatId, string Text, IReadOnlyList<long> EntryIds);

public sealed class ProjectPathChanges(string databasePath)
{
    private const int QueueLimit = 64;
    private const int PromptLimit = 3000;
    private const int PromptEntries = 12;
    private const string Heading = "Project path changes since the last message";
    private static readonly JsonSerializerOptions PathText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", ".gradle", ".next", ".nuxt", ".turbo", ".vs", "bin", "build",
        "coverage", "dist", "node_modules", "obj", "out", "target"
    };

    public static string DefaultPath => Path.Combine(CodexPaths.AppData, "project-path-changes.sqlite");

    public void Record(string chatId, string oldPath, string newPath, ProjectPathChangeKind kind)
    {
        var before = Normalize(oldPath);
        var after = Normalize(newPath);
        if (string.IsNullOrWhiteSpace(chatId) || before is null || after is null || before == after
            || Heading.Length + FormatLine(kind, before, after).Length + 1 > PromptLimit) return;

        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO project_path_changes (chat_id, old_path, new_path, kind)
            SELECT $chat, $old, $new, $kind
            WHERE NOT EXISTS (
                SELECT 1 FROM project_path_changes
                WHERE id = (SELECT max(id) FROM project_path_changes WHERE chat_id = $chat)
                  AND old_path = $old AND new_path = $new AND kind = $kind
            );
            DELETE FROM project_path_changes WHERE chat_id = $chat AND id IN (
                SELECT id FROM project_path_changes WHERE chat_id = $chat ORDER BY id DESC LIMIT -1 OFFSET $limit
            );
            """;
        command.Parameters.AddWithValue("$chat", chatId);
        command.Parameters.AddWithValue("$old", before);
        command.Parameters.AddWithValue("$new", after);
        command.Parameters.AddWithValue("$kind", (int)kind);
        command.Parameters.AddWithValue("$limit", QueueLimit);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public ProjectPathChangeSnapshot Prepare(string chatId)
    {
        if (!File.Exists(databasePath)) return new(chatId, "", []);
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT id, old_path, new_path, kind FROM project_path_changes WHERE chat_id = $chat ORDER BY id LIMIT $limit
            """;
        command.Parameters.AddWithValue("$chat", chatId);
        command.Parameters.AddWithValue("$limit", PromptEntries);
        using var rows = command.ExecuteReader();
        var ids = new List<long>();
        var text = new StringBuilder(Heading);
        string? priorDestination = null;
        ProjectPathChangeKind? priorKind = null;
        while (rows.Read())
        {
            var (before, after, kind) = (rows.GetString(1), rows.GetString(2), (ProjectPathChangeKind)rows.GetInt32(3));
            // Keep the intermediate names so every arrow represents a pair emitted by the watcher.
            var next = priorKind == kind && priorDestination == before ? " → " + Quote(after)
                : "\n" + FormatLine(kind, before, after);
            if (text.Length + next.Length > PromptLimit) break;
            text.Append(next);
            ids.Add(rows.GetInt64(0));
            priorDestination = after;
            priorKind = kind;
        }

        return new(chatId, ids.Count == 0 ? "" : text.ToString(), ids.AsReadOnly());
    }

    public void Consume(ProjectPathChangeSnapshot snapshot)
    {
        if (snapshot.EntryIds.Count == 0 || !File.Exists(databasePath)) return;
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM project_path_changes WHERE chat_id = $chat AND id = $id";
        command.Parameters.AddWithValue("$chat", snapshot.ChatId);
        var id = command.Parameters.AddWithValue("$id", 0L);
        foreach (var entry in snapshot.EntryIds)
        {
            id.Value = entry;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public static bool CanTrackFolder(string root) => Normalize(root) is { } path
        && HasNoReparsePoint(Path.GetPathRoot(path)!, path) && Directory.Exists(path);

    public static bool IsObservedRename(string root, string oldPath, string newPath) =>
        IsProjectPath(root, oldPath) && IsProjectPath(root, newPath)
        && HasNoReparsePoint(root, oldPath) && HasNoReparsePoint(root, newPath);

    private static bool IsProjectPath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative == "." || Path.IsPathRooted(relative)) return false;
        return Components(relative).All(part => part != ".." && !ExcludedNames.Contains(part));
    }

    private static bool HasNoReparsePoint(string root, string path)
    {
        var current = root;
        var relative = Path.GetRelativePath(root, path);
        try
        {
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return false;
            foreach (var part in Components(relative).Where(part => part != "."))
            {
                current = Path.Combine(current, part);
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return false;
            }
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string[] Components(string relative) => relative.Split(
        [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    private static string? Normalize(string path) => Path.IsPathFullyQualified(path)
        ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : null;

    private static string Quote(string path) => JsonSerializer.Serialize(path, PathText);

    private static string FormatLine(ProjectPathChangeKind kind, string before, string after)
    {
        var label = kind switch
        {
            ProjectPathChangeKind.FolderOverride => "Project folder selection changed",
            ProjectPathChangeKind.RootRename => "Project folder renamed",
            _ => "Renamed"
        };
        return $"- {label} {Quote(before)} → {Quote(after)}";
    }

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, DefaultTimeout = 1 }.ToString();
        var db = new SqliteConnection(connectionString);
        try
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS project_path_changes (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    chat_id TEXT NOT NULL,
                    old_path TEXT NOT NULL,
                    new_path TEXT NOT NULL,
                    kind INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS project_path_changes_chat ON project_path_changes (chat_id, id);
                """;
            command.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }
}
