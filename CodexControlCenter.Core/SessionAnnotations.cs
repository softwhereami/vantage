using Microsoft.Data.Sqlite;

namespace CodexControlCenter.Core;

public sealed record SessionAnnotation(string DisplayName = "", bool Pinned = false,
    bool Archived = false, string Notes = "");

public sealed class SessionAnnotations(string databasePath)
{
    public const int MaxNotesLength = 16000;
    public const int MaxNameLength = 160;
    private readonly string _connectionString = new SqliteConnectionStringBuilder
        { DataSource = databasePath }.ToString();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS session_annotations (
                session_id TEXT PRIMARY KEY NOT NULL,
                display_name TEXT NOT NULL,
                pinned INTEGER NOT NULL,
                archived INTEGER NOT NULL,
                notes TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS event_bookmarks (
                session_id TEXT NOT NULL,
                event_id TEXT NOT NULL,
                PRIMARY KEY(session_id,event_id)
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<Dictionary<string, SessionAnnotation>> LoadAsync()
    {
        var result = new Dictionary<string, SessionAnnotation>();
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT session_id, display_name, pinned, archived, notes FROM session_annotations
            WHERE typeof(session_id)='text' AND typeof(display_name)='text' AND typeof(notes)='text'
              AND pinned IN (0,1) AND archived IN (0,1)
              AND length(display_name)<=$names AND length(notes)<=$notes
            """;
        command.Parameters.AddWithValue("$names", MaxNameLength);
        command.Parameters.AddWithValue("$notes", MaxNotesLength);
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            var id = rows.GetString(0);
            var name = rows.GetString(1);
            var notes = rows.GetString(4);
            if (string.IsNullOrWhiteSpace(id) || name.Length > MaxNameLength || notes.Length > MaxNotesLength)
                continue;
            result[id] = new SessionAnnotation(name, rows.GetInt64(2) == 1, rows.GetInt64(3) == 1, notes);
        }
        return result;
    }

    public async Task SaveAsync(string sessionId, SessionAnnotation value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (value.DisplayName.Length > MaxNameLength || value.Notes.Length > MaxNotesLength)
            throw new ArgumentException($"Names allow {MaxNameLength} characters and notes allow {MaxNotesLength}.");
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO session_annotations(session_id,display_name,pinned,archived,notes)
            VALUES ($id,$name,$pinned,$archived,$notes)
            ON CONFLICT(session_id) DO UPDATE SET display_name=excluded.display_name,
                pinned=excluded.pinned, archived=excluded.archived, notes=excluded.notes
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$name", value.DisplayName.Trim());
        command.Parameters.AddWithValue("$pinned", value.Pinned);
        command.Parameters.AddWithValue("$archived", value.Archived);
        command.Parameters.AddWithValue("$notes", value.Notes);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<HashSet<string>> BookmarksAsync(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var result = new HashSet<string>();
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync();
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT event_id FROM event_bookmarks WHERE session_id=$id AND typeof(event_id)='text'
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            var id = rows.GetString(0);
            if (!string.IsNullOrWhiteSpace(id)) result.Add(id);
        }
        return result;
    }

    public async Task<bool> ToggleBookmarkAsync(string sessionId, string eventId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await using var command = db.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$event", eventId);
        command.CommandText = "DELETE FROM event_bookmarks WHERE session_id=$id AND event_id=$event";
        var adding = await command.ExecuteNonQueryAsync() == 0;
        if (adding)
        {
            command.CommandText = "INSERT INTO event_bookmarks(session_id,event_id) VALUES ($id,$event)";
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        return adding;
    }
}
