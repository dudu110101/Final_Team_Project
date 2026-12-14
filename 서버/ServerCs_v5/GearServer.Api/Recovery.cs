// Device connection state for the "통합 자동 연결 복구 시스템 설계안" (v4 copy only).
// The server does NOT connect to devices or restart anything. It keeps the state that the worker PC / Connection Manager reports,
// detects missing heartbeats, keeps a recovery history and blocks new commands to a device that is not ready.
//
// States (design page 3): Connected, Disconnected, Reconnecting, Verifying, Ready, Faulted.
//   connection_status (old column, ONLINE/OFFLINE/UNKNOWN) is derived: Connected/Verifying/Ready -> ONLINE, others -> OFFLINE.
//   Communication coming back never means "ready": a device only becomes Ready from Verifying with verification_result PASSED.
using System.Globalization;

namespace GearServer;

using Row = Dictionary<string, object?>;

public static class Recovery
{
    public static readonly string[] States = { "Connected", "Disconnected", "Reconnecting", "Verifying", "Ready", "Faulted" };

    // allowed moves; "" is the state of a device that never reported one
    static readonly Dictionary<string, string[]> Next = new()
    {
        [""] = new[] { "Connected", "Disconnected" },
        ["Connected"] = new[] { "Disconnected" },
        ["Disconnected"] = new[] { "Reconnecting", "Verifying", "Faulted" },
        ["Reconnecting"] = new[] { "Disconnected", "Verifying", "Faulted" },
        ["Verifying"] = new[] { "Ready", "Disconnected", "Faulted" },
        ["Ready"] = new[] { "Connected", "Disconnected" },
        ["Faulted"] = new[] { "Reconnecting", "Disconnected" },
    };

    /// <summary>States in which new commands to the device are refused.</summary>
    public static bool BlocksCommands(string? state) => state is "Disconnected" or "Reconnecting" or "Verifying" or "Faulted";

    static bool Online(string state) => state is "Connected" or "Verifying" or "Ready";

    // Applies one state change inside the caller's write transaction. Returns the device row.
    public static Row Transition(Conn con, string deviceId, string newState, long? retry, string? cause, string? verification,
        string? message, Row? actor, bool touchSeen = true)
    {
        var dev = Core.Require(con, "devices", "device_id", deviceId);
        var old = (string?)dev["recovery_state"] ?? "";
        var current = Convert.ToInt64(dev["retry_count"] ?? 0L, CultureInfo.InvariantCulture);
        var now = Sec.UtcNow();

        if (old == newState)
        {
            // Resending the same report is harmless; only Reconnecting carries a changing retry counter.
            if (newState == "Reconnecting" && retry.HasValue && retry.Value != current)
            {
                con.Exec("UPDATE devices SET retry_count=?,last_seen_at=? WHERE device_id=?", retry.Value, now, deviceId);
                con.Exec("INSERT INTO device_recovery_events(device_id,previous_state,state,cause,retry_count,message) VALUES (?,?,?,?,?,?)",
                    deviceId, old, newState, cause, retry.Value, message);
                return Core.Require(con, "devices", "device_id", deviceId);
            }
            return dev;
        }
        if (!Next.TryGetValue(old, out var allowed) || !allowed.Contains(newState))
            throw new ApiEx(409, $"Invalid recovery transition {(old == "" ? "(none)" : old)} -> {newState}");
        if (newState == "Ready" && verification != "PASSED")
            throw new ApiEx(422, "Ready requires verification_result PASSED (state, task and safety re-check done)");
        if (newState == "Faulted" && string.IsNullOrEmpty(cause))
            throw new ApiEx(422, "Faulted requires a cause");

        var outage = (string?)dev["outage_started_at"];
        long? duration = null;
        bool recovered = newState is "Connected" or "Ready";
        bool newOutage = newState == "Disconnected" && (old is "" or "Connected" or "Ready");
        if (newState == "Disconnected" && outage == null) outage = now;
        if (recovered)
        {
            if (outage != null && DateTime.TryParseExact(outage, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var started))
                duration = Math.Max(0, (long)(DateTime.UtcNow - started).TotalSeconds);
            outage = null;
        }

        long retryNew = recovered ? 0 : retry ?? (newOutage ? 0 : current);
        string? lastError = recovered ? null : cause ?? (string?)dev["last_error"];
        string? seen = touchSeen ? now : (string?)dev["last_seen_at"];

        con.Exec("UPDATE devices SET recovery_state=?,connection_status=?,retry_count=?,last_error=?,outage_started_at=?,last_seen_at=? WHERE device_id=?",
            newState, Online(newState) ? "ONLINE" : "OFFLINE", retryNew, lastError, outage, seen, deviceId);
        con.Exec(@"INSERT INTO device_recovery_events(device_id,previous_state,state,cause,retry_count,verification_result,message,duration_seconds)
            VALUES (?,?,?,?,?,?,?,?)", deviceId, old == "" ? null : old, newState, cause, retryNew, verification, message, duration);

        // alerts for the phone app (error_logs): one open alert per problem, closed when the device is back
        if (newOutage)
            con.Exec("INSERT INTO error_logs(error_id,device_id,error_code,severity,description) VALUES (?,?,?,?,?)",
                "ERR-" + Guid.NewGuid().ToString("N"), deviceId, "DEVICE_DISCONNECTED", "WARNING", "Connection lost" + (cause != null ? ": " + cause : ""));
        if (newState == "Faulted")
            con.Exec("INSERT INTO error_logs(error_id,device_id,error_code,severity,description) VALUES (?,?,?,?,?)",
                "ERR-" + Guid.NewGuid().ToString("N"), deviceId, "DEVICE_FAULTED", "CRITICAL", "Automatic recovery failed: " + cause);
        if (recovered)
            con.Exec("UPDATE error_logs SET resolved_at=?,resolution=? WHERE device_id=? AND error_code IN ('DEVICE_DISCONNECTED','DEVICE_FAULTED') AND resolved_at IS NULL",
                now, "Recovered (" + newState + ")", deviceId);

        Sec.RecordEvent(con, "DEVICE_RECOVERY", deviceId, actor, new Row { ["previous"] = old == "" ? null : old, ["state"] = newState, ["cause"] = cause });
        return Core.Require(con, "devices", "device_id", deviceId);
    }

    // v5: validates a small known object ('b' bool, 's' string up to 60 chars, 'i' integer) and returns it as JSON with the server time added.
    static string ObjectJson(System.Text.Json.JsonElement el, string field, Dictionary<string, char> allowed, bool addReportedAt)
    {
        var errs = new List<object>();
        var map = new Dictionary<string, object?>();
        foreach (var p in el.EnumerateObject())
        {
            var loc = new object[] { "body", field, p.Name };
            if (!allowed.TryGetValue(p.Name, out var kind)) { errs.Add(B.Err("extra_forbidden", loc, "Extra inputs are not permitted", p.Value)); continue; }
            var v = p.Value;
            switch (kind)
            {
                case 'b':
                    if (v.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False) map[p.Name] = v.GetBoolean();
                    else errs.Add(B.Err("bool_type", loc, "Input should be a valid boolean", v));
                    break;
                case 's':
                    if (v.ValueKind == System.Text.Json.JsonValueKind.String && v.GetString()!.Length is > 0 and <= 100) map[p.Name] = v.GetString();
                    else errs.Add(B.Err("string_type", loc, "Input should be a string of 1 to 100 characters", v));
                    break;
                default:
                    if (v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 && n <= 1000000) map[p.Name] = n;
                    else errs.Add(B.Err("int_type", loc, "Input should be an integer from 0 to 1000000", v));
                    break;
            }
        }
        if (errs.Count > 0) throw new ApiEx(422, errs);
        if (addReportedAt) map["reported_at"] = Sec.UtcNow();
        return PyJson.Dumps(map, sortKeys: true);
    }

    public static void Map(WebApplication app, Db db, Settings cfg)
    {
        void Get(string p, Func<HttpContext, IResult> h) => app.MapGet(p, (HttpContext c) => h(c));
        void Post(string p, Func<HttpContext, Task<IResult>> h) => app.MapPost(p, (Delegate)((HttpContext c) => h(c)));
        void Patch(string p, Func<HttpContext, Task<IResult>> h) => app.MapMethods(p, new[] { "PATCH" }, (Delegate)((HttpContext c) => h(c)));
        string Rv(HttpContext c, string name) => Convert.ToString(c.Request.RouteValues[name], CultureInfo.InvariantCulture)!;

        // The device (or the PC that manages it) calls this every few seconds. First call switches heartbeat watching on for the device.
        Post("/devices/{device_id}/heartbeat", async c =>
        {
            var deviceId = Rv(c, "device_id");
            string? op = null;
            string? detailJson = null, linkJson = null;   // v5: status details (CAM1 supply) and connect-time info
            if (c.Request.ContentLength is > 0 || c.Request.Headers.ContainsKey("Transfer-Encoding"))
            {
                var b = await B.ReadAsync(c);
                op = b.Str("operating_status", required: false, min: 1, max: 50, nullable: true);
                var detail = b.Obj("detail");
                var link = b.Obj("link_info");
                b.Finish();
                if (detail != null) detailJson = ObjectJson(detail.Value, "detail", new Dictionary<string, char>
                    { ["pi_connected"] = 'b', ["arduino_responding"] = 'b', ["camera_live"] = 'b', ["motor_mode"] = 's', ["cylinder_state"] = 's', ["inlet_detected"] = 'b' }, addReportedAt: true);
                if (link != null) linkJson = ObjectJson(link.Value, "link_info", new Dictionary<string, char>
                    { ["pi_host"] = 's', ["control_port"] = 'i', ["video_port"] = 'i', ["protocol_version"] = 'i', ["app_version"] = 's' }, addReportedAt: true);
            }
            var user = Core.User(c);
            return new JsonResult(200, db.Write(con =>
            {
                var dev = Core.Require(con, "devices", "device_id", deviceId);
                var state = (string?)dev["recovery_state"];
                con.Exec("UPDATE devices SET heartbeat_enabled=1,last_seen_at=? WHERE device_id=?", Sec.UtcNow(), deviceId);
                if (op != null) con.Exec("UPDATE devices SET operating_status=? WHERE device_id=?", op, deviceId);
                if (detailJson != null) con.Exec("UPDATE devices SET status_detail_json=? WHERE device_id=?", detailJson, deviceId);
                if (linkJson != null) con.Exec("UPDATE devices SET link_info_json=? WHERE device_id=?", linkJson, deviceId);
                if (state == null)
                    return Transition(con, deviceId, "Connected", null, null, null, "first heartbeat", user);
                if (state is "Disconnected" or "Reconnecting")
                    // talking again, but not trusted yet: the Connection Manager has to verify and report Ready
                    return Transition(con, deviceId, "Verifying", null, null, null, "heartbeat received again", user);
                if (state is "Connected" or "Ready")
                    con.Exec("UPDATE devices SET connection_status='ONLINE' WHERE device_id=?", deviceId);
                return Core.Require(con, "devices", "device_id", deviceId);
            }));
        });

        // Connection Manager reports where it is in the recovery process.
        Patch("/devices/{device_id}/recovery", async c =>
        {
            var deviceId = Rv(c, "device_id");
            var b = await B.ReadAsync(c);
            var state = b.Lit("state", States);
            var retry = b.Int("retry_count", required: false, min: 0, max: 100000);
            var cause = b.Str("cause", required: false, min: 1, max: 500, nullable: true);
            var verification = b.Lit("verification_result", new[] { "PASSED", "FAILED" }, required: false);
            var message = b.Str("message", required: false, min: 1, max: 1000, nullable: true);
            b.Finish();
            var user = Core.User(c);
            return new JsonResult(200, db.Write(con => Transition(con, deviceId, state!, retry, cause, verification, message, user)));
        });

        Get("/devices/{device_id}/recovery-events", c =>
        {
            var deviceId = Rv(c, "device_id");
            var limit = Q.Int(c, "limit", 100, 1, 500)!.Value;
            return new JsonResult(200, db.Read(con =>
            {
                Core.Require(con, "devices", "device_id", deviceId);
                return con.All("SELECT * FROM device_recovery_events WHERE device_id=? ORDER BY recovery_event_id DESC LIMIT ?", deviceId, limit);
            }));
        });
    }

    // Marks devices whose heartbeat stopped as Disconnected. Only devices that ever sent a heartbeat are watched.
    public static async Task Monitor(Db db, Settings cfg, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, cfg.HeartbeatCheckSeconds)), ct);
                var limit = DateTime.UtcNow.AddSeconds(-cfg.HeartbeatTimeoutSeconds);
                var stale = db.Read(con => con.All(@"SELECT device_id,last_seen_at FROM devices WHERE heartbeat_enabled=1 AND last_seen_at IS NOT NULL
                        AND recovery_state IN ('Connected','Ready','Verifying')"))
                    .Where(r => DateTime.TryParseExact((string)r["last_seen_at"]!, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var seen) && seen < limit)
                    .Select(r => (string)r["device_id"]!).ToList();
                if (stale.Count == 0) continue;
                db.Write(con =>
                {
                    foreach (var id in stale)
                    {
                        var dev = con.One("SELECT recovery_state,last_seen_at FROM devices WHERE device_id=?", id);
                        if (dev == null || (string?)dev["recovery_state"] is not ("Connected" or "Ready" or "Verifying")) continue;
                        Transition(con, id, "Disconnected", null, "HEARTBEAT_TIMEOUT", null,
                            $"No heartbeat for more than {cfg.HeartbeatTimeoutSeconds} s (last: {dev["last_seen_at"]} UTC)", null, touchSeen: false);
                    }
                    return 0;
                });
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { Console.Error.WriteLine("heartbeat monitor: " + e.Message); }
        }
    }
}
