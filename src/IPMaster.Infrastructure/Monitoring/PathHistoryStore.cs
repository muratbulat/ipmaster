using System.Globalization;
using IPMaster.Core.Tools;
using Microsoft.Data.Sqlite;

namespace IPMaster.Infrastructure.Monitoring;

/// <summary>
/// Optional Network Path Monitor history (D-140): per-minute statistics per hop (TTL 0 = end to end) and route changes, in their own
/// SQLite file next to the settings, removed after the retention period. Per-minute rows keep the file small (about 30 rows per
/// target and minute); individual probes are not stored. Calls are serialised; each opens a short-lived connection.
/// </summary>
public sealed class PathHistoryStore
{
    public const string FileName = "ipmaster.paths.db";
    public const int SchemaVersion = 1;

    private readonly string _connectionString;
    private readonly object _lock = new();
    private bool _initialised;

    public PathHistoryStore(string directory)
    {
        Path = System.IO.Path.Combine(directory, FileName);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
    }

    public string Path { get; }

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var c = new SqliteConnection(_connectionString);
        c.Open();
        if (_initialised) return c;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA user_version;";
            if ((long)(cmd.ExecuteScalar() ?? 0L) > SchemaVersion)
            {
                c.Dispose();
                throw new InvalidOperationException("The path history was written by a newer IPMaster; it is not modified.");
            }
        }

        Exec(c, null, $"""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS path_minutes (target TEXT NOT NULL, minute TEXT NOT NULL, ttl INTEGER NOT NULL, address TEXT NOT NULL,
                sent INTEGER NOT NULL, received INTEGER NOT NULL, sum_ms REAL NOT NULL, min_ms REAL NULL, max_ms REAL NULL, timed INTEGER NOT NULL, PRIMARY KEY (target, minute, ttl));
            CREATE TABLE IF NOT EXISTS path_changes (target TEXT NOT NULL, at TEXT NOT NULL, ttl INTEGER NOT NULL, before TEXT NOT NULL, after TEXT NOT NULL, description TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_path_changes ON path_changes (target, at);
            PRAGMA user_version = {SchemaVersion};
            """);
        _initialised = true;
        return c;
    }

    private static void Exec(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static string Time(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    /// <summary>Adds finished minutes (a minute written twice, after a restart within it, is merged) and route changes.</summary>
    public void Write(IReadOnlyList<PathMinute> minutes, IReadOnlyList<RouteChange> changes, string target)
    {
        ArgumentNullException.ThrowIfNull(minutes);
        ArgumentNullException.ThrowIfNull(changes);
        if (minutes.Count == 0 && changes.Count == 0) return;
        lock (_lock)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            foreach (var m in minutes)
            {
                Exec(c, tx, """
                    INSERT INTO path_minutes VALUES ($t, $m, $ttl, $a, $s, $r, $sum, $min, $max, $timed)
                    ON CONFLICT (target, minute, ttl) DO UPDATE SET sent = sent + $s, received = received + $r, sum_ms = sum_ms + $sum, timed = timed + $timed,
                        min_ms = CASE WHEN $min IS NULL THEN min_ms WHEN min_ms IS NULL OR $min < min_ms THEN $min ELSE min_ms END,
                        max_ms = CASE WHEN $max IS NULL THEN max_ms WHEN max_ms IS NULL OR $max > max_ms THEN $max ELSE max_ms END;
                    """, ("$t", m.Target), ("$m", Time(m.Minute)), ("$ttl", m.Ttl), ("$a", m.Address), ("$s", m.Sent), ("$r", m.Received), ("$sum", m.SumMs), ("$min", m.MinMs),
                    ("$max", m.MaxMs), ("$timed", m.Timed));
            }

            foreach (var ch in changes)
            {
                Exec(c, tx, "INSERT INTO path_changes VALUES ($t, $at, $ttl, $b, $a, $d);", ("$t", target), ("$at", Time(ch.At)), ("$ttl", ch.Ttl),
                    ("$b", ch.Before?.ToString() ?? ""), ("$a", ch.After?.ToString() ?? ""), ("$d", ch.Description));
            }

            tx.Commit();
        }
    }

    public IReadOnlyList<string> Targets()
    {
        lock (_lock)
        {
            if (!File.Exists(Path)) return [];
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT target FROM path_minutes ORDER BY target;";
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }
    }

    public IReadOnlyList<PathMinute> Minutes(string target, DateTimeOffset from, DateTimeOffset to, int max = 200_000)
    {
        lock (_lock)
        {
            if (!File.Exists(Path)) return [];
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT minute, ttl, address, sent, received, sum_ms, min_ms, max_ms, timed FROM path_minutes WHERE target = $t AND minute >= $f AND minute < $to ORDER BY minute, ttl LIMIT $max;";
            cmd.Parameters.AddWithValue("$t", target);
            cmd.Parameters.AddWithValue("$f", Time(from));
            cmd.Parameters.AddWithValue("$to", Time(to));
            cmd.Parameters.AddWithValue("$max", max);
            using var r = cmd.ExecuteReader();
            var list = new List<PathMinute>();
            while (r.Read())
            {
                list.Add(new PathMinute(target, Time(r.GetString(0)), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetDouble(5),
                    r.IsDBNull(6) ? null : r.GetDouble(6), r.IsDBNull(7) ? null : r.GetDouble(7), r.GetInt32(8)));
            }

            return list;
        }
    }

    public IReadOnlyList<(DateTimeOffset At, int Ttl, string Before, string After, string Description)> Changes(string target, DateTimeOffset from, DateTimeOffset to)
    {
        lock (_lock)
        {
            if (!File.Exists(Path)) return [];
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT at, ttl, before, after, description FROM path_changes WHERE target = $t AND at >= $f AND at < $to ORDER BY at LIMIT 10000;";
            cmd.Parameters.AddWithValue("$t", target);
            cmd.Parameters.AddWithValue("$f", Time(from));
            cmd.Parameters.AddWithValue("$to", Time(to));
            using var r = cmd.ExecuteReader();
            var list = new List<(DateTimeOffset, int, string, string, string)>();
            while (r.Read()) list.Add((Time(r.GetString(0)), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4)));
            return list;
        }
    }

    /// <summary>Deletes everything older than the retention period; returns the number of rows removed.</summary>
    public int Cleanup(int retentionDays, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!File.Exists(Path)) return 0;
            using var c = Open();
            var cut = Time(now.AddDays(-Math.Max(1, retentionDays)));
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM path_minutes WHERE minute < $c; DELETE FROM path_changes WHERE at < $c;";
            cmd.Parameters.AddWithValue("$c", cut);
            return cmd.ExecuteNonQuery();
        }
    }
}
