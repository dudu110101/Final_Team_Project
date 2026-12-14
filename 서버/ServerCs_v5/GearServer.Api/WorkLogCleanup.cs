// v5: the work log does not stay forever. Every WorklogCleanupSeconds the server looks for work log older than
// WorklogRetentionHours (by the time the server received it), writes it to CSV files in ArchiveDir and only then deletes exactly those rows.
// If a file cannot be written nothing is deleted and the next round tries again. Retention 0 = off.
//   qr_events   rows of the work log (station is set)             -> worklog-<UTC time>-events.csv
//   work_jobs   finished jobs (and "running" ones that stopped reporting for twice the retention) -> worklog-<UTC time>-jobs.csv
//   server_events  PC_EVENT / JOB_UPDATE notifications and logs\pc_events-*.log files: deleted without a copy (they only repeat the two tables above)
// Not touched: error_logs, inspections, products, login records, old style QR events (station is empty).
using System.Globalization;
using System.Text;

namespace GearServer;

using Row = Dictionary<string, object?>;

public static class WorkLogCleanup
{
    const int Chunk = 5000;
    static readonly string[] EventColumns = { "sequence", "event_id", "device_id", "station", "job_id", "job_seq", "stage", "event_type", "result", "message", "occurred_at", "received_at", "source", "product_id", "qr_number", "detail_json" };
    static readonly string[] JobColumns = { "job_id", "station", "device_id", "session_id", "seq_no", "mode", "status", "final_result", "abort_cause", "failure_reason", "started_at", "finished_at", "duration_ms", "pallet_id", "slot_number", "pick_attempts", "retry_count", "last_phase", "place_confirmed", "product_id", "error_id", "event_count", "warning", "source", "updated_at" };

    static readonly string[] AgvColumns = { "device_id", "job_id", "started_at", "step1_at", "step2_at", "step3_at", "step4_at", "status", "last_kind", "last_position", "last_message", "finished_at", "event_count", "received_at", "updated_at" };

    public sealed record Result(int Events, int Jobs, int Notifications, int LogFiles, string? Error);

    public static async Task Loop(Db db, Settings cfg, CancellationToken stop)
    {
        if (cfg.WorklogRetentionHours <= 0) { Console.WriteLine("work log cleanup: off (worklog_retention_hours = 0)"); return; }
        Console.WriteLine($"work log cleanup: archive to CSV, then delete after {cfg.WorklogRetentionHours.ToString(CultureInfo.InvariantCulture)} h; checked every {cfg.WorklogCleanupSeconds} s; archive folder {cfg.ArchiveDir}");
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, cfg.WorklogCleanupSeconds)), stop);
            while (!stop.IsCancellationRequested)
            {
                var r = RunOnce(db, cfg, DateTime.UtcNow);
                if (r.Error != null) Console.Error.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z work log cleanup failed, nothing was deleted for the failing step: {r.Error}");
                else if (r.Events + r.Jobs + r.Notifications + r.LogFiles > 0)
                    Console.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z work log cleanup: archived and deleted {r.Events} events, {r.Jobs} jobs; removed {r.Notifications} notifications, {r.LogFiles} log files");
                await Task.Delay(TimeSpan.FromSeconds(cfg.WorklogCleanupSeconds), stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    static string Fmt(DateTime t) => t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static Result RunOnce(Db db, Settings cfg, DateTime nowUtc)
    {
        int events = 0, jobs = 0, notes = 0, files = 0, agvRuns = 0;
        try
        {
            string cutoff = Fmt(nowUtc.AddHours(-cfg.WorklogRetentionHours));
            string staleCutoff = Fmt(nowUtc.AddHours(-2 * cfg.WorklogRetentionHours));
            string stamp = nowUtc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

            // 1) events: write the file, check it, delete exactly the archived rows
            for (int part = 1; ; part++)
            {
                var rows = db.Read(c => c.All("SELECT * FROM qr_events WHERE station IS NOT NULL AND received_at<? ORDER BY sequence LIMIT ?", cutoff, Chunk));
                if (rows.Count == 0) break;
                WriteCsv(Path.Combine(cfg.ArchiveDir, $"worklog-{stamp}-events{(part > 1 ? "-" + part : "")}.csv"), EventColumns, rows);
                db.Write(c => { foreach (var r in rows) c.Exec("DELETE FROM qr_events WHERE sequence=?", r["sequence"]); return 0; });
                events += rows.Count;
                if (rows.Count < Chunk) break;
            }

            // 2) jobs: finished ones after the retention, "running" ones only when they have been silent for twice as long
            for (int part = 1; ; part++)
            {
                var rows = db.Read(c => c.All("SELECT * FROM work_jobs WHERE (status<>'RUNNING' AND updated_at<?) OR (status='RUNNING' AND updated_at<?) ORDER BY updated_at LIMIT ?", cutoff, staleCutoff, Chunk));
                if (rows.Count == 0) break;
                WriteCsv(Path.Combine(cfg.ArchiveDir, $"worklog-{stamp}-jobs{(part > 1 ? "-" + part : "")}.csv"), JobColumns, rows);
                db.Write(c => { foreach (var r in rows) c.Exec("DELETE FROM work_jobs WHERE job_id=?", r["job_id"]); return 0; });
                jobs += rows.Count;
                if (rows.Count < Chunk) break;
            }

            // 2b) AGV runs follow the same rule as the jobs (finished: retention, "running": twice as long)
            bool hasAgv = db.Read(c => c.Count("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='agv_runs'") > 0);
            for (int part = 1; hasAgv; part++)
            {
                var rows = db.Read(c => c.All("SELECT * FROM agv_runs WHERE (status<>'RUNNING' AND updated_at<?) OR (status='RUNNING' AND updated_at<?) ORDER BY updated_at LIMIT ?", cutoff, staleCutoff, Chunk));
                if (rows.Count == 0) break;
                WriteCsv(Path.Combine(cfg.ArchiveDir, $"worklog-{stamp}-agv{(part > 1 ? "-" + part : "")}.csv"), AgvColumns, rows);
                db.Write(c => { foreach (var r in rows) c.Exec("DELETE FROM agv_runs WHERE device_id=? AND job_id=?", r["device_id"], r["job_id"]); return 0; });
                agvRuns += rows.Count;
                if (rows.Count < Chunk) break;
            }

            // 3) notifications and daily log files (their content is in the two tables / CSV files above)
            notes = db.Write(c => c.Exec("DELETE FROM server_events WHERE kind IN ('PC_EVENT','JOB_UPDATE') AND occurred_at<?", cutoff));
            if (Directory.Exists(cfg.LogDir))
                foreach (var f in Directory.GetFiles(cfg.LogDir, "pc_events-*.log"))
                {
                    if (File.GetLastWriteTimeUtc(f) >= nowUtc.AddHours(-cfg.WorklogRetentionHours)) continue;
                    try { File.Delete(f); files++; } catch (IOException) { /* still open: next round */ }
                }
            return new Result(events, jobs + agvRuns, notes, files, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or ArgumentException or NotSupportedException)
        {
            return new Result(events, jobs, notes, files, ex.Message);
        }
    }

    // UTF-8 with BOM (opens in Excel); the file is flushed to disk and its line count checked before the caller deletes anything
    static void WriteCsv(string path, string[] columns, List<Row> rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        var sb = new StringBuilder(string.Join(",", columns)).Append("\r\n");
        foreach (var r in rows) sb.Append(string.Join(",", columns.Select(k => Cell(r.TryGetValue(k, out var v) ? v : null)))).Append("\r\n");
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(true);
        }
        string text = File.ReadAllText(temp, Encoding.UTF8);
        int lines = text.Split("\r\n").Length - 1;   // header + rows (a message may hold line breaks inside quotes, so only count the minimum)
        if (lines < rows.Count + 1) throw new IOException("archive file check failed: " + path);
        File.Move(temp, path, overwrite: false);
    }

    static string Cell(object? v)
    {
        var s = v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture)!;
        return s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}
