using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexControlCenter.Core;

public sealed class EventStore(string databasePath, bool sessionOnly = false) : IDisposable
{
    private const int ImportRevision = 3;
    private readonly SemaphoreSlim _import = new(1, 1);
    private readonly string _connectionString = CreateConnectionString(databasePath, sessionOnly);
    private SqliteConnection? _keeper;

    private static string CreateConnectionString(string path, bool sessionOnly) => new SqliteConnectionStringBuilder
    {
        DataSource = sessionOnly ? "vantage-session-" + Guid.NewGuid().ToString("N") : path,
        Mode = sessionOnly ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
        Cache = sessionOnly ? SqliteCacheMode.Shared : SqliteCacheMode.Default,
        Pooling = !sessionOnly
    }.ToString();

    public void Dispose()
    {
        _keeper?.Dispose();
        _keeper = null;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (sessionOnly)
        {
            if (_keeper is null)
            {
                _keeper = new SqliteConnection(_connectionString);
                await _keeper.OpenAsync(cancellationToken);
            }
        }
        else Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await ExecuteAsync(connection, sessionOnly ? "PRAGMA journal_mode=MEMORY;" : "PRAGMA journal_mode=WAL;", cancellationToken);
        await ExecuteAsync(connection, "PRAGMA busy_timeout=5000;", cancellationToken);
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS events (
                row_id INTEGER PRIMARY KEY,
                event_id TEXT NOT NULL UNIQUE,
                session_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                title TEXT NOT NULL,
                detail TEXT NOT NULL,
                timestamp TEXT NOT NULL,
                turn_id TEXT,
                source TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS events_session_time ON events(session_id, timestamp DESC);
            CREATE TABLE IF NOT EXISTS cached_sessions (
                session_id TEXT PRIMARY KEY,
                metadata_json TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS usage_snapshots (
                session_id TEXT PRIMARY KEY,
                observed_at TEXT NOT NULL,
                snapshot_json TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS imports (
                log_path TEXT PRIMARY KEY,
                length INTEGER NOT NULL,
                last_write_ticks INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS import_offsets (
                log_path TEXT PRIMARY KEY,
                byte_offset INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS import_revisions (
                log_path TEXT PRIMARY KEY,
                revision INTEGER NOT NULL
            );
            CREATE VIRTUAL TABLE IF NOT EXISTS events_fts USING fts5(
                title, detail, content='events', content_rowid='row_id'
            );
            CREATE TRIGGER IF NOT EXISTS events_ai AFTER INSERT ON events BEGIN
                INSERT INTO events_fts(rowid, title, detail) VALUES (new.row_id, new.title, new.detail);
            END;
            CREATE TRIGGER IF NOT EXISTS events_au AFTER UPDATE OF title,detail ON events BEGIN
                INSERT INTO events_fts(events_fts,rowid,title,detail) VALUES ('delete',old.row_id,old.title,old.detail);
                INSERT INTO events_fts(rowid,title,detail) VALUES (new.row_id,new.title,new.detail);
            END;
            """, cancellationToken);
        await using var schema = connection.CreateCommand();
        schema.CommandText = "SELECT COUNT(*) FROM pragma_table_info('events') WHERE name='exit_code'";
        if ((long)(await schema.ExecuteScalarAsync(cancellationToken))! == 0)
            await ExecuteAsync(connection, "ALTER TABLE events ADD COLUMN exit_code INTEGER;", cancellationToken);
        schema.CommandText = "SELECT COUNT(*) FROM pragma_table_info('events') WHERE name='test_run'";
        if ((long)(await schema.ExecuteScalarAsync(cancellationToken))! == 0)
            await ExecuteAsync(connection, "ALTER TABLE events ADD COLUMN test_run TEXT;", cancellationToken);
        schema.CommandText = "SELECT COUNT(*) FROM pragma_table_info('events') WHERE name='changed_paths'";
        if ((long)(await schema.ExecuteScalarAsync(cancellationToken))! == 0)
            await ExecuteAsync(connection, "ALTER TABLE events ADD COLUMN changed_paths TEXT;", cancellationToken);
    }

    public async Task<int> ImportAsync(SessionInfo session, RolloutReader reader,
        CancellationToken cancellationToken = default)
    {
        await _import.WaitAsync(cancellationToken);
        try { return await ImportCoreAsync(session, reader, cancellationToken); }
        finally { _import.Release(); }
    }

    private async Task<int> ImportCoreAsync(SessionInfo session, RolloutReader reader,
        CancellationToken cancellationToken)
    {
        var file = new FileInfo(session.LogPath);
        if (!file.Exists) return 0;
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var previousLength = -1L;
        var previousOffset = 0L;
        await using (var check = connection.CreateCommand())
        {
            check.CommandText = """
                SELECT i.length,i.last_write_ticks,COALESCE(o.byte_offset,0),COALESCE(r.revision,0)
                FROM imports i LEFT JOIN import_offsets o ON o.log_path=i.log_path
                LEFT JOIN import_revisions r ON r.log_path=i.log_path
                WHERE i.log_path=$path
                """;
            check.Parameters.AddWithValue("$path", session.LogPath);
            await using var result = await check.ExecuteReaderAsync(cancellationToken);
            if (await result.ReadAsync(cancellationToken))
            {
                previousLength = result.GetInt64(0);
                var currentRevision = result.GetInt64(3) == ImportRevision;
                previousOffset = currentRevision ? result.GetInt64(2) : 0;
                if (currentRevision && previousLength == file.Length
                    && result.GetInt64(1) == file.LastWriteTimeUtc.Ticks) return 0;
            }
        }

        var count = 0;
        var incremental = !session.IsCompressed && file.Length > previousLength;
        var offset = incremental ? previousOffset : 0;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var metadata = connection.CreateCommand())
        {
            metadata.Transaction = (SqliteTransaction)transaction;
            metadata.CommandText = """
                INSERT INTO cached_sessions(session_id,metadata_json) VALUES($session,$json)
                ON CONFLICT(session_id) DO UPDATE SET metadata_json=excluded.metadata_json
                """;
            metadata.Parameters.AddWithValue("$session", session.Id);
            metadata.Parameters.AddWithValue("$json", JsonSerializer.Serialize(session));
            await metadata.ExecuteNonQueryAsync(cancellationToken);
        }
        var lines = session.IsCompressed
            ? ReadCompressedAsync(reader, session.LogPath, cancellationToken)
            : reader.ReadJsonlFromOffsetAsync(session.LogPath, offset, cancellationToken);
        await foreach (var record in lines)
        {
            var line = record.Line;
            if (!session.IsCompressed) offset = record.EndOffset;
            ParsedRecord parsed;
            try { parsed = RolloutParser.Parse(session.Id, line); }
            catch (JsonException) { continue; } // A live final line may be incomplete.
            if (parsed.Event is { } activity)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = (SqliteTransaction)transaction;
                command.CommandText = """
                    INSERT INTO events
                    (event_id,session_id,kind,title,detail,timestamp,turn_id,source,test_run,exit_code,changed_paths)
                    VALUES ($id,$session,$kind,$title,$detail,$time,$turn,$source,$testRun,$exitCode,$paths)
                    ON CONFLICT(event_id) DO UPDATE SET title=excluded.title,
                        detail=CASE WHEN excluded.kind='FileChange' AND length(events.detail)>length(excluded.detail)
                            THEN events.detail ELSE excluded.detail END,
                        changed_paths=COALESCE(excluded.changed_paths,events.changed_paths),
                        test_run=excluded.test_run,exit_code=COALESCE(excluded.exit_code,events.exit_code)
                    WHERE (excluded.kind='FileChange' AND events.kind='FileChange' AND
                        (length(excluded.detail)>length(events.detail) OR events.changed_paths IS NULL AND excluded.changed_paths IS NOT NULL))
                    OR (excluded.kind='CommandExecution' AND events.kind='CommandExecution'
                        AND excluded.test_run IS NOT NULL AND events.test_run IS NULL)
                    """;
                command.Parameters.AddWithValue("$id", activity.Id);
                command.Parameters.AddWithValue("$session", activity.SessionId);
                command.Parameters.AddWithValue("$kind", activity.Kind);
                command.Parameters.AddWithValue("$title", activity.Title);
                command.Parameters.AddWithValue("$detail", activity.Detail);
                command.Parameters.AddWithValue("$time", activity.Timestamp.ToString("O"));
                command.Parameters.AddWithValue("$turn", (object?)activity.TurnId ?? DBNull.Value);
                command.Parameters.AddWithValue("$source", activity.Source);
                command.Parameters.AddWithValue("$paths", (object?)activity.ChangedPaths ?? DBNull.Value);
                command.Parameters.AddWithValue("$exitCode", (object?)activity.ExitCode ?? DBNull.Value);
                command.Parameters.AddWithValue("$testRun", activity.TestRun is { } testRun ? JsonSerializer.Serialize(testRun) : DBNull.Value);
                count += await command.ExecuteNonQueryAsync(cancellationToken);
            }
            if (parsed.Usage is { } usage)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = (SqliteTransaction)transaction;
                command.CommandText = """
                    INSERT INTO usage_snapshots(session_id,observed_at,snapshot_json)
                    VALUES($session,$observed,$json)
                    ON CONFLICT(session_id) DO UPDATE SET
                        observed_at=excluded.observed_at,
                        snapshot_json=excluded.snapshot_json
                    WHERE excluded.observed_at >= usage_snapshots.observed_at
                    """;
                command.Parameters.AddWithValue("$session", usage.SessionId);
                command.Parameters.AddWithValue("$observed", usage.ObservedAt.ToString("O"));
                command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(usage));
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        if (!session.IsCompressed)
        {
            await using var position = connection.CreateCommand();
            position.Transaction = (SqliteTransaction)transaction;
            position.CommandText = """
                INSERT INTO import_offsets(log_path,byte_offset) VALUES($path,$offset)
                ON CONFLICT(log_path) DO UPDATE SET byte_offset=excluded.byte_offset
                """;
            position.Parameters.AddWithValue("$path", session.LogPath);
            position.Parameters.AddWithValue("$offset", offset);
            await position.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var mark = connection.CreateCommand())
        {
            mark.Transaction = (SqliteTransaction)transaction;
            mark.CommandText = """
                INSERT INTO imports(log_path,length,last_write_ticks)
                VALUES($path,$length,$ticks)
                ON CONFLICT(log_path) DO UPDATE SET length=excluded.length,
                    last_write_ticks=excluded.last_write_ticks;
                INSERT INTO import_revisions(log_path,revision) VALUES($path,$revision)
                ON CONFLICT(log_path) DO UPDATE SET revision=excluded.revision;
                """;
            mark.Parameters.AddWithValue("$path", session.LogPath);
            mark.Parameters.AddWithValue("$length", file.Length);
            mark.Parameters.AddWithValue("$ticks", file.LastWriteTimeUtc.Ticks);
            mark.Parameters.AddWithValue("$revision", ImportRevision);
            await mark.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return count;
    }

    public async Task<IReadOnlyList<SessionInfo>> CachedSessionsAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT metadata_json FROM cached_sessions";
        var sessions = new List<SessionInfo>();
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            try
            {
                if (JsonSerializer.Deserialize<SessionInfo>(rows.GetString(0)) is { } session)
                    sessions.Add(session with { LogPath = "" });
            }
            catch (JsonException) { }
        }
        return sessions;
    }

    private static async IAsyncEnumerable<(string Line, long EndOffset)> ReadCompressedAsync(
        RolloutReader reader, string path,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var line in reader.ReadLinesAsync(path, cancellationToken))
            yield return (line, 0);
    }

    public Task<IReadOnlyList<ActivityEvent>> RecentAsync(string sessionId, int limit = 300,
        CancellationToken cancellationToken = default) => RecentAsync([sessionId], limit, cancellationToken);

    public async Task<IReadOnlyList<ActivityEvent>> RecentAsync(IReadOnlyList<string> sessionIds, int limit,
        CancellationToken cancellationToken = default, bool fileChangesOnly = false)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT event_id,session_id,kind,title,
                CASE kind WHEN 'FileChange' THEN detail ELSE substr(detail,1,4096) END,timestamp,turn_id,source,test_run,exit_code,changed_paths
            FROM events WHERE session_id IN (SELECT value FROM json_each($sessions))
            AND ($fileChangesOnly = 0 OR kind = 'FileChange')
            ORDER BY timestamp DESC, row_id DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$sessions", System.Text.Json.JsonSerializer.Serialize(sessionIds));
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$fileChangesOnly", fileChangesOnly ? 1 : 0);
        var events = new List<ActivityEvent>();
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken)) events.Add(ReadEvent(rows));
        events.Reverse();
        return events;
    }

    public async Task<IReadOnlyList<ActivityEvent>> RecentMessagesAsync(IReadOnlyList<string> sessionIds, int limit,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT event_id,session_id,kind,title,detail,timestamp,turn_id,source,test_run,exit_code,changed_paths
            FROM events WHERE session_id IN (SELECT value FROM json_each($sessions))
            AND kind IN ('UserMessage','AgentMessage')
            ORDER BY timestamp DESC, row_id DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$sessions", System.Text.Json.JsonSerializer.Serialize(sessionIds));
        command.Parameters.AddWithValue("$limit", limit);
        var events = new List<ActivityEvent>();
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken)) events.Add(ReadEvent(rows));
        events.Reverse();
        return events;
    }

    public async Task<string?> DetailAsync(string eventId, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT detail FROM events WHERE event_id=$id";
        command.Parameters.AddWithValue("$id", eventId);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    public sealed record ReviewSnapshot(IReadOnlyList<ActivityEvent> Events, long ThroughRow, bool More);

    public async Task<ActivityEvent?> ReadEventAsync(string id, IReadOnlyList<string> sessionIds, CancellationToken token)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT event_id,session_id,kind,title,detail,timestamp,turn_id,source,test_run,exit_code,changed_paths FROM events
            WHERE event_id=$id AND session_id IN (SELECT value FROM json_each($sessions))
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$sessions", JsonSerializer.Serialize(sessionIds));
        await using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? ReadEvent(row) : null;
    }

    public async Task<ReviewSnapshot> ReviewActivityAsync(IReadOnlyList<string> sessionIds,
        long afterRow, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(max(row_id),0) FROM events";
        var through = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        command.CommandText = """
            SELECT event_id,session_id,kind,title,detail,timestamp,turn_id,source,test_run,exit_code,changed_paths,row_id FROM events
            WHERE session_id IN (SELECT value FROM json_each($sessions))
            AND row_id > $after AND row_id <= $through
            AND (kind IN ('FileChange','Test','Permission') OR
                (kind = 'CommandExecution' AND (lower(title) LIKE '%test%' OR lower(title) LIKE '%check%')))
            ORDER BY row_id LIMIT 201
            """;
        command.Parameters.AddWithValue("$sessions", JsonSerializer.Serialize(sessionIds));
        command.Parameters.AddWithValue("$after", afterRow <= through ? afterRow : 0);
        command.Parameters.AddWithValue("$through", through);
        var events = new List<ActivityEvent>();
        var throughPage = through;
        var more = false;
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            if (events.Count == 200) { more = true; break; }
            events.Add(ReadEvent(rows));
            throughPage = rows.GetInt64(11);
        }
        events.Reverse();
        return new(events, more ? throughPage : through, more);
    }

    public async Task RecordLocalAsync(ActivityEvent activity, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO events
            (event_id,session_id,kind,title,detail,timestamp,turn_id,source,test_run,exit_code,changed_paths)
            VALUES ($id,$session,$kind,$title,$detail,$time,$turn,$source,$testRun,$exitCode,$paths)
            """;
        command.Parameters.AddWithValue("$id", activity.Id);
        command.Parameters.AddWithValue("$session", activity.SessionId);
        command.Parameters.AddWithValue("$kind", activity.Kind);
        command.Parameters.AddWithValue("$title", activity.Title);
        command.Parameters.AddWithValue("$detail", activity.Detail);
        command.Parameters.AddWithValue("$time", activity.Timestamp.ToString("O"));
        command.Parameters.AddWithValue("$turn", (object?)activity.TurnId ?? DBNull.Value);
        command.Parameters.AddWithValue("$source", activity.Source);
        command.Parameters.AddWithValue("$paths", (object?)activity.ChangedPaths ?? DBNull.Value);
        command.Parameters.AddWithValue("$exitCode", (object?)activity.ExitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$testRun", activity.TestRun is { } testRun ? JsonSerializer.Serialize(testRun) : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public IAsyncEnumerable<ActivityEvent> ReadSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        ReadSessionAsync([sessionId], cancellationToken);

    public async IAsyncEnumerable<ActivityEvent> ReadSessionAsync(
        IReadOnlyList<string> sessionIds, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT event_id,session_id,kind,title,detail,timestamp,turn_id,source,test_run,exit_code,changed_paths
            FROM events WHERE session_id IN (SELECT value FROM json_each($sessions)) ORDER BY timestamp,row_id
            """;
        command.Parameters.AddWithValue("$sessions", System.Text.Json.JsonSerializer.Serialize(sessionIds));
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken)) yield return ReadEvent(rows);
    }

    public Task<IReadOnlyDictionary<string, long>> CountsAsync(string sessionId, CancellationToken cancellationToken = default) =>
        CountsAsync([sessionId], cancellationToken);

    public async Task<IReadOnlyDictionary<string, long>> CountsAsync(
        IReadOnlyList<string> sessionIds, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind,COUNT(*) FROM events WHERE session_id IN (SELECT value FROM json_each($sessions)) GROUP BY kind";
        command.Parameters.AddWithValue("$sessions", System.Text.Json.JsonSerializer.Serialize(sessionIds));
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        var counts = new Dictionary<string, long>();
        while (await rows.ReadAsync(cancellationToken)) counts[rows.GetString(0)] = rows.GetInt64(1);
        return counts;
    }

    public Task<IReadOnlyList<ActivityEvent>> BookmarkedAsync(string sessionId) => BookmarkedAsync([sessionId]);

    public async Task<IReadOnlyList<ActivityEvent>> BookmarkedAsync(IReadOnlyList<string> sessionIds)
    {
        if (sessionOnly) return await SessionOnlyBookmarksAsync(sessionIds);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT e.event_id,e.session_id,e.kind,e.title,substr(e.detail,1,4096),e.timestamp,e.turn_id,e.source,e.test_run,e.exit_code,e.changed_paths
            FROM event_bookmarks b JOIN events e ON e.event_id=b.event_id AND e.session_id=b.session_id
            WHERE b.session_id IN (SELECT value FROM json_each($sessions)) ORDER BY e.timestamp DESC
            """;
        command.Parameters.AddWithValue("$sessions", System.Text.Json.JsonSerializer.Serialize(sessionIds));
        var events = new List<ActivityEvent>();
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync()) events.Add(ReadEvent(rows));
        return events;
    }

    private async Task<IReadOnlyList<ActivityEvent>> SessionOnlyBookmarksAsync(IReadOnlyList<string> sessionIds)
    {
        if (!File.Exists(databasePath) || sessionIds.Count == 0) return [];
        var bookmarkIds = new List<(string Session, string Event)>();
        var annotationString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        await using (var annotations = new SqliteConnection(annotationString))
        {
            await annotations.OpenAsync();
            await using var bookmarkCommand = annotations.CreateCommand();
            bookmarkCommand.CommandText = "SELECT session_id,event_id FROM event_bookmarks WHERE session_id IN (SELECT value FROM json_each($sessions))";
            bookmarkCommand.Parameters.AddWithValue("$sessions", JsonSerializer.Serialize(sessionIds));
            await using var rows = await bookmarkCommand.ExecuteReaderAsync();
            while (await rows.ReadAsync()) bookmarkIds.Add((rows.GetString(0), rows.GetString(1)));
        }
        if (bookmarkIds.Count == 0) return [];
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT event_id,session_id,kind,title,substr(detail,1,4096),timestamp,turn_id,source,test_run,exit_code,changed_paths
            FROM events WHERE session_id IN (SELECT value FROM json_each($sessions))
              AND event_id IN (SELECT value FROM json_each($ids)) ORDER BY timestamp DESC
            """;
        command.Parameters.AddWithValue("$sessions", JsonSerializer.Serialize(sessionIds));
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(bookmarkIds.Select(item => item.Event)));
        var wanted = bookmarkIds.ToHashSet();
        var result = new List<ActivityEvent>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var activity = ReadEvent(reader);
            if (wanted.Contains((activity.SessionId, activity.Id))) result.Add(activity);
        }
        return result;
    }

    public async Task<UsageSnapshot?> UsageAsync(string sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT snapshot_json FROM usage_snapshots WHERE session_id=$session";
        command.Parameters.AddWithValue("$session", sessionId);
        var json = (string?)await command.ExecuteScalarAsync(cancellationToken);
        return json is null ? null : JsonSerializer.Deserialize<UsageSnapshot>(json);
    }

    public async Task<IReadOnlyList<ActivityEvent>> SearchAsync(string query, int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT e.event_id,e.session_id,e.kind,e.title,substr(e.detail,1,4096),
                   e.timestamp,e.turn_id,e.source,e.test_run,e.exit_code,e.changed_paths
            FROM events_fts f JOIN events e ON e.row_id=f.rowid
            WHERE events_fts MATCH $query ORDER BY e.timestamp DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$query", "\"" + query.Replace("\"", "\"\"") + "\"");
        command.Parameters.AddWithValue("$limit", limit);
        var events = new List<ActivityEvent>();
        await using var rows = await command.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken)) events.Add(ReadEvent(rows));
        return events;
    }

    private static ActivityEvent ReadEvent(SqliteDataReader row) => new(
        row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
        row.GetString(4), DateTimeOffset.Parse(row.GetString(5)),
        row.IsDBNull(6) ? null : row.GetString(6), row.GetString(7))
        { ChangedPaths = row.IsDBNull(10) ? null : row.GetString(10),
          ExitCode = row.IsDBNull(9) ? null : row.GetInt64(9), TestRun = row.IsDBNull(8) ? null : JsonSerializer.Deserialize<RecordedTestRun>(row.GetString(8)) };

    private static async Task ExecuteAsync(SqliteConnection connection, string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
