// v5: work log of the worker PC (CAM1 supply / CAM3 loading).
//  - POST /pc-events (extended), POST /pc-events/batch, GET /pc-events (filters)
//  - work_jobs summary kept in the same transaction as the event
//  - GET /work-jobs, /work-jobs/{id}, /work-jobs/stats, CSV reports, one log file per day
// The server only records what the PC reports; it never moves anything. Events are never dropped because of order:
// odd order or odd times are stored and shown as a warning on the job.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GearServer;

using Row = Dictionary<string, object?>;

public static class WorkLog
{
    public static readonly string[] Stages =
    {
        "투입", "QR 인식", "검사", "분류", "적재", "운반", "통신",          // v2 stages (still accepted)
        "공급", "감지", "집기", "재시도", "작업", "정지·오류",              // v5 stages
    };
    public static readonly string[] Stations = { "CAM1_SUPPLY", "CAM3_LOAD" };

    // ---------- event definitions ----------
    sealed record F(string K, char T, bool Req = false, string[]? E = null, long Min = 0, long Max = 200);
    sealed record Def(string Station, string Stage, bool Job, string[]? Results, F[] Fields);

    static readonly string[] Slot = { "EMPTY", "OCCUPIED", "UNKNOWN" };
    static readonly string[] Verify = { "SUCCESS", "FAILED", "UNVERIFIABLE" };

    static readonly Dictionary<string, Def> Types = new()
    {
        ["OBJECT_DETECTED"] = new("CAM3_LOAD", "감지", true, new[] { "DETECTED" }, new[] { new F("detected_at", 't', true), new F("job_no", 'i', true, Max: 999999999) }),
        ["PALLET_CHECKED"] = new("CAM3_LOAD", "집기", true, new[] { "OK", "FULL" }, new[] { new F("slot_states", 'a', true), new F("target_slot", 'i', false, Min: 1, Max: 6), new F("pallet_id", 'd') }),
        ["PICK_STARTED"] = new("CAM3_LOAD", "집기", true, new[] { "STARTED" }, new[] { new F("started_at", 't'), new F("attempt_no", 'i', true, Min: 1, Max: 100) }),
        ["PICK_VERIFIED"] = new("CAM3_LOAD", "집기", true, Verify, new[] { new F("d22_state", 'e', true, new[] { "DETECTED", "CLEAR" }), new F("attempt_no", 'i', false, Min: 1, Max: 100) }),
        ["PICK_RETRY"] = new("CAM3_LOAD", "재시도", true, new[] { "RETRY" }, new[] { new F("retry_count", 'i', true, Min: 1, Max: 100), new F("reason", 's', true, Max: 200) }),
        ["PLACE_STARTED"] = new("CAM3_LOAD", "적재", true, new[] { "STARTED" }, new[] { new F("pallet_id", 'd', true), new F("slot_number", 'i', true, Min: 1, Max: 6) }),
        ["PLACE_PHASE"] = new("CAM3_LOAD", "적재", true, null, new[] { new F("phase", 'e', true, new[] { "VIA", "ABOVE_SLOT", "LOWERING", "GRIPPER_OPEN", "RETREAT" }), new F("slot_number", 'i', false, Min: 1, Max: 6) }),
        ["PLACE_VERIFIED"] = new("CAM3_LOAD", "적재", true, Verify, new[] { new F("camera_result", 'e', true, Verify), new F("slot_number", 'i', false, Min: 1, Max: 6) }),
        ["JOB_FINISHED"] = new("CAM3_LOAD", "작업", true, new[] { "SUCCESS", "PICK_FAILED", "PLACE_FAILED", "UNVERIFIED" },
            new[] { new F("final_result", 'e', true, new[] { "SUCCESS", "PICK_FAILED", "PLACE_FAILED", "UNVERIFIED" }), new F("duration_ms", 'i', true, Max: 86400000) }),
        ["JOB_STOPPED"] = new("CAM3_LOAD", "정지·오류", true, new[] { "STOPPED" }, new[] { new F("phase", 's', true, Max: 40), new F("cause", 's', true, Max: 80), new F("error_id", 'd') }),
        ["JOB_ERROR"] = new("CAM3_LOAD", "정지·오류", true, new[] { "ERROR" }, new[] { new F("phase", 's', true, Max: 40), new F("cause", 's', true, Max: 80), new F("error_id", 'd') }),
        ["SUPPLY_GEAR_DONE"] = new("CAM1_SUPPLY", "공급", true, new[] { "COMPLETED", "ABORTED" }, new[]
        {
            new F("session_id", 'd', true), new F("gear_no", 'i', true, Max: 999999999), new F("mode", 'e', true, new[] { "CONTINUOUS", "SINGLE" }),
            new F("started_at", 't', true), new F("cylinder_started_at", 't'), new F("ended_at", 't', true), new F("duration_ms", 'i', false, Max: 86400000),
            new F("outcome", 'e', true, new[] { "COMPLETED", "ABORTED" }), new F("abort_cause", 's', false, Max: 40),
            new F("gear_x", 'i', false, Max: 100000), new F("gear_y", 'i', false, Max: 100000), new F("error_id", 'd'),
        }),
        ["SUPPLY_OPERATOR_ACTION"] = new("CAM1_SUPPLY", "공급", false, null, new[] { new F("action", 'e', true, new[] { "CONNECT", "DISCONNECT", "HOME_POSE", "RECOVER", "TEACHING_FILE_CHANGED" }), new F("session_id", 'd') }),
        ["SUPPLY_SESSION_STARTED"] = new("CAM1_SUPPLY", "공급", false, new[] { "STARTED" }, new[] { new F("session_id", 'd', true), new F("teaching_file", 's', true, Max: 120) }),
    };

    static readonly Regex TimeRx = new(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\z", RegexOptions.Compiled);

    public static bool TryTime(string? s, out DateTime t)
    {
        t = default;
        return s != null && TimeRx.IsMatch(s) && DateTime.TryParseExact(s, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
    }

    static ApiEx Bad(string type, string field, string msg, object? input = null) =>
        new(422, new List<object> { B.Err(type, new object[] { "body", field }, msg, input) });

    // ---------- parsed event ----------
    sealed class Ev
    {
        public string EventId = "", DeviceId = "", Stage = "", Result = "", Message = "", Source = "";
        public string? ProductId, Station, JobId, EventType, OccurredAt, DetailJson;
        public long? Qr, JobSeq;
        public JsonElement? Detail;
        public Def? D;
        public bool Adapted;   // PC format: old fields only, the work-log data sits in message as JSON (see TryAdapt)
    }

    // ---------- worker PC (VisionCell CAM3) format ----------
    // The PC sends the old /pc-events fields and puts version, eventType, occurredAt, operationId, slot, attempt, ... into
    // message as a JSON text. The server reads that text so the events also build the work_jobs summary.
    static readonly Regex TypeRx = new(@"^[A-Z][A-Z0-9_]{1,39}\z", RegexOptions.Compiled);

    static void TryAdapt(Ev e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.Message);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("eventType", out var t) || t.ValueKind != JsonValueKind.String) return;
            var type = t.GetString()!;
            if (!TypeRx.IsMatch(type)) return;
            e.EventType = type; e.Station = "CAM3_LOAD"; e.Adapted = true;
            if (r.TryGetProperty("occurredAt", out var o) && o.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(o.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at))
                e.OccurredAt = Q.Utc(at);
            if (r.TryGetProperty("operationId", out var op) && op.ValueKind == JsonValueKind.String && Pat.Id.IsMatch(op.GetString()!)) e.JobId = op.GetString();
            e.Detail = r.Clone();
            e.DetailJson = e.Message;
        }
        catch (JsonException) { /* plain text message: stays an old style event */ }
    }

    // readable text of an event: the PC's own sentence (message.message) when the message is JSON
    static string Human(Ev e) => e.Adapted && Str(e.Detail, "message") is { Length: > 0 } m ? m : e.Message;

    static Ev Parse(B b)
    {
        var e = new Ev
        {
            EventId = b.Str("event_id", id: true)!,
            DeviceId = b.Str("device_id", id: true)!,
            ProductId = b.Str("product_id", required: false, nullable: true),
            Qr = b.Int("qr_number", required: false, min: 1, max: 6, nullable: true),
        };
        var stage = b.Str("stage", required: false, nullable: true);
        e.Result = b.Str("result", min: 1, max: 40)!;
        e.Message = b.Str("message", min: 1, max: 1000)!;
        e.Source = b.Lit("source", new[] { "LIVE", "TEST" })!;
        e.Station = b.Lit("station", Stations, required: false);
        e.JobId = b.Str("job_id", required: false, nullable: true, id: true);
        e.JobSeq = b.Int("job_seq", required: false, min: 0, max: 1000000, nullable: true);
        e.EventType = b.Str("event_type", required: false, nullable: true, max: 40);
        e.OccurredAt = b.Str("occurred_at", required: false, nullable: true, max: 19);
        e.Detail = b.Obj("detail");
        b.Finish();

        if (string.IsNullOrEmpty(e.ProductId)) e.ProductId = null;
        if (stage != null && !Stages.Contains(stage))
            throw Bad("literal_error", "stage", "Input should be " + string.Join(", ", Stages.Select(a => "'" + a + "'")), stage);

        if (e.EventType == null)
        {
            // old style event (v2): only the old fields
            if (stage == null) throw new ApiEx(422, new List<object> { B.Err("missing", new object[] { "body", "stage" }, "Field required", null) });
            if (e.Station != null || e.JobId != null || e.JobSeq != null || e.OccurredAt != null || e.Detail != null)
                throw Bad("value_error", "event_type", "Value error, station, job_id, job_seq, occurred_at and detail need an event_type");
            e.Stage = stage;
            TryAdapt(e);
            return e;
        }

        if (!Types.TryGetValue(e.EventType, out var d))
            throw Bad("literal_error", "event_type", "Input should be " + string.Join(", ", Types.Keys.Select(a => "'" + a + "'")), e.EventType);
        e.D = d;
        if (e.Station != null && e.Station != d.Station) throw Bad("value_error", "station", $"Value error, {e.EventType} belongs to station {d.Station}", e.Station);
        e.Station = d.Station;
        if (stage != null && stage != d.Stage) throw Bad("value_error", "stage", $"Value error, {e.EventType} uses stage '{d.Stage}'", stage);
        e.Stage = d.Stage;
        if (e.OccurredAt == null) throw new ApiEx(422, new List<object> { B.Err("missing", new object[] { "body", "occurred_at" }, "Field required", null) });
        if (!TryTime(e.OccurredAt, out _)) throw Bad("value_error", "occurred_at", "Value error, use UTC time like 2026-11-24 01:08:53", e.OccurredAt);
        if (d.Job && e.JobId == null) throw new ApiEx(422, new List<object> { B.Err("missing", new object[] { "body", "job_id" }, "Field required", null) });
        if (d.Job && e.JobSeq == null)
        {
            if (e.EventType == "SUPPLY_GEAR_DONE") e.JobSeq = 1;
            else throw new ApiEx(422, new List<object> { B.Err("missing", new object[] { "body", "job_seq" }, "Field required", null) });
        }
        if (d.Results != null && !d.Results.Contains(e.Result))
            throw Bad("literal_error", "result", "Input should be " + string.Join(", ", d.Results.Select(a => "'" + a + "'")), e.Result);
        ValidateDetail(e, d);
        e.DetailJson = e.Detail.HasValue ? PyJson.Dumps(e.Detail.Value, sortKeys: true) : null;
        return e;
    }

    static void ValidateDetail(Ev e, Def d)
    {
        var errs = new List<object>();
        void Err(string type, string key, string msg, object? input) => errs.Add(B.Err(type, new object[] { "body", "detail", key }, msg, input));
        var el = e.Detail;
        if (el == null)
        {
            if (d.Fields.Any(f => f.Req)) throw new ApiEx(422, new List<object> { B.Err("missing", new object[] { "body", "detail" }, "Field required", null) });
            return;
        }
        foreach (var prop in el.Value.EnumerateObject())
            if (!d.Fields.Any(f => f.K == prop.Name)) Err("extra_forbidden", prop.Name, "Extra inputs are not permitted", prop.Value);
        foreach (var f in d.Fields)
        {
            if (!el.Value.TryGetProperty(f.K, out var v) || v.ValueKind == JsonValueKind.Null)
            {
                if (f.Req) Err("missing", f.K, "Field required", null);
                continue;
            }
            switch (f.T)
            {
                case 's':
                    if (v.ValueKind != JsonValueKind.String) Err("string_type", f.K, "Input should be a valid string", v);
                    else if (v.GetString()!.Length == 0 || v.GetString()!.Length > f.Max) Err("string_length", f.K, $"String should have 1 to {f.Max} characters", v);
                    else if (f.K == "teaching_file" && v.GetString()!.IndexOfAny(new[] { '\\', '/', ':' }) >= 0) Err("value_error", f.K, "Value error, send the file name only (no folder path)", v);
                    break;
                case 'd':
                    if (v.ValueKind != JsonValueKind.String || !Pat.Id.IsMatch(v.GetString()!)) Err("string_pattern_mismatch", f.K, $"String should match pattern '{Pat.IdText}'", v);
                    break;
                case 'i':
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var n)) Err("int_type", f.K, "Input should be a valid integer", v);
                    else if (n < f.Min || n > f.Max) Err("int_range", f.K, $"Input should be between {f.Min} and {f.Max}", v);
                    break;
                case 't':
                    if (v.ValueKind != JsonValueKind.String || !TryTime(v.GetString(), out _)) Err("value_error", f.K, "Value error, use UTC time like 2026-11-24 01:08:53", v);
                    break;
                case 'e':
                    if (v.ValueKind != JsonValueKind.String || !f.E!.Contains(v.GetString())) Err("literal_error", f.K, "Input should be " + string.Join(", ", f.E!.Select(a => "'" + a + "'")), v);
                    break;
                case 'a':
                    if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 6 || v.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || !Slot.Contains(x.GetString())))
                        Err("value_error", f.K, "Value error, 6 items of EMPTY / OCCUPIED / UNKNOWN", v);
                    break;
            }
        }
        if (errs.Count == 0)
        {
            string S(string k) => el.Value.TryGetProperty(k, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString()! : "";
            if (e.EventType == "JOB_FINISHED" && S("final_result") != e.Result) Err("value_error", "final_result", "Value error, must equal result", S("final_result"));
            if (e.EventType == "PLACE_VERIFIED" && S("camera_result") != e.Result) Err("value_error", "camera_result", "Value error, must equal result", S("camera_result"));
            if (e.EventType == "SUPPLY_GEAR_DONE")
            {
                if (S("outcome") != e.Result) Err("value_error", "outcome", "Value error, must equal result", S("outcome"));
                if (S("outcome") == "ABORTED" && S("abort_cause").Length == 0) Err("missing", "abort_cause", "abort_cause is required when the gear was aborted", null);
                if (S("outcome") == "COMPLETED" && S("abort_cause").Length > 0) Err("value_error", "abort_cause", "Value error, only for ABORTED", S("abort_cause"));
            }
            if (e.EventType == "PALLET_CHECKED")
            {
                bool full = e.Result == "FULL";
                bool hasTarget = el.Value.TryGetProperty("target_slot", out var ts) && ts.ValueKind == JsonValueKind.Number;
                if (full && hasTarget) Err("value_error", "target_slot", "Value error, no target slot when FULL", ts);
                if (!full && !hasTarget) Err("missing", "target_slot", "Field required", null);
            }
        }
        if (errs.Count > 0) throw new ApiEx(422, errs);
    }

    // ---------- store (one transaction) ----------
    static bool Eq(object? a, object? b)
    {
        if (a == null || b == null) return a == null && b == null;
        if (a is long || b is long) return Convert.ToInt64(a) == Convert.ToInt64(b);
        return a.Equals(b);
    }

    sealed record Stored(Row Row, bool Duplicate, string? JobStatus);

    static Stored Store(Conn con, Ev e, Row? user)
    {
        var old = con.One("SELECT * FROM qr_events WHERE event_id=?", e.EventId);
        if (old != null)
        {
            bool legacy = Eq(old["device_id"], e.DeviceId) && Eq(old["product_id"], e.ProductId) && Eq(old["qr_number"], e.Qr) && Eq(old["stage"], e.Stage)
                && Eq(old["result"], e.Result) && Eq(old["message"], e.Message) && Eq(old["source"], e.Source);
            // PC format: the extra columns were filled by the server from message, so only the PC's own fields are compared
            bool extra = e.Adapted || (Eq(old["station"], e.Station) && Eq(old["job_id"], e.JobId) && Eq(old["job_seq"], e.JobSeq)
                && Eq(old["event_type"], e.EventType) && Eq(old["occurred_at"], e.OccurredAt) && Eq(old["detail_json"], e.DetailJson));
            if (!legacy || !extra) throw new ApiEx(409, "Event ID reused with different data");
            return new Stored(Decorate(old), true, null);
        }
        Core.Require(con, "devices", "device_id", e.DeviceId);
        if (e.ProductId != null)
        {
            var product = Core.Require(con, "products", "product_id", e.ProductId);
            if (e.Qr != null && Convert.ToInt64(product["qr_number"]) != e.Qr) throw new ApiEx(409, "QR mismatch");
        }
        if (e.D is { Job: true } && e.JobId != null)
        {
            var existing = con.One("SELECT station FROM work_jobs WHERE job_id=?", e.JobId);
            if (existing != null && (string?)existing["station"] != e.Station) throw new ApiEx(409, "job_id belongs to another station");
        }
        // PC format has no sequence number: the arrival order inside one operation is the order
        if (e.Adapted && e.JobId != null)
            e.JobSeq = Convert.ToInt64(con.Scalar("SELECT COALESCE(MAX(job_seq),0)+1 FROM qr_events WHERE job_id=?", e.JobId) ?? 1L);
        con.Exec(@"INSERT INTO qr_events(event_id,device_id,product_id,qr_number,stage,result,message,source,station,job_id,job_seq,event_type,occurred_at,detail_json)
            VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?)", e.EventId, e.DeviceId, e.ProductId, e.Qr, e.Stage, e.Result, e.Message, e.Source,
            e.Station, e.JobId, e.JobSeq, e.EventType, e.OccurredAt, e.DetailJson);
        Sec.RecordEvent(con, "PC_EVENT", e.EventId, user, new Row { ["product_id"] = e.ProductId, ["stage"] = e.Stage, ["station"] = e.Station, ["job_id"] = e.JobId, ["event_type"] = e.EventType });
        // CAM2 inspection events (message JSON with kind CAM2_...) are also kept as one row per gear
        if (e.EventType == null && e.Stage == "검사" && e.Source == "LIVE") Cam2.Apply(con, e.DeviceId, e.EventId, e.Message, user);
        // AGV 2 route events (stage 운반) are also kept as one row per run with four stage times
        if (e.EventType == null && e.Stage == "운반" && e.Source == "LIVE") Agv.Apply(con, e.DeviceId, e.Message);
        // proof of life for devices that do not send heartbeats (a heartbeat-watched device keeps its own last_seen_at)
        con.Exec("UPDATE devices SET last_seen_at=? WHERE device_id=? AND heartbeat_enabled=0", Sec.UtcNow(), e.DeviceId);
        string? status = null;
        if (e.D is { Job: true } && e.JobId != null)
        {
            status = Apply(con, e);
            Sec.RecordEvent(con, "JOB_UPDATE", e.JobId, user, new Row { ["station"] = e.Station, ["event_type"] = e.EventType, ["status"] = status });
        }
        else if (e.Adapted)
        {
            if (e.JobId != null)
            {
                status = ApplyAdapted(con, e);
                if (e.EventType != "STAGE_UPDATE")   // very chatty; the PC_EVENT notification above is enough
                    Sec.RecordEvent(con, "JOB_UPDATE", e.JobId, user, new Row { ["station"] = e.Station, ["event_type"] = e.EventType, ["status"] = status });
            }
            if (e.EventType == "CONNECTION_CHANGED") UpdateConnectionDetail(con, e);
        }
        return new Stored(Decorate(Core.Require(con, "qr_events", "event_id", e.EventId)), false, status);
    }

    // adds the parsed detail object next to detail_json
    static Row Decorate(Row r)
    {
        if (r.TryGetValue("detail_json", out var dj) && dj is string s)
        {
            using var doc = JsonDocument.Parse(s);
            r["detail"] = doc.RootElement.Clone();
        }
        else r["detail"] = null;
        return r;
    }

    static DateTime Time(string s) => DateTime.ParseExact(s, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    static string? Str(JsonElement? d, string k) => d.HasValue && d.Value.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static long? Lng(JsonElement? d, string k) => d.HasValue && d.Value.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    // Updates work_jobs from one stored event. Returns the job status afterwards.
    static string Apply(Conn con, Ev e)
    {
        var warns = new List<string>();
        var jobId = e.JobId!;
        var d = e.Detail;
        var maxSeqObj = con.Scalar("SELECT MAX(job_seq) FROM qr_events WHERE job_id=? AND event_id<>?", jobId, e.EventId);
        long? maxSeq = maxSeqObj == null ? null : Convert.ToInt64(maxSeqObj);
        long seq = e.JobSeq ?? 0;
        bool latest = maxSeq == null || seq >= maxSeq;

        var job = con.One("SELECT * FROM work_jobs WHERE job_id=?", jobId);
        if (job == null)
        {
            con.Exec("INSERT INTO work_jobs(job_id,station,device_id,source,status,started_at) VALUES (?,?,?,?, 'RUNNING', ?)",
                jobId, e.Station, e.DeviceId, e.Source, e.OccurredAt);
            job = con.One("SELECT * FROM work_jobs WHERE job_id=?", jobId)!;
        }
        else if ((string?)job["device_id"] != e.DeviceId) warns.Add("다른 장비에서 온 이벤트");

        var set = new List<(string Col, object? Val)>();
        void Set(string col, object? v) { set.RemoveAll(x => x.Col == col); set.Add((col, v)); }
        object? Cur(string col) => set.Any(x => x.Col == col) ? set.Last(x => x.Col == col).Val : job![col];

        string curStatus = (string)job["status"]!;
        bool wasTerminal = curStatus != "RUNNING";
        bool terminal = e.EventType is "JOB_FINISHED" or "JOB_STOPPED" or "JOB_ERROR" or "SUPPLY_GEAR_DONE";
        if (maxSeq != null && seq < maxSeq) warns.Add("순서 뒤바뀜 수신");
        if (wasTerminal && !terminal && maxSeq != null && seq > maxSeq) warns.Add("작업 종료 후 도착한 이벤트");

        // earliest known start
        string? first = (string?)job["started_at"];
        string candidate = e.EventType == "OBJECT_DETECTED" ? Str(d, "detected_at") ?? e.OccurredAt! : e.EventType == "SUPPLY_GEAR_DONE" ? Str(d, "started_at")! : e.OccurredAt!;
        if (first == null || string.CompareOrdinal(candidate, first) < 0) Set("started_at", candidate);

        // clock check: PC time far from the server time
        if (TryTime(e.OccurredAt, out var occ) && Math.Abs((DateTime.UtcNow - occ).TotalHours) > 24) warns.Add("PC 시계 오차(24시간 이상)");

        void Max(string col, long? v) { if (v != null) { var c = job![col] == null ? 0 : Convert.ToInt64(job[col]); if (v > c) Set(col, v); } }

        switch (e.EventType)
        {
            case "OBJECT_DETECTED": Set("seq_no", Lng(d, "job_no")); break;
            case "PALLET_CHECKED":
                if (Lng(d, "target_slot") is long ts) Set("slot_number", ts);
                if (Str(d, "pallet_id") is string pid) SetPallet(con, pid, Set, warns);
                break;
            case "PICK_STARTED": Max("pick_attempts", Lng(d, "attempt_no")); if (latest) Set("last_phase", "PICK"); break;
            case "PICK_VERIFIED": Max("pick_attempts", Lng(d, "attempt_no")); if (latest) Set("last_phase", "PICK_CHECK"); break;
            case "PICK_RETRY": Max("retry_count", Lng(d, "retry_count")); if (latest) Set("last_phase", "PICK_RETRY"); break;
            case "PLACE_STARTED":
                if (Str(d, "pallet_id") is string pid2) SetPallet(con, pid2, Set, warns);
                Set("slot_number", Lng(d, "slot_number"));
                if (latest) Set("last_phase", "PLACE");
                break;
            case "PLACE_PHASE": if (latest) Set("last_phase", Str(d, "phase")); if (Lng(d, "slot_number") is long s1) Set("slot_number", s1); break;
            case "PLACE_VERIFIED":
                Set("place_confirmed", Str(d, "camera_result") == "SUCCESS" ? 1L : Str(d, "camera_result") == "FAILED" ? 0L : null);
                if (Lng(d, "slot_number") is long s2) Set("slot_number", s2);
                if (latest) Set("last_phase", "PLACE_CHECK");
                break;
            case "JOB_FINISHED":
            case "JOB_STOPPED":
            case "JOB_ERROR":
            case "SUPPLY_GEAR_DONE":
                if (!latest) { warns.Add("마지막 순번이 아닌 종료 이벤트(무시)"); break; }
                string finishedAt = e.EventType == "SUPPLY_GEAR_DONE" ? Str(d, "ended_at")! : e.OccurredAt!;
                string status; string? failure = null; string? final = null; string? cause = null;
                switch (e.EventType)
                {
                    case "JOB_FINISHED":
                        final = Str(d, "final_result");
                        status = final == "SUCCESS" ? "COMPLETED" : "FAILED";
                        if (status == "FAILED")
                        {
                            // short reason first (what failed), then what the PC wrote when that adds something
                            var label = final switch { "PICK_FAILED" => "집기 실패", "PLACE_FAILED" => "적재 실패", _ => "확인 불가" };
                            failure = e.Message.Contains(label) ? e.Message : label + " · " + e.Message;
                        }
                        break;
                    case "JOB_STOPPED": status = "STOPPED"; final = "STOPPED"; cause = Str(d, "cause"); failure = e.Message; Set("last_phase", Str(d, "phase")); break;
                    case "JOB_ERROR": status = "ERROR"; final = "ERROR"; cause = Str(d, "cause"); failure = e.Message; Set("last_phase", Str(d, "phase")); break;
                    default:
                        final = Str(d, "outcome");
                        status = final == "COMPLETED" ? "COMPLETED" : "STOPPED";
                        cause = Str(d, "abort_cause");
                        if (status == "STOPPED") failure = e.Message;
                        Set("session_id", Str(d, "session_id")); Set("seq_no", Lng(d, "gear_no")); Set("mode", Str(d, "mode"));
                        break;
                }
                Set("status", status); Set("final_result", final); Set("abort_cause", cause); Set("failure_reason", failure); Set("finished_at", finishedAt);
                long? given = Lng(d, "duration_ms");
                string? startedAt = e.EventType == "SUPPLY_GEAR_DONE" ? Str(d, "started_at") : (string?)Cur("started_at");
                long? diff = startedAt != null && TryTime(startedAt, out var st) && TryTime(finishedAt, out var fin) ? (long)(fin - st).TotalMilliseconds : null;
                long? duration = given ?? diff;
                if (duration != null && duration < 0) { warns.Add("종료 시각이 시작 시각보다 앞섬"); duration = given; }
                if (given != null && diff != null && Math.Abs(given.Value - diff.Value) > Math.Max(2000, given.Value * 0.05)) warns.Add($"소요 시간 불일치(보고 {given} ms, 시각 차이 {diff} ms)");
                Set("duration_ms", duration);
                if (Str(d, "error_id") is string errId)
                {
                    if (con.One("SELECT 1 FROM error_logs WHERE error_id=?", errId) != null) Set("error_id", errId);
                    else warns.Add("알 수 없는 error_id");
                }
                break;
        }
        if (e.ProductId != null && job["product_id"] == null) Set("product_id", e.ProductId);

        return Commit(con, jobId, job, set, warns, e.Message);
    }

    // writes the collected column changes of one job (shared by Apply and ApplyAdapted)
    static string Commit(Conn con, string jobId, Row job, List<(string Col, object? Val)> set, List<string> warns, string fallbackReason)
    {
        void Set(string col, object? v) { set.RemoveAll(x => x.Col == col); set.Add((col, v)); }
        object? Cur(string col) => set.Any(x => x.Col == col) ? set.Last(x => x.Col == col).Val : job[col];

        // the table requires a reason for FAILED/ERROR and a finish time for any finished job
        if (set.Any(x => x.Col == "status"))
        {
            var st2 = (string)Cur("status")!;
            if (st2 is "FAILED" or "ERROR" && string.IsNullOrEmpty(Cur("failure_reason") as string)) Set("failure_reason", fallbackReason);
        }

        if (warns.Count > 0)
        {
            var prev = (job["warning"] as string) ?? "";
            var parts = prev.Length == 0 ? new List<string>() : prev.Split(" | ").ToList();
            foreach (var w in warns) if (!parts.Contains(w)) parts.Add(w);
            var joined = string.Join(" | ", parts);
            Set("warning", joined.Length > 500 ? joined[..500] : joined);
        }

        var cols = string.Join(",", set.Select(x => x.Col + "=?"));
        con.Exec($"UPDATE work_jobs SET {(cols.Length > 0 ? cols + "," : "")}event_count=(SELECT COUNT(*) FROM qr_events WHERE job_id=?),updated_at=? WHERE job_id=?",
            set.Select(x => x.Val).Concat(new object?[] { jobId, Sec.UtcNow(), jobId }).ToArray());
        return (string)con.Scalar("SELECT status FROM work_jobs WHERE job_id=?", jobId)!;
    }

    static readonly string[] StageWords = { "경유", "칸 위", "내려놓기", "집게 열기", "후퇴" };

    // Work log of the PC format (CAM3). Operation = one run of the PC's ExecuteAsync: an automatic cycle (starts with OBJECT_DETECTED)
    // or a manual action (button press). Manual ones are kept but marked MANUAL and left out of the statistics.
    static string ApplyAdapted(Conn con, Ev e)
    {
        var d = e.Detail;
        var jobId = e.JobId!;
        var warns = new List<string>();
        var job = con.One("SELECT * FROM work_jobs WHERE job_id=?", jobId);
        if (job == null)
        {
            // display number: next free number of this device
            long no = Convert.ToInt64(con.Scalar("SELECT COALESCE(MAX(seq_no),0)+1 FROM work_jobs WHERE station='CAM3_LOAD' AND device_id=?", e.DeviceId) ?? 1L);
            con.Exec("INSERT INTO work_jobs(job_id,station,device_id,seq_no,mode,source,status,started_at) VALUES (?,?,?,?,?,?, 'RUNNING', ?)",
                jobId, "CAM3_LOAD", e.DeviceId, no, "MANUAL", e.Source, e.OccurredAt ?? Sec.UtcNow());
            job = con.One("SELECT * FROM work_jobs WHERE job_id=?", jobId)!;
        }
        else if ((string?)job["station"] != "CAM3_LOAD") throw new ApiEx(409, "job_id belongs to another station");

        var set = new List<(string Col, object? Val)>();
        void Set(string col, object? v) { set.RemoveAll(x => x.Col == col); set.Add((col, v)); }
        object? Cur(string col) => set.Any(x => x.Col == col) ? set.Last(x => x.Col == col).Val : job![col];
        void Max(string col, long? v) { if (v != null) { var c = job![col] == null ? 0 : Convert.ToInt64(job[col]); if (v > c) Set(col, v); } }

        if (e.OccurredAt != null && (job["started_at"] == null || string.CompareOrdinal(e.OccurredAt, (string)job["started_at"]!) < 0)) Set("started_at", e.OccurredAt);
        if (TryTime(e.OccurredAt, out var occ) && Math.Abs((DateTime.UtcNow - occ).TotalHours) > 24) warns.Add("PC 시계 오차(24시간 이상)");
        if ((string)job["status"]! != "RUNNING" && e.EventType is not ("OPERATION_COMPLETED" or "AUTOMATION_STOPPED"))
            warns.Add("작업 종료 후 도착한 이벤트");
        if ((string?)job["device_id"] != e.DeviceId) warns.Add("다른 장비에서 온 이벤트");

        string? message = Str(d, "message");
        long? slot = Lng(d, "slot");
        switch (e.EventType)
        {
            case "OBJECT_DETECTED": Set("mode", "AUTO"); break;
            case "PALLET_INSPECTED":
                if (slot is >= 1 and <= 6) Set("slot_number", slot);
                Set("last_phase", "PALLET_CHECK");
                LinkPallet(con, d, Set);
                break;
            case "PICKUP_STARTED":
            case "PICKUP_RETRY":
                Max("pick_attempts", Lng(d, "attempt"));
                if (e.EventType == "PICKUP_RETRY" && Lng(d, "attempt") is long at && at > 1) Max("retry_count", at - 1);
                Set("last_phase", e.EventType == "PICKUP_RETRY" ? "PICK_RETRY" : "PICK");
                break;
            case "PICKUP_VERIFIED": Set("last_phase", "PICK_CHECK"); break;
            case "PLACEMENT_STARTED":
                if (slot is >= 1 and <= 6) Set("slot_number", slot);
                Set("last_phase", "PLACE");
                LinkPallet(con, d, Set);
                break;
            case "STAGE_UPDATE":
                if (message != null && StageWords.FirstOrDefault(w => message.Contains(w, StringComparison.Ordinal)) is { } word) Set("last_phase", word);
                break;
            case "PLACEMENT_INSPECTED":
                Set("last_phase", "PLACE_CHECK");
                Set("place_confirmed", e.Result == "SUCCESS" ? 1L : 0L);
                break;
            case "PLACEMENT_VERIFIED":
                if (e.Result == "SUCCESS") Set("place_confirmed", 1L);
                if (slot is >= 1 and <= 6) Set("slot_number", slot);
                break;
            case "OPERATION_COMPLETED":
            {
                bool auto = (string?)Cur("mode") == "AUTO";
                bool confirmed = Cur("place_confirmed") != null && Convert.ToInt64(Cur("place_confirmed")) == 1;
                string status, final; string? cause = null, reason = null;
                string text = message ?? "작업 종료";
                if (e.Result == "COMPLETED")
                {
                    if (!auto) { status = "COMPLETED"; final = "PROCEDURE_DONE"; }
                    else if (confirmed) { status = "COMPLETED"; final = "SUCCESS"; }
                    else if (PalletFull(con, jobId)) { status = "STOPPED"; final = "PALLET_FULL"; cause = "PALLET_FULL"; reason = "팔레트 가득 참"; }
                    else { status = "FAILED"; final = "UNVERIFIED"; reason = "적재 확인 없이 종료"; }
                }
                else if (e.Result == "CANCELLED") { status = "STOPPED"; final = "CANCELLED"; cause = "CANCELLED"; reason = text; }
                else
                {
                    status = "FAILED"; reason = text;
                    if (con.One("SELECT 1 FROM qr_events WHERE job_id=? AND event_type='PLACEMENT_INSPECTED' AND result='FAILED'", jobId) != null) final = "PLACE_FAILED";
                    else if (con.One("SELECT 1 FROM qr_events WHERE job_id=? AND event_type='PICKUP_VERIFIED' AND result='FAILED'", jobId) != null || text.Contains("집기")) final = "PICK_FAILED";
                    else final = "FAILED";
                }
                string finishedAt = e.OccurredAt ?? Sec.UtcNow();
                Set("status", status); Set("final_result", final); Set("abort_cause", cause); Set("failure_reason", reason); Set("finished_at", finishedAt);
                long? given = Lng(d, "durationMs");
                long? diff = Cur("started_at") is string s0 && TryTime(s0, out var st) && TryTime(finishedAt, out var fin) ? (long)(fin - st).TotalMilliseconds : null;
                Set("duration_ms", given ?? (diff is >= 0 ? diff : null));
                break;
            }
        }
        if (e.ProductId != null && job["product_id"] == null) Set("product_id", e.ProductId);
        return Commit(con, jobId, job, set, warns, Str(d, "message") ?? "작업 실패");
    }

    // the PC sends the pallet name typed by the operator; it is linked only when it is a registered pallet
    static void LinkPallet(Conn con, JsonElement? d, Action<string, object?> set)
    {
        if (Str(d, "palletId") is { Length: > 0 } pid && con.One("SELECT 1 FROM pallets WHERE pallet_id=?", pid) != null) set("pallet_id", pid);
    }

    // last pallet check of the job showed no empty slot
    static bool PalletFull(Conn con, string jobId)
    {
        var row = con.One("SELECT detail_json FROM qr_events WHERE job_id=? AND event_type='PALLET_INSPECTED' ORDER BY job_seq DESC LIMIT 1", jobId);
        if (row?["detail_json"] is not string json) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            bool noSlot = !r.TryGetProperty("slot", out var s) || s.ValueKind != JsonValueKind.Number;
            bool hasEmpty = r.TryGetProperty("occupancy", out var o) && o.ValueKind == JsonValueKind.Array && o.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "Empty");
            return noSlot && !hasEmpty;
        }
        catch (JsonException) { return false; }
    }

    // CONNECTION_CHANGED carries what the PC could confirm about the Raspberry Pi and the Arduino: show it as the device status detail
    static void UpdateConnectionDetail(Conn con, Ev e)
    {
        // The PC says it connected to / released the equipment: the apps show that as online / offline instead of "unconfirmed".
        // (CAM3 sends no heartbeat, so this report is the only proof; the apps also show the time of the last report.)
        if (e.Result is "CONNECTED" or "DISCONNECTED")
            con.Exec("UPDATE devices SET connection_status=? WHERE device_id=? AND heartbeat_enabled=0", e.Result == "CONNECTED" ? "ONLINE" : "OFFLINE", e.DeviceId);
        try
        {
            if (Str(e.Detail, "evidence") is not { Length: > 0 } text) return;
            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return;
            var map = new Row();
            if (r.TryGetProperty("piResponding", out var pi) && pi.ValueKind is JsonValueKind.True or JsonValueKind.False) map["pi_connected"] = pi.GetBoolean();
            if (r.TryGetProperty("arduinoResponding", out var ar) && ar.ValueKind is JsonValueKind.True or JsonValueKind.False) map["arduino_responding"] = ar.GetBoolean();
            if (map.Count == 0) return;   // unknown stays unknown: no physical disconnect is claimed
            map["source"] = "CAM3_PC_EVENT";
            map["reported_at"] = Sec.UtcNow();
            con.Exec("UPDATE devices SET status_detail_json=? WHERE device_id=?", PyJson.Dumps(map, sortKeys: true), e.DeviceId);
        }
        catch (JsonException) { }
    }

    static void SetPallet(Conn con, string pid, Action<string, object?> set, List<string> warns)
    {
        if (con.One("SELECT 1 FROM pallets WHERE pallet_id=?", pid) != null) set("pallet_id", pid);
        else warns.Add($"등록되지 않은 팔레트 {pid}");
    }

    // ---------- file log ----------
    static readonly object LogLock = new();

    static void WriteLogLine(Settings cfg, Ev e)
    {
        try
        {
            if (string.IsNullOrEmpty(cfg.LogDir)) return;
            Directory.CreateDirectory(cfg.LogDir);
            var line = $"{Sec.UtcNow()}Z | {e.DeviceId} | {e.Station ?? "-"} | {e.JobId ?? "-"}#{e.JobSeq?.ToString() ?? "-"} | {e.EventType ?? e.Stage} | {e.Result} | {Human(e).Replace('\r', ' ').Replace('\n', ' ')}{Environment.NewLine}";
            lock (LogLock) File.AppendAllText(Path.Combine(cfg.LogDir, $"pc_events-{DateTime.UtcNow:yyyyMMdd}.log"), line, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a full disk must not stop work logging */ }
    }

    // ---------- helpers for listing ----------
    static string? UtcParam(HttpContext c, string name)
    {
        var d = Q.Date(c, name);
        return d == null ? null : Q.Utc(d.Value.At);
    }

    static string Cell(object? v)
    {
        var s = v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture)!;
        return s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    static IResult Csv(HttpContext c, string file, string[] header, IEnumerable<Row> rows)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(",", header)).Append("\r\n");
        foreach (var r in rows) sb.Append(string.Join(",", header.Select(h => Cell(r.TryGetValue(h, out var v) ? v : null)))).Append("\r\n");
        var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        c.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{file}\"";
        return Results.Bytes(bytes, "text/csv");
    }

    static (string Where, List<object?> Args) EventFilter(HttpContext c)
    {
        var w = new List<string> { "1=1" };
        var a = new List<object?>();
        if (Q.Lit(c, "station", Stations) is string st) { w.Add("station=?"); a.Add(st); }
        if (Q.Str(c, "job_id", id: true) is string j) { w.Add("job_id=?"); a.Add(j); }
        if (Q.Str(c, "event_type") is string t) { w.Add("event_type=?"); a.Add(t); }
        if (Q.Str(c, "exclude_event_type") is string xt) { w.Add("(event_type IS NULL OR event_type<>?)"); a.Add(xt); }   // e.g. leave out the chatty STAGE_UPDATE rows
        if (Q.Str(c, "device_id", id: true) is string dv) { w.Add("device_id=?"); a.Add(dv); }
        if (Q.Str(c, "result") is string r) { w.Add("result=?"); a.Add(r); }
        if (Q.Str(c, "stage") is string sg) { w.Add("stage=?"); a.Add(sg); }
        if (UtcParam(c, "from") is string f) { w.Add("COALESCE(occurred_at,received_at)>=?"); a.Add(f); }
        if (UtcParam(c, "to") is string to) { w.Add("COALESCE(occurred_at,received_at)<?"); a.Add(to); }
        return (string.Join(" AND ", w), a);
    }

    static (string Where, List<object?> Args) JobFilter(HttpContext c)
    {
        var w = new List<string> { "1=1" };
        var a = new List<object?>();
        if (Q.Lit(c, "station", Stations) is string st) { w.Add("station=?"); a.Add(st); }
        if (Q.Lit(c, "status", new[] { "RUNNING", "COMPLETED", "FAILED", "STOPPED", "ERROR" }) is string s) { w.Add("status=?"); a.Add(s); }
        if (Q.Str(c, "device_id", id: true) is string dv) { w.Add("device_id=?"); a.Add(dv); }
        if (Q.Bool(c, "problems_only", false)) w.Add("status IN ('FAILED','STOPPED','ERROR')");
        if (UtcParam(c, "from") is string f) { w.Add("COALESCE(started_at,updated_at)>=?"); a.Add(f); }
        if (UtcParam(c, "to") is string to) { w.Add("COALESCE(started_at,updated_at)<?"); a.Add(to); }
        return (string.Join(" AND ", w), a);
    }

    // ---------- routes ----------
    public static void Map(WebApplication app, Db db, Settings cfg)
    {
        void Get(string p, Func<HttpContext, IResult> h) => app.MapGet(p, (HttpContext c) => h(c));
        void Post(string p, Func<HttpContext, Task<IResult>> h) => app.MapPost(p, (Delegate)((HttpContext c) => h(c)));
        string Rv(HttpContext c, string name) => Convert.ToString(c.Request.RouteValues[name], CultureInfo.InvariantCulture)!;

        Post("/pc-events", async c =>
        {
            var e = Parse(await B.ReadAsync(c));
            var user = Core.User(c);
            var stored = db.Write(con => Store(con, e, user));
            if (!stored.Duplicate) WriteLogLine(cfg, e);
            return new JsonResult(201, stored.Row);
        });

        // Up to 100 events in one call (the PC sends what it saved on disk while the server was away).
        // Every item is stored on its own: one bad item never blocks the others.
        Post("/pc-events/batch", async c =>
        {
            var b = await B.ReadAsync(c);
            var arr = b.Arr("events", 1, 100);
            b.Finish();
            var user = Core.User(c);
            var results = new List<Row>();
            int stored = 0, dup = 0, failed = 0, i = 0;
            foreach (var item in arr!.Value.EnumerateArray())
            {
                var res = new Row { ["index"] = (long)i++ };
                try
                {
                    var e = Parse(B.FromElement(item));
                    var s = db.Write(con => Store(con, e, user));
                    res["event_id"] = e.EventId;
                    res["status"] = s.Duplicate ? "duplicate" : "stored";
                    if (s.Duplicate) dup++; else { stored++; WriteLogLine(cfg, e); }
                }
                catch (ApiEx ex) { failed++; res["status"] = "error"; res["http_status"] = (long)ex.Status; res["detail"] = ex.Detail; }
                catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19) { failed++; res["status"] = "error"; res["http_status"] = 409L; res["detail"] = "Duplicate ID or invalid data relationship"; }
                results.Add(res);
            }
            return new JsonResult(200, new Row { ["stored"] = (long)stored, ["duplicate"] = (long)dup, ["failed"] = (long)failed, ["results"] = results });
        });

        Get("/pc-events", c =>
        {
            var after = Q.Int(c, "after", 0, 0)!.Value;
            var limit = Q.Int(c, "limit", 200, 1, 1000)!.Value;
            var (where, args) = EventFilter(c);
            args.Insert(0, after);
            args.Add(limit);
            return new JsonResult(200, db.Read(con =>
            {
                var items = con.All($"SELECT * FROM qr_events WHERE sequence>? AND {where} ORDER BY sequence LIMIT ?", args.ToArray());
                foreach (var it in items) Decorate(it);
                return new Row { ["items"] = items, ["next_cursor"] = items.Count > 0 ? items[^1]["sequence"] : after };
            }));
        });

        Get("/work-jobs/stats", c =>
        {
            var station = Q.Lit(c, "station", Stations);
            var since = UtcParam(c, "since") ?? Q.Utc(new DateTimeOffset(DateTime.UtcNow.AddHours(9).Date.AddHours(-9), TimeSpan.Zero));   // start of today, Korea time
            return new JsonResult(200, db.Read(con =>
            {
                var list = new List<Row>();
                foreach (var st in Stations)
                {
                    if (station != null && station != st) continue;
                    // manual actions of the PC (button presses) are listed but not counted
                    var r = con.One(@"SELECT COUNT(*) AS total,
                        SUM(status='RUNNING') AS running, SUM(status='COMPLETED') AS completed, SUM(status='FAILED') AS failed,
                        SUM(status='STOPPED') AS stopped, SUM(status='ERROR') AS error,
                        AVG(CASE WHEN status='COMPLETED' THEN duration_ms END) AS avg_duration_ms,
                        SUM(COALESCE(retry_count,0)>0) AS retry_jobs
                        FROM work_jobs WHERE station=? AND COALESCE(started_at,updated_at)>=? AND COALESCE(mode,'')<>'MANUAL'", st, since)!;
                    long manual = con.Count("SELECT COUNT(*) FROM work_jobs WHERE station=? AND COALESCE(started_at,updated_at)>=? AND mode='MANUAL'", st, since);
                    long L(string k) => r[k] == null ? 0 : Convert.ToInt64(r[k]);
                    long total = L("total"), done = L("completed") + L("failed") + L("stopped") + L("error");
                    list.Add(new Row
                    {
                        ["station"] = st, ["total"] = total, ["running"] = L("running"), ["completed"] = L("completed"), ["failed"] = L("failed"),
                        ["stopped"] = L("stopped"), ["error"] = L("error"),
                        ["success_rate"] = done > 0 ? (double)L("completed") / done : null,
                        ["avg_duration_ms"] = r["avg_duration_ms"] == null ? null : (long)Math.Round(Convert.ToDouble(r["avg_duration_ms"], CultureInfo.InvariantCulture)),
                        ["retry_jobs"] = L("retry_jobs"), ["retry_rate"] = total > 0 ? (double)L("retry_jobs") / total : null, ["manual_jobs"] = manual,
                    });
                }
                return new Row { ["since_utc"] = since, ["stations"] = list, ["retention_hours"] = cfg.WorklogRetentionHours };
            }));
        });

        Get("/work-jobs", c =>
        {
            var limit = Q.Int(c, "limit", 100, 1, 500)!.Value;
            var offset = Q.Int(c, "offset", 0, 0)!.Value;
            var (where, args) = JobFilter(c);
            args.Add(limit); args.Add(offset);
            return new JsonResult(200, db.Read(con => con.All(
                $"SELECT *, (status='RUNNING' AND updated_at < datetime('now','-10 minutes')) AS stale FROM work_jobs WHERE {where} ORDER BY COALESCE(started_at,updated_at) DESC, job_id LIMIT ? OFFSET ?", args.ToArray())));
        });

        Get("/work-jobs/{job_id}", c =>
        {
            var id = Rv(c, "job_id");
            return new JsonResult(200, db.Read(con =>
            {
                var job = con.One("SELECT *, (status='RUNNING' AND updated_at < datetime('now','-10 minutes')) AS stale FROM work_jobs WHERE job_id=?", id);
                if (job == null) throw new ApiEx(404, "work_jobs: not found");
                var events = con.All("SELECT * FROM qr_events WHERE job_id=? ORDER BY job_seq, sequence", id);
                foreach (var ev in events) Decorate(ev);
                var seqs = events.Where(x => x["job_seq"] != null).Select(x => Convert.ToInt64(x["job_seq"])).ToHashSet();
                var missing = new List<long>();
                if (seqs.Count > 0) for (long s = 1; s <= seqs.Max(); s++) if (!seqs.Contains(s)) missing.Add(s);
                job["events"] = events;
                job["missing_seq"] = missing;
                return job;
            }));
        });

        Get("/reports/pc-events.csv", c =>
        {
            var (where, args) = EventFilter(c);
            var rows = db.Read(con => con.All($"SELECT * FROM qr_events WHERE {where} ORDER BY sequence LIMIT 100000", args.ToArray()));
            return Csv(c, "pc_events.csv", new[] { "sequence", "event_id", "device_id", "station", "job_id", "job_seq", "stage", "event_type", "result", "message", "occurred_at", "received_at", "source", "product_id", "qr_number", "detail_json" }, rows);
        });

        Get("/reports/work-jobs.csv", c =>
        {
            var (where, args) = JobFilter(c);
            var rows = db.Read(con => con.All($"SELECT * FROM work_jobs WHERE {where} ORDER BY COALESCE(started_at,updated_at) LIMIT 100000", args.ToArray()));
            return Csv(c, "work_jobs.csv", new[] { "job_id", "station", "device_id", "session_id", "seq_no", "mode", "status", "final_result", "abort_cause", "failure_reason", "started_at", "finished_at", "duration_ms", "pallet_id", "slot_number", "pick_attempts", "retry_count", "last_phase", "place_confirmed", "product_id", "error_id", "event_count", "warning", "source" }, rows);
        });
    }
}
