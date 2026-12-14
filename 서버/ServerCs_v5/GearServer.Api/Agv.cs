// AGV 1 / AGV 2 work log: one row per AGV run, with the time of each of the four stages.
//   1 loaded and departed   2 pallet emptied   3 departed for the sorting side   4 arrived at the sorting side
// The worker PC already sends every AGV 2 route event as old style /pc-events (stage 운반, JSON in message with
// eventType = kind of the Raspberry Pi, position, jobId, occurredAt). WorkLog.Store calls Apply in the same transaction.
// The table is added next to the existing schema (user_version stays 5; work_jobs only knows CAM1/CAM3 stations).
// The server records what the PC reports. A message it cannot read stays an ordinary event.
using System.Globalization;
using System.Text.Json;

namespace GearServer;

using Row = Dictionary<string, object?>;

public static class Agv
{
    public const string Schema = @"
CREATE TABLE IF NOT EXISTS agv_runs(
    device_id TEXT NOT NULL REFERENCES devices(device_id),
    job_id TEXT NOT NULL,
    started_at TEXT NOT NULL,
    step1_at TEXT,
    step2_at TEXT,
    step3_at TEXT,
    step4_at TEXT,
    status TEXT NOT NULL DEFAULT 'RUNNING' CHECK (status IN ('RUNNING','COMPLETED','STOPPED','FAULT')),
    last_kind TEXT,
    last_position TEXT,
    last_message TEXT,
    finished_at TEXT,
    event_count INTEGER NOT NULL DEFAULT 0,
    received_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    PRIMARY KEY (device_id, job_id)
);
CREATE INDEX IF NOT EXISTS ix_agv_runs_started ON agv_runs(started_at);
CREATE TABLE IF NOT EXISTS agv_live(
    device_id TEXT PRIMARY KEY REFERENCES devices(device_id),
    state TEXT NOT NULL,
    position TEXT,
    position_text TEXT,
    action_text TEXT,
    angle INTEGER,
    job_id TEXT,
    online INTEGER NOT NULL DEFAULT 1,
    progress REAL,
    reported_at TEXT NOT NULL,
    changed_at TEXT NOT NULL
);";

    public static readonly string[] StepNames = { "적재 후 출발", "파레트 비움", "분류부로 출발", "분류부 도착" };

    // (kind of the Raspberry Pi, position) -> stage 1..4. The only place that decides which route event is which stage.
    public static int Step(string? kind, string? position) => (kind, position) switch
    {
        ("moving", "outbound") => 1,            // left the equipment with the loaded pallet
        ("lift_commanded", "unload") => 2,      // fork lowered at the unloading place: pallet emptied
        ("moving", "to_pickup") => 3,           // left the unloading place for the sorting side
        ("marker_stop", "pickup") => 4,         // stopped at the sorting side
        _ => 0,
    };

    // AGV 1 route events -> stage 1..4 of the same four columns:
    //   started = left with the normal pallet (1), marker 1 = fork down at the unloading place (2),
    //   marker 2 = fork up, left with the empty pallet (3), marker 4 = back at the equipment (4).  Marker 3 is only a turn.
    public static int Agv1Step(string kind, int marker) => (kind, marker) switch
    {
        ("started", _) => 1,
        ("marker_stop", 1) => 2,
        ("marker_stop", 2) => 3,
        ("marker_stop", 4) => 4,
        ("completed", _) => 4,
        _ => 0,
    };

    // AGV 1 sends no job id: "started" opens a run (id from its time, so a resend lands on the same row), every other event
    // joins the latest run that is still open (or the run that was closed at that very moment). No run yet: one is opened.
    static string? Agv1Job(Conn con, string deviceId, string kind, string at)
    {
        string NewJob() => "AGV1-" + at.Replace("-", "").Replace(":", "").Replace(" ", "-");
        if (kind == "started") return NewJob();
        var last = con.One("SELECT job_id,status,finished_at FROM agv_runs WHERE device_id=? AND started_at<=? ORDER BY started_at DESC LIMIT 1", deviceId, at);
        if (last != null)
        {
            var status = (string?)last["status"];
            var finished = (string?)last["finished_at"];
            if (status == "RUNNING" || (finished != null && string.CompareOrdinal(at, finished) <= 0)) return (string?)last["job_id"];
        }
        return NewJob();
    }

    public static void Apply(Conn con, string deviceId, string message)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(message); }
        catch (JsonException) { return; }
        using (doc)
        {
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return;
            string? Text(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var job = Text("jobId");
            var kind = Text("eventType");
            if (kind == null) return;
            var now = Sec.UtcNow();
            var at = DateTimeOffset.TryParse(Text("occurredAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t)
                ? t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : now;
            var position = Text("position");
            int step;
            string? state;
            // AGV 1 (ESP) has no job id: its events carry the line marker count (0..4) instead. One run = start .. completed.
            bool agv1 = job == null && r.TryGetProperty("marker", out var mk) && mk.ValueKind == JsonValueKind.Number;
            if (agv1)
            {
                int marker = r.GetProperty("marker").GetInt32();
                job = Agv1Job(con, deviceId, kind, at);
                if (job == null) return;
                step = Agv1Step(kind, marker);
                state = kind switch { "completed" => "COMPLETED", "fault" => "FAULT", _ => null };   // "paused" is only a pause, the run goes on
            }
            else
            {
                if (job == null || !Pat.Id.IsMatch(job)) return;
                step = Step(kind, position);
                state = kind switch { "completed" => "COMPLETED", "stopped" => "STOPPED", "fault" => "FAULT", _ => null };
            }

            con.Exec("INSERT OR IGNORE INTO agv_runs(device_id,job_id,started_at,received_at,updated_at) VALUES (?,?,?,?,?)", deviceId, job, at, now, now);
            // the earliest report of a stage counts (the PC may resend); a later "completed" ends the run
            if (step > 0)
                con.Exec($"UPDATE agv_runs SET step{step}_at=CASE WHEN step{step}_at IS NULL OR step{step}_at>? THEN ? ELSE step{step}_at END WHERE device_id=? AND job_id=?",
                    at, at, deviceId, job);
            con.Exec("UPDATE agv_runs SET started_at=CASE WHEN started_at>? THEN ? ELSE started_at END WHERE device_id=? AND job_id=?", at, at, deviceId, job);
            con.Exec(@"UPDATE agv_runs SET last_kind=?,last_position=?,last_message=?,event_count=event_count+1,updated_at=?,
                    status=COALESCE(?,CASE WHEN status='RUNNING' THEN 'RUNNING' ELSE status END),
                    finished_at=CASE WHEN ? IS NOT NULL THEN ? ELSE finished_at END
                WHERE device_id=? AND job_id=?",
                kind, position, Text("message"), now, state, state, at, deviceId, job);
        }
    }

    public static void Map(WebApplication app, Db db)
    {
        app.MapGet("/agv-runs", (HttpContext c) =>
        {
            var limit = Q.Int(c, "limit", 50, 1, 200)!.Value;
            var device = Q.Str(c, "device_id");
            return (IResult)new JsonResult(200, db.Read(con =>
            {
                var rows = con.All(@"SELECT * FROM agv_runs WHERE (? IS NULL OR device_id=?) ORDER BY started_at DESC, job_id LIMIT ?",
                    string.IsNullOrEmpty(device) ? null : device, string.IsNullOrEmpty(device) ? null : device, limit);
                foreach (var row in rows)
                {
                    int done = 0;
                    for (int i = 1; i <= 4; i++) if (row[$"step{i}_at"] != null) done = i;
                    row["steps_done"] = done;
                    row["step_names"] = StepNames;
                }
                return new Row { ["total"] = con.Count("SELECT count(*) FROM agv_runs"), ["items"] = rows };
            }));
        });

        // Live position: the worker PC reports the AGV's current state about every 2 seconds. One row per AGV (the latest report);
        // the history is in agv_runs and the work log events. A change of position/state/job also raises one AGV_LIVE notification
        // so the phone app refreshes; repeated identical reports only refresh reported_at.
        app.MapPost("/devices/{device_id}/agv-live", async (HttpContext c) =>
        {
            var deviceId = Convert.ToString(c.Request.RouteValues["device_id"], CultureInfo.InvariantCulture)!;
            var b = await B.ReadAsync(c);
            var state = b.Lit("state", new[] { "idle", "running", "stopping", "stopped", "completed", "fault", "offline" });
            var position = b.Str("position", required: false, max: 20, nullable: true);
            var positionText = b.Str("position_text", required: false, max: 60, nullable: true);
            var actionText = b.Str("action_text", required: false, max: 60, nullable: true);
            var angle = b.Int("angle", required: false, min: 0, max: 360, nullable: true);
            var job = b.Str("job_id", required: false, max: 80, nullable: true);
            var online = b.Bool("online", required: false, def: true) ?? true;
            var progress = b.Num("progress", required: false, min: 0, nullable: true);
            b.Finish();
            var user = Core.User(c);
            return (IResult)new JsonResult(200, db.Write(con =>
            {
                Core.Require(con, "devices", "device_id", deviceId);
                var now = Sec.UtcNow();
                var old = con.One("SELECT state,position,job_id,online FROM agv_live WHERE device_id=?", deviceId);
                bool changed = old == null || (string?)old["state"] != state || (string?)old["position"] != position || (string?)old["job_id"] != job
                    || Convert.ToInt64(old["online"]) != (online ? 1 : 0);
                con.Exec(@"INSERT INTO agv_live(device_id,state,position,position_text,action_text,angle,job_id,online,progress,reported_at,changed_at)
                    VALUES (?,?,?,?,?,?,?,?,?,?,?)
                    ON CONFLICT(device_id) DO UPDATE SET state=excluded.state,position=excluded.position,position_text=excluded.position_text,
                        action_text=excluded.action_text,angle=excluded.angle,job_id=excluded.job_id,online=excluded.online,progress=excluded.progress,
                        reported_at=excluded.reported_at,changed_at=CASE WHEN ? THEN excluded.changed_at ELSE changed_at END",
                    deviceId, state, position, positionText, actionText, angle, job, online ? 1 : 0, progress, now, now, changed ? 1 : 0);
                if (changed) Sec.RecordEvent(con, "AGV_LIVE", deviceId, user, new Row { ["state"] = state, ["position"] = position });
                con.Exec("UPDATE devices SET last_seen_at=? WHERE device_id=? AND heartbeat_enabled=0", now, deviceId);
                return Core.Require(con, "agv_live", "device_id", deviceId);
            }));
        });

        app.MapGet("/agv-live", (HttpContext c) => (IResult)new JsonResult(200, db.Read(con =>
        {
            var rows = con.All("SELECT * FROM agv_live ORDER BY device_id");
            return new Row { ["items"] = rows };
        })));

        // today = since 00:00 Korea time, like the other work log statistics
        app.MapGet("/agv-runs/summary", (HttpContext c) =>
        {
            var since = DateTime.UtcNow.AddHours(9).Date.AddHours(-9).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            return (IResult)new JsonResult(200, db.Read(con =>
            {
                var row = con.One(@"SELECT count(*) total, COALESCE(SUM(status='COMPLETED'),0) completed, COALESCE(SUM(status='RUNNING'),0) running,
                    COALESCE(SUM(status IN ('STOPPED','FAULT')),0) problem, COALESCE(SUM(step1_at IS NOT NULL),0) s1, COALESCE(SUM(step2_at IS NOT NULL),0) s2,
                    COALESCE(SUM(step3_at IS NOT NULL),0) s3, COALESCE(SUM(step4_at IS NOT NULL),0) s4 FROM agv_runs WHERE started_at>=?", since)!;
                row["since_utc"] = since;
                return row;
            }));
        });
    }
}
