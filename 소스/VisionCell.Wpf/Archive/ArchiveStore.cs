using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace VisionCell.Wpf.Archive;

internal sealed class ArchiveStore(string root)
{
    private readonly string path = Path.Combine(root, "원본", "검사이력.sqlite3");
    private readonly object schemaLock = new();
    private bool initialized;
    private const string DataColumns = "event_key,ticks,time,product,qr,appearance,verdict,destination";

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 2 }.ToString());
        try
        {
            db.Open();
            lock (schemaLock)
            {
                if (initialized) return db;
                using var command = db.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=WAL";
                command.ExecuteNonQuery();
                using var tx = db.BeginTransaction(deferred: false);
                command.Transaction = tx;
                bool backfillDisplayIds = !HasDisplaySequenceTable(db, tx);
                command.CommandText = """
                    CREATE TABLE IF NOT EXISTS history(
                      seq INTEGER PRIMARY KEY,event_key TEXT NOT NULL UNIQUE,day TEXT NOT NULL,ticks INTEGER NOT NULL,
                      time TEXT NOT NULL,product TEXT NOT NULL,qr TEXT NOT NULL,appearance TEXT NOT NULL,
                      verdict TEXT NOT NULL,destination TEXT NOT NULL,thickness_json TEXT,cam2_json TEXT);
                    CREATE INDEX IF NOT EXISTS history_day ON history(day,ticks DESC,seq DESC);
                    CREATE TABLE IF NOT EXISTS cam2_exports(day TEXT PRIMARY KEY,last INTEGER NOT NULL,
                      excel INTEGER NOT NULL DEFAULT 0,pdf INTEGER NOT NULL DEFAULT 0,revision INTEGER NOT NULL DEFAULT 0);
                    CREATE TABLE IF NOT EXISTS cam2_placements(event_key TEXT PRIMARY KEY,slot INTEGER NOT NULL,
                      pallet TEXT,conflict INTEGER NOT NULL DEFAULT 0,location TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS cam2_media(event_key TEXT PRIMARY KEY,next_try INTEGER NOT NULL DEFAULT 0,
                      attempts INTEGER NOT NULL DEFAULT 0);
                    CREATE INDEX IF NOT EXISTS cam2_media_due ON cam2_media(next_try);
                    CREATE TABLE IF NOT EXISTS cam2_display_ids(event_key TEXT PRIMARY KEY,day TEXT NOT NULL,
                      sequence INTEGER NOT NULL CHECK(sequence>0),UNIQUE(day,sequence));
                    """;
                command.ExecuteNonQuery();
                command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('cam2_exports') WHERE name='revision'";
                if ((long)command.ExecuteScalar()! == 0)
                {
                    command.CommandText = "ALTER TABLE cam2_exports ADD COLUMN revision INTEGER NOT NULL DEFAULT 0";
                    command.ExecuteNonQuery();
                }
                var columns = Columns(db, tx);
                foreach (string name in new[] { "thickness_json", "cam2_json" })
                {
                    if (columns.Contains(name)) continue;
                    command.CommandText = "ALTER TABLE history ADD COLUMN " + name + " TEXT";
                    command.ExecuteNonQuery();
                }
                SchedulePreviousQrEvidence(db, tx);
                if (backfillDisplayIds)
                {
                    command.CommandText = $"SELECT {DataColumns},thickness_json,cam2_json,NULL FROM history ORDER BY ticks,seq";
                    foreach (var row in ReadRows(command).Where(row => row.ConfirmedQrNumber is null))
                        ReserveDisplaySequence(command, row.DisplayOccurrence);
                }
                tx.Commit();
                initialized = true;
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    internal void Append(IEnumerable<HistoryRow> rows)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        foreach (var row in rows.Where(row => row.IsLive))
        {
            cmd.Parameters.Clear();
            cmd.CommandText = """
                INSERT INTO history(event_key,day,ticks,time,product,qr,appearance,verdict,destination,thickness_json,cam2_json)
                VALUES($key,$day,$ticks,$time,$product,$qr,$appearance,$verdict,
                    COALESCE((SELECT location FROM cam2_placements WHERE event_key=$key AND $verdict='정상'),$destination),
                    $thickness,$detail)
                ON CONFLICT(event_key) DO UPDATE SET cam2_json=excluded.cam2_json,thickness_json=excluded.thickness_json,
                    qr=CASE WHEN excluded.qr='' THEN history.qr ELSE excluded.qr END
                WHERE history.cam2_json IS NULL AND excluded.cam2_json IS NOT NULL;
                """;
            cmd.Parameters.AddWithValue("$key", row.Key);
            cmd.Parameters.AddWithValue("$day", row.Day);
            cmd.Parameters.AddWithValue("$ticks", row.Ticks);
            cmd.Parameters.AddWithValue("$time", row.Time);
            cmd.Parameters.AddWithValue("$product", row.Product);
            cmd.Parameters.AddWithValue("$qr", row.Qr);
            cmd.Parameters.AddWithValue("$appearance", row.Appearance);
            cmd.Parameters.AddWithValue("$verdict", row.Verdict);
            cmd.Parameters.AddWithValue("$destination", row.Destination);
            cmd.Parameters.AddWithValue("$thickness", row.Thickness is null ? DBNull.Value : JsonSerializer.Serialize(row.Thickness));
            cmd.Parameters.AddWithValue("$detail", row.Cam2 is null ? DBNull.Value : JsonSerializer.Serialize(row.Cam2));
            if (cmd.ExecuteNonQuery() == 0) continue;
            cmd.CommandText = """
                INSERT INTO cam2_exports(day,last) SELECT day,seq FROM history WHERE event_key=$key
                ON CONFLICT(day) DO UPDATE SET last=max(last,excluded.last), excel=0,pdf=0;
                INSERT OR IGNORE INTO cam2_media(event_key) SELECT event_key FROM history
                WHERE event_key=$key AND cam2_json IS NOT NULL;
                """;
            cmd.ExecuteNonQuery();
            if (row.ConfirmedQrNumber is null) ReserveDisplaySequence(cmd, row.DisplayOccurrence);
        }
        tx.Commit();
    }

    internal IReadOnlyDictionary<string, long> ReserveDisplaySequences(IEnumerable<(string Key, string Day, long? PreviousSequence)> occurrences)
    {
        // Import already published IDs before issuing new numbers for old reports.
        var requested = occurrences.DistinctBy(occurrence => occurrence.Key)
            .OrderByDescending(occurrence => occurrence.PreviousSequence is > 0).ToArray();
        if (requested.Length == 0) return new Dictionary<string, long>();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        var result = requested.ToDictionary(occurrence => occurrence.Key, occurrence => ReserveDisplaySequence(cmd, occurrence));
        tx.Commit();
        return result;
    }

    private static long ReserveDisplaySequence(SqliteCommand cmd, (string Key, string Day, long? PreviousSequence) occurrence)
    {
        // A unique occurrence key makes replays idempotent. SQLite serializes writers,
        // so consecutive captures and two app instances cannot claim the same daily number.
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$key", occurrence.Key);
        cmd.Parameters.AddWithValue("$day", occurrence.Day);
        cmd.Parameters.AddWithValue("$previous", (object?)occurrence.PreviousSequence ?? DBNull.Value);
        cmd.CommandText = """
            INSERT OR IGNORE INTO cam2_display_ids(event_key,day,sequence) SELECT $key,$day,$previous WHERE $previous>0;
            INSERT OR IGNORE INTO cam2_display_ids(event_key,day,sequence)
              VALUES($key,$day,(SELECT COALESCE(MAX(sequence),0)+1 FROM cam2_display_ids WHERE day=$day));
            SELECT sequence FROM cam2_display_ids WHERE event_key=$key;
            """;
        return (long)cmd.ExecuteScalar()!;
    }

    internal List<HistoryRow> WithDisplaySequences(IEnumerable<HistoryRow> rows)
    {
        var ordered = rows.OrderBy(row => row.Ticks).ToList();
        var sequences = ReserveDisplaySequences(ordered.Where(row => row.ConfirmedQrNumber is null).Select(row => row.DisplayOccurrence));
        return ordered.Select(row => sequences.TryGetValue(row.Key, out long sequence)
            ? row with { UnconfirmedQrSequence = sequence } : row).ToList();
    }

    internal List<PendingDay> Pending()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT day,last,excel,pdf,revision FROM cam2_exports WHERE last>excel OR last>pdf ORDER BY day DESC";
        using var r = cmd.ExecuteReader();
        var days = new List<PendingDay>();
        while (r.Read()) days.Add(new(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)));
        return days;
    }

    internal List<HistoryRow> Read(PendingDay day)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT {DataColumns},thickness_json,cam2_json,sequence FROM history
            LEFT JOIN cam2_display_ids USING(event_key) WHERE history.day=$day AND seq<=$last ORDER BY ticks DESC,seq DESC
            """;
        cmd.Parameters.AddWithValue("$day", day.Day);
        cmd.Parameters.AddWithValue("$last", day.Last);
        return ReadRows(cmd);
    }

    internal List<HistoryRow> ReadMetadata(DateTime start, DateTime end)
    {
        if (!File.Exists(path)) return [];
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 2 }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        var columns = Columns(db);
        string thickness = columns.Contains("thickness_json") ? "thickness_json" : "NULL";
        string detail = columns.Contains("cam2_json") ? "cam2_json" : "NULL";
        bool hasDisplayIds = HasDisplaySequenceTable(db);
        string sequence = hasDisplayIds ? "sequence" : "NULL";
        string join = hasDisplayIds ? "LEFT JOIN cam2_display_ids USING(event_key)" : "";
        cmd.CommandText = $"SELECT {DataColumns},{thickness},{detail},{sequence} FROM history {join} WHERE history.day BETWEEN $start AND $end ORDER BY ticks DESC,seq DESC";
        cmd.Parameters.AddWithValue("$start", start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$end", end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return ReadRows(cmd);
    }

    private static bool HasDisplaySequenceTable(SqliteConnection db, SqliteTransaction? tx = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='cam2_display_ids')";
        return (long)cmd.ExecuteScalar()! == 1;
    }

    private static HashSet<string> Columns(SqliteConnection db, SqliteTransaction? tx = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA table_info(history)";
        using var r = cmd.ExecuteReader();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (r.Read()) names.Add(r.GetString(1));
        return names;
    }

    private static List<HistoryRow> ReadRows(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        var rows = new List<HistoryRow>();
        while (r.Read())
        {
            var key = r.GetString(0);
            if (key.StartsWith("sim_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("sample_", StringComparison.OrdinalIgnoreCase)) continue;
            var row = new HistoryRow(key, r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetString(5), r.GetString(6), r.GetString(7),
                r.IsDBNull(8) ? null : JsonSerializer.Deserialize<HeightReading>(r.GetString(8)),
                r.IsDBNull(9) ? null : JsonSerializer.Deserialize<Cam2ArchiveDetail>(r.GetString(9)),
                r.IsDBNull(10) ? null : r.GetInt64(10));
            if (row.IsLive) rows.Add(row);
        }
        return rows;
    }

    internal void MarkExported(PendingDay day, bool pdf)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"UPDATE cam2_exports SET {(pdf ? "pdf" : "excel")}=$last WHERE day=$day AND last=$last AND revision=$revision";
        cmd.Parameters.AddWithValue("$day", day.Day);
        cmd.Parameters.AddWithValue("$last", day.Last);
        cmd.Parameters.AddWithValue("$revision", day.Revision);
        cmd.ExecuteNonQuery();
    }

    internal void SavePlacements(IEnumerable<VerifiedPlacement> placements)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        foreach (var item in placements)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = """
                INSERT INTO cam2_placements(event_key,slot,pallet,location) VALUES($key,$slot,$pallet,$location)
                ON CONFLICT(event_key) DO UPDATE SET
                    conflict=(slot<>excluded.slot OR (pallet IS NOT NULL AND excluded.pallet IS NOT NULL AND pallet<>excluded.pallet)),
                    location=CASE WHEN slot<>excluded.slot OR (pallet IS NOT NULL AND excluded.pallet IS NOT NULL AND pallet<>excluded.pallet)
                                  THEN '적재 기록 불일치 · 위치 미확인' ELSE excluded.location END,
                    pallet=COALESCE(pallet,excluded.pallet)
                WHERE conflict=0 AND (slot<>excluded.slot OR (excluded.pallet IS NOT NULL AND pallet IS NOT excluded.pallet));
                """;
            cmd.Parameters.AddWithValue("$key", item.Key);
            cmd.Parameters.AddWithValue("$slot", item.Slot);
            cmd.Parameters.AddWithValue("$pallet", (object?)item.Pallet ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$location", item.Label);
            if (cmd.ExecuteNonQuery() == 0) continue;
            cmd.CommandText = """
                UPDATE history SET destination=(SELECT location FROM cam2_placements WHERE event_key=$key)
                WHERE event_key=$key AND verdict='정상' AND destination<>(SELECT location FROM cam2_placements WHERE event_key=$key)
                """;
            if (cmd.ExecuteNonQuery() == 0) continue;
            cmd.CommandText = """
                UPDATE cam2_exports SET revision=revision+1,excel=0,pdf=0
                WHERE day=(SELECT day FROM history WHERE event_key=$key)
                """;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void SchedulePreviousQrEvidence(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS archive_migrations(name TEXT PRIMARY KEY);
            INSERT OR IGNORE INTO archive_migrations(name) VALUES('upper-qr-photo-v1');
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT changes()";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) return;
        // Old "finished" rows only copied the appearance/side images.
        cmd.CommandText = """
            UPDATE cam2_media SET next_try=0,attempts=0;
            INSERT OR IGNORE INTO cam2_media(event_key) SELECT event_key FROM history WHERE cam2_json IS NOT NULL;
            """;
        cmd.ExecuteNonQuery();
    }

    internal List<(string Key, string Product, string Day, Cam2ArchiveDetail Detail, int Attempts)> DueMedia(long now)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.event_key,h.product,h.day,h.cam2_json,m.attempts FROM cam2_media m
            JOIN history h ON m.event_key=h.event_key WHERE m.next_try<=$now ORDER BY m.next_try LIMIT 16
            """;
        cmd.Parameters.AddWithValue("$now", now);
        using var r = cmd.ExecuteReader();
        var rows = new List<(string,string,string,Cam2ArchiveDetail,int)>();
        while (r.Read())
            if (JsonSerializer.Deserialize<Cam2ArchiveDetail>(r.GetString(3)) is { } detail)
                rows.Add((r.GetString(0),r.GetString(1),r.GetString(2),detail,r.GetInt32(4)));
        return rows;
    }

    internal void ScheduleMedia(string key, long next)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE cam2_media SET next_try=$next,attempts=attempts+1 WHERE event_key=$key";
        cmd.Parameters.AddWithValue("$key",key);
        cmd.Parameters.AddWithValue("$next",next);
        cmd.ExecuteNonQuery();
    }
}
