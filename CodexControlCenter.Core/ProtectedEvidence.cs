using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;

namespace CodexControlCenter.Core;

// The searchable copy lives in the session-only EventStore. This table contains only
// bounded, protected local evidence. It never stores a transcript or indexes plaintext.
public sealed class ProtectedEvidence
{
    private const int MaxRecords = 2000;
    private readonly Func<byte[],byte[]> _protect, _unprotect;
    private readonly string _connectionString;
    public int Days { get; }

    public ProtectedEvidence(string database, int days, Func<byte[],byte[]> protect, Func<byte[],byte[]> unprotect)
    {
        if (days is not (7 or 30 or 90)) throw new ArgumentOutOfRangeException(nameof(days));
        Days = days;
        _protect = protect;
        _unprotect = unprotect;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString();
    }

    private static bool Eligible(ActivityEvent e) =>
        e.Source == "Vantage" && e.Kind is "Test" or "Build" or "Git" or "Checkpoint" or "Review" or "Conflict" &&
        Guid.TryParse(e.SessionId,out _) && e.Id.StartsWith(e.SessionId + ":local:", StringComparison.Ordinal) &&
        Guid.TryParseExact(e.Id[(e.SessionId.Length+7)..],"N",out _);

    private static string Key(ActivityEvent e) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(e.Id)));

    private static void Trim(SqliteConnection db, SqliteTransaction transaction, long cutoff)
    {
        using var trim = db.CreateCommand();
        trim.Transaction = transaction;
        trim.CommandText = """
            DELETE FROM protected_evidence WHERE recorded < $cutoff;
            DELETE FROM protected_evidence WHERE rowid IN
                (SELECT rowid FROM protected_evidence ORDER BY recorded DESC,rowid DESC LIMIT -1 OFFSET $limit);
            """;
        trim.Parameters.AddWithValue("$cutoff",cutoff);
        trim.Parameters.AddWithValue("$limit",MaxRecords);
        trim.ExecuteNonQuery();
    }

    public int Save(IEnumerable<ActivityEvent> records, DateTimeOffset now, CancellationToken token)
    {
        using var db = new SqliteConnection(_connectionString);
        db.Open();
        using var transaction = db.BeginTransaction();
        using var insert = db.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT OR IGNORE INTO protected_evidence(id,recorded,payload) VALUES($id,$time,$payload)";
        var count = 0;
        foreach (var e in records)
        {
            token.ThrowIfCancellationRequested();
            if (!Eligible(e) || e.Timestamp > now || e.Timestamp < now.AddDays(-Days)) continue;
            var safe = e with { Title=Operations.Safe(e.Title,220), Detail=Operations.Safe(e.Detail,4000), TestRun=null };
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(safe);
            try
            {
                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("$id",Key(e));
                insert.Parameters.AddWithValue("$time",e.Timestamp.ToUnixTimeSeconds());
                insert.Parameters.AddWithValue("$payload",_protect(plain));
                count += insert.ExecuteNonQuery();
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        Trim(db,transaction,now.AddDays(-Days).ToUnixTimeSeconds());
        transaction.Commit();
        return count;
    }

    public (List<ActivityEvent> Items,int Unreadable) Open(DateTimeOffset now,CancellationToken token)
    {
        using var db = new SqliteConnection(_connectionString);
        db.Open();
        using var setup = db.CreateCommand();
        setup.CommandText = """
            CREATE TABLE IF NOT EXISTS protected_evidence(id TEXT PRIMARY KEY,recorded INTEGER NOT NULL,payload BLOB NOT NULL);
            CREATE INDEX IF NOT EXISTS protected_evidence_time ON protected_evidence(recorded);
            """;
        setup.ExecuteNonQuery();
        using (var tx = db.BeginTransaction())
        {
            Trim(db,tx,now.AddDays(-Days).ToUnixTimeSeconds());
            tx.Commit();
        }
        using var read = db.CreateCommand();
        read.CommandText = "SELECT id,length(payload),payload FROM protected_evidence ORDER BY recorded";
        var items = new List<ActivityEvent>();
        int unreadable = 0;
        using var rows = read.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (rows.GetInt64(1) is <= 0 or > 65536) throw new InvalidDataException();
                var plain = _unprotect((byte[])rows[2]);
                try
                {
                    var item = JsonSerializer.Deserialize<ActivityEvent>(plain);
                    if (item is null || item.Id is null || item.Detail is null || item.Title is null || !Eligible(item) ||
                        Key(item) != rows.GetString(0)) throw new InvalidDataException();
                    if (item.Timestamp >= now.AddDays(-Days) && item.Timestamp <= now) items.Add(item);
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            catch (Exception error) when (error is CryptographicException or JsonException or InvalidDataException or InvalidCastException)
            { unreadable++; }
        }
        return (items,unreadable);
    }

    // User-initiated copy from the legacy local events table. Originals remain untouched.
    public int CopyRecent(DateTimeOffset now,CancellationToken token)
    {
        var legacy = new List<ActivityEvent>();
        using (var db = new SqliteConnection(_connectionString))
        {
            db.Open();
            using var check = db.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='events'";
            if ((long)check.ExecuteScalar()! == 0) return 0;
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('events') WHERE name='exit_code'";
            var exitColumn = (long)check.ExecuteScalar()! == 0 ? "NULL" : "exit_code";
            using var query = db.CreateCommand();
            query.CommandText = $"""
                SELECT event_id,session_id,kind,substr(title,1,256),substr(detail,1,4000),timestamp,{exitColumn}
                FROM events WHERE source='Vantage' AND kind IN ('Test','Build','Git','Checkpoint','Review','Conflict')
                AND julianday(timestamp) >= julianday($cutoff)
                ORDER BY julianday(timestamp) DESC LIMIT $limit
                """;
            query.Parameters.AddWithValue("$cutoff",now.AddDays(-Days).ToString("O"));
            query.Parameters.AddWithValue("$limit",MaxRecords);
            using var rows = query.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                if (DateTimeOffset.TryParse(rows.GetString(5),out var at))
                    legacy.Add(new(rows.GetString(0),rows.GetString(1),rows.GetString(2),rows.GetString(3),rows.GetString(4),at,null,"Vantage")
                    { ExitCode = rows.IsDBNull(6) ? null : rows.GetInt64(6) });
            }
        }
        return Save(legacy,now,token);
    }
}
