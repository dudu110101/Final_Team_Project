// Port of Server/central.py: login and users, server events + WebSocket, PC events, command history, pallets,
// transport jobs, reject records, defect location, reports and backups. No motion commands are sent anywhere.
using System.Globalization;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace GearServer;

using Row = Dictionary<string, object?>;

public static class Central
{
    static Row? User(HttpContext c) => Core.User(c);

    // central.py row(): 404 text "<table>: not found"
    static Row RowOr404(Conn con, string table, string key, object? value)
    {
        var r = con.One($"SELECT * FROM {table} WHERE {key}=?", value);
        if (r == null) throw new ApiEx(404, $"{table}: not found");
        return r;
    }

    static List<Row> Rows(Conn con, string table) => con.All($"SELECT * FROM {table} ORDER BY rowid DESC LIMIT 200");

    static bool AdminPath(string path, string method) =>
        path.StartsWith("/users", StringComparison.Ordinal) || path.StartsWith("/backups", StringComparison.Ordinal) || path.StartsWith("/server/network", StringComparison.Ordinal)
        || (method == "POST" && (path == "/inspection-rules" || path == "/devices" || path == "/pallets"
            || (path.StartsWith("/devices/", StringComparison.Ordinal) && path.EndsWith("/credential", StringComparison.Ordinal))));

    // /auth/fingerprint is public like /auth/login: the sensor PC has no session yet, it proves itself with the device secret.
    static readonly string[] PublicPaths = { "/", "/health", "/docs", "/openapi.json", "/redoc", "/docs/oauth2-redirect", "/auth/login", "/auth/fingerprint" };

    // Failed fingerprint logins per device: 5 failures lock that device for 60 seconds.
    static readonly Dictionary<string, (int Fails, DateTime Since)> FingerprintFails = new();
    static readonly object FingerprintLock = new();

    // Bearer-token check (runs before every request, like the Python "identity" middleware).
    public static async Task Identity(HttpContext c, Func<Task> next, Db db, Settings cfg)
    {
        if (c.WebSockets.IsWebSocketRequest) { await next(); return; }   // the socket authenticates in its first message
        var path = c.Request.Path.Value ?? "/";
        bool isPublic = PublicPaths.Contains(path) || path == "/admin" || path.StartsWith("/admin/", StringComparison.Ordinal);
        Row? user = null;
        if (cfg.RequireAuth && !isPublic)
        {
            string authorization = c.Request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("bearer ", StringComparison.OrdinalIgnoreCase))
                throw new ApiEx(401, "Login required", new() { ["WWW-Authenticate"] = "Bearer" });
            try { user = db.Read(con => Sec.Authenticate(con, authorization[7..])); }
            catch (SqliteException) { throw new ApiEx(503, "Database unavailable"); }
            if (user == null) throw new ApiEx(401, "Session expired or invalid");
            if (AdminPath(path, c.Request.Method) && (string?)user["role"] != "ADMIN") throw new ApiEx(403, "Administrator required");
        }
        c.Items["user"] = user;
        await next();
    }

    static Row Events(Db db, long after, long limit)
    {
        var items = db.Read(con => con.All("SELECT * FROM server_events WHERE sequence>? ORDER BY sequence LIMIT ?", after, limit));
        foreach (var item in items)
        {
            var json = (string)item["payload_json"]!;
            item.Remove("payload_json");
            using var doc = JsonDocument.Parse(json);
            item["payload"] = doc.RootElement.Clone();
        }
        return new Row { ["items"] = items, ["next_cursor"] = items.Count > 0 ? items[^1]["sequence"] : after };
    }

    static async Task NotificationSocket(HttpContext c, Db db, Settings cfg)
    {
        using var ws = await c.WebSockets.AcceptWebSocketAsync();
        var ct = c.RequestAborted;
        try
        {
            var buffer = new byte[16384];
            using var hello = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, hello.Token);
            var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, linked.Token);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);
            using var doc = JsonDocument.Parse(ms.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            long cursor = 0;
            if (root.TryGetProperty("after", out var a))
            {
                if (a.ValueKind != JsonValueKind.Number || !a.TryGetInt64(out cursor) || cursor < 0) return;
            }
            string? bearer = root.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            bool Check() => db.Read(con => bearer != null ? Sec.Authenticate(con, bearer) : null) != null;
            if (cfg.RequireAuth && !Check())
            {
                await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Login required", CancellationToken.None); return;
            }
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                if (cfg.RequireAuth && !Check())
                {
                    await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Session expired", CancellationToken.None); return;
                }
                var batch = Events(db, cursor, 200);
                var msg = new Row { ["type"] = "events" };
                foreach (var kv in batch) msg[kv.Key] = kv.Value;
                using var send = CancellationTokenSource.CreateLinkedTokenSource(ct);
                send.CancelAfter(TimeSpan.FromSeconds(5));
                await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(msg, JsonResult.Options), WebSocketMessageType.Text, true, send.Token);
                cursor = Convert.ToInt64(batch["next_cursor"]);
                await Task.Delay(1000, ct);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or JsonException or InvalidOperationException or ObjectDisposedException)
        {
            // client left, timed out or sent bad data: just end the connection
        }
    }

    public static void Map(WebApplication app, Db db, Settings cfg)
    {
        void Get(string p, Func<HttpContext, IResult> h) => app.MapGet(p, (HttpContext c) => h(c));
        void Post(string p, Func<HttpContext, Task<IResult>> h) => app.MapPost(p, (Delegate)((HttpContext c) => h(c)));
        void Put(string p, Func<HttpContext, Task<IResult>> h) => app.MapPut(p, (Delegate)((HttpContext c) => h(c)));
        void Patch(string p, Func<HttpContext, Task<IResult>> h) => app.MapMethods(p, new[] { "PATCH" }, (Delegate)((HttpContext c) => h(c)));
        string Rv(HttpContext c, string name) => Convert.ToString(c.Request.RouteValues[name], System.Globalization.CultureInfo.InvariantCulture)!;
        bool Eq(object? a, object? b)
        {
            if (a == null || b == null) return a == null && b == null;
            if (a is long || b is long) return Convert.ToInt64(a) == Convert.ToInt64(b);
            return a.Equals(b);
        }

        // ---------- auth and users ----------
        Post("/auth/login", async c =>
        {
            var b = await B.ReadAsync(c, strip: false);
            var username = b.Str("username", min: 1, max: 80);
            var password = b.Str("password", min: 1, max: 128);
            b.Finish();
            return new JsonResult(200, db.Write(con =>
            {
                var user = con.One("SELECT * FROM users WHERE username=? AND is_active=1", username);
                // Always run the password KDF, even for an unknown account.
                var encoded = user != null ? (string)user["password_hash"]! : "pbkdf2_sha256$600000$00000000000000000000000000000000$" + new string('0', 64);
                if (!Sec.VerifyPassword(password!, encoded) || user == null) throw new ApiEx(401, "Invalid credentials");
                var session = Sec.IssueSession(con, (string)user["user_id"]!);
                Sec.RecordEvent(con, "LOGIN", (string)user["user_id"]!, null);
                var result = new Row(session) { ["user_id"] = user["user_id"], ["role"] = user["role"] };
                return result;
            }));
        });

        Get("/auth/me", c => new JsonResult(200, (object?)User(c) ?? new Row { ["user_id"] = null, ["role"] = "DEVELOPMENT" }));

        Post("/auth/logout", async c =>
        {
            var authorization = c.Request.Headers.Authorization.ToString();
            var token = authorization.Length >= 7 ? authorization[7..] : "";
            await Task.CompletedTask;
            return new JsonResult(200, db.Write(con =>
            {
                con.Exec("DELETE FROM auth_sessions WHERE token_hash=?", Sec.TokenHash(token));
                return new Row { ["logged_out"] = true };
            }));
        });

        Post("/users", async c =>
        {
            var b = await B.ReadAsync(c, strip: false);
            var userId = b.Str("user_id", id: true);
            var username = b.Str("username", min: 1, max: 80);
            var password = b.Str("password", min: 10, max: 128);
            var role = b.Lit("role", new[] { "ADMIN", "OPERATOR" }, required: false, def: "OPERATOR");
            b.Finish();
            var encoded = Sec.HashPassword(password!);
            var actor = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                con.Exec("INSERT INTO users(user_id,username,password_hash,role) VALUES (?,?,?,?)", userId, username, encoded, role);
                Sec.RecordEvent(con, "USER_CREATED", userId!, actor, new Row { ["role"] = role });
                return new Row { ["user_id"] = userId, ["username"] = username, ["role"] = role };
            }));
        });

        Get("/server/network", c =>
        {
            int port = c.Connection.LocalPort > 0 ? c.Connection.LocalPort : 8000;
            return new JsonResult(200, NetInfo.Describe(port, cfg.AdvertisedUrl));
        });

        Get("/users", c => new JsonResult(200, db.Read(con => con.All("SELECT user_id,username,role,is_active,created_at FROM users ORDER BY username"))));

        Patch("/users/{user_id}/active", async c =>
        {
            var userId = Rv(c, "user_id");
            var b = await B.ReadAsync(c);
            var active = b.Bool("is_active");
            b.Finish();
            var actor = User(c);
            return new JsonResult(200, db.Write(con =>
            {
                var current = RowOr404(con, "users", "user_id", userId);
                if (active == false && (string?)current["role"] == "ADMIN" && Convert.ToInt64(current["is_active"]) != 0)
                {
                    if (con.Count("SELECT count(*) FROM users WHERE role='ADMIN' AND is_active=1") <= 1)
                        throw new ApiEx(409, "Cannot deactivate the last administrator");
                }
                con.Exec("UPDATE users SET is_active=? WHERE user_id=?", active, userId);
                con.Exec("DELETE FROM auth_sessions WHERE user_id=?", userId);
                Sec.RecordEvent(con, "USER_ACTIVE_CHANGED", userId, actor, new Row { ["is_active"] = active });
                return new Row { ["user_id"] = userId, ["is_active"] = active };
            }));
        });

        // ---------- fingerprint login (C# server only) ----------
        // The sensor stores the finger in a numbered slot. The server only keeps "user <-> (sensor device, slot number)".
        // No fingerprint data is stored here.
        void Delete(string p, Func<HttpContext, Task<IResult>> h) => app.MapDelete(p, (Delegate)((HttpContext c) => h(c)));

        // Schema v4: links live in the fingerprints table (UNIQUE(sensor_id, sensor_slot_id)); history is kept as status REVOKED.
        // The API still allows ONE active finger per user, so the worker PC tool and the admin calls work unchanged.
        Row? ActiveFingerprint(Conn con, string userId) =>
            con.One("SELECT sensor_id AS d,sensor_slot_id AS r FROM fingerprints WHERE user_id=? AND status='ACTIVE' ORDER BY fingerprint_id DESC LIMIT 1", userId);

        // Links (device, slot) to the user. Returns the older active link of that user when it was replaced by a different slot.
        (string Device, long Slot)? LinkFingerprint(Conn con, string userId, string deviceId, long slot)
        {
            var other = con.One("SELECT user_id FROM fingerprints WHERE sensor_id=? AND sensor_slot_id=? AND status='ACTIVE' AND user_id<>?", deviceId, slot, userId);
            if (other != null) throw new ApiEx(409, "This fingerprint number is already assigned to another user");
            var old = ActiveFingerprint(con, userId);
            (string, long)? replaced = null;
            if (old != null && !((string)old["d"]! == deviceId && Convert.ToInt64(old["r"], CultureInfo.InvariantCulture) == slot))
                replaced = ((string)old["d"]!, Convert.ToInt64(old["r"], CultureInfo.InvariantCulture));
            con.Exec("UPDATE fingerprints SET status='REVOKED',revoked_at=? WHERE user_id=? AND status='ACTIVE' AND NOT (sensor_id=? AND sensor_slot_id=?)",
                Sec.UtcNow(), userId, deviceId, slot);
            var existing = con.One("SELECT fingerprint_id,status FROM fingerprints WHERE sensor_id=? AND sensor_slot_id=?", deviceId, slot);
            if (existing == null)
                con.Exec("INSERT INTO fingerprints(user_id,sensor_id,sensor_slot_id,registered_at) VALUES (?,?,?,?)", userId, deviceId, slot, Sec.UtcNow());
            else if ((string?)existing["status"] != "ACTIVE")   // a revoked number can be given out again
                con.Exec("UPDATE fingerprints SET user_id=?,status='ACTIVE',registered_at=?,revoked_at=NULL WHERE fingerprint_id=?", userId, Sec.UtcNow(), existing["fingerprint_id"]);
            return replaced;
        }

        Put("/users/{user_id}/fingerprint", async c =>
        {
            var userId = Rv(c, "user_id");
            var b = await B.ReadAsync(c);
            var deviceId = b.Str("device_id", id: true);
            var slotValue = b.Int("registration_id", min: 1, max: 1000);
            b.Finish();
            var slot = slotValue!.Value;
            var actor = User(c);
            return new JsonResult(200, db.Write(con =>
            {
                var user = RowOr404(con, "users", "user_id", userId);
                if (Convert.ToInt64(user["is_active"]) == 0) throw new ApiEx(409, "User is not active");
                RowOr404(con, "devices", "device_id", deviceId!);
                LinkFingerprint(con, userId, deviceId!, slot);
                Sec.RecordEvent(con, "FINGERPRINT_LINKED", userId, actor, new Row { ["device_id"] = deviceId, ["registration_id"] = slot });
                return new Row { ["user_id"] = userId, ["fingerprint_device_id"] = deviceId, ["fingerprint_registration_id"] = slot };
            }));
        });

        Delete("/users/{user_id}/fingerprint", async c =>
        {
            var userId = Rv(c, "user_id");
            var actor = User(c);
            await Task.CompletedTask;
            return new JsonResult(200, db.Write(con =>
            {
                RowOr404(con, "users", "user_id", userId);
                con.Exec("UPDATE fingerprints SET status='REVOKED',revoked_at=? WHERE user_id=? AND status='ACTIVE'", Sec.UtcNow(), userId);
                con.Exec("DELETE FROM auth_sessions WHERE user_id=?", userId);
                Sec.RecordEvent(con, "FINGERPRINT_UNLINKED", userId, actor);
                return new Row { ["user_id"] = userId, ["fingerprint_device_id"] = null, ["fingerprint_registration_id"] = null };
            }));
        });

        // Issue (or replace) the secret the sensor PC uses for /auth/fingerprint. It is shown once and stored only as a hash.
        Post("/devices/{device_id}/credential", async c =>
        {
            var deviceId = Rv(c, "device_id");
            var actor = User(c);
            await Task.CompletedTask;
            return new JsonResult(201, db.Write(con =>
            {
                RowOr404(con, "devices", "device_id", deviceId);
                var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                con.Exec("INSERT INTO device_credentials(device_id,secret_hash) VALUES (?,?) ON CONFLICT(device_id) DO UPDATE SET secret_hash=excluded.secret_hash,created_at=CURRENT_TIMESTAMP",
                    deviceId, Sec.TokenHash(secret));
                Sec.RecordEvent(con, "DEVICE_CREDENTIAL_ISSUED", deviceId, actor);
                return new Row { ["device_id"] = deviceId, ["device_secret"] = secret, ["note"] = "Shown only once. Store it on the sensor PC." };
            }));
        });

        // The sensor matched slot N; the PC sends (device id, device secret, N). Line administrators (ADMIN) and
        // workers (OPERATOR) may log in this way; the finger is enrolled in the server manager (PUT /users/{id}/fingerprint).
        Post("/auth/fingerprint", async c =>
        {
            var b = await B.ReadAsync(c, strip: false);
            var deviceId = b.Str("device_id", id: true);
            var secret = b.Str("device_secret", min: 1, max: 200);
            var slotValue = b.Int("registration_id", min: 1, max: 1000);
            b.Finish();
            var slot = slotValue!.Value;
            lock (FingerprintLock)
            {
                if (FingerprintFails.TryGetValue(deviceId!, out var f) && f.Fails >= 5)
                {
                    if (DateTime.UtcNow - f.Since < TimeSpan.FromSeconds(60))
                        throw new ApiEx(429, "Too many failed attempts; retry later", new() { ["Retry-After"] = "60" });
                    FingerprintFails.Remove(deviceId!);
                }
            }
            var result = db.Write(con =>
            {
                var cred = con.One("SELECT secret_hash FROM device_credentials WHERE device_id=?", deviceId);
                var expected = Encoding.ASCII.GetBytes(cred != null ? (string)cred["secret_hash"]! : new string('0', 64));
                var given = Encoding.ASCII.GetBytes(Sec.TokenHash(secret!));
                bool secretOk = CryptographicOperations.FixedTimeEquals(expected, given) && cred != null;
                var user = secretOk ? con.One("SELECT u.* FROM fingerprints f JOIN users u ON u.user_id=f.user_id WHERE f.sensor_id=? AND f.sensor_slot_id=? AND f.status='ACTIVE' AND u.is_active=1 AND u.role IN ('ADMIN','OPERATOR')",
                    deviceId, slot) : null;
                if (user == null)
                {
                    Sec.RecordEvent(con, "FINGERPRINT_LOGIN_FAILED", deviceId!, null, new Row { ["registration_id"] = slot, ["device_secret_ok"] = secretOk });
                    return null;
                }
                var session = Sec.IssueSession(con, (string)user["user_id"]!);
                Sec.RecordEvent(con, "FINGERPRINT_LOGIN", (string)user["user_id"]!, null, new Row { ["device_id"] = deviceId });
                return new Row(session) { ["user_id"] = user["user_id"], ["role"] = user["role"] };
            });
            lock (FingerprintLock)
            {
                if (result == null)
                {
                    FingerprintFails.TryGetValue(deviceId!, out var f);
                    FingerprintFails[deviceId!] = (f.Fails + 1, f.Fails == 0 ? DateTime.UtcNow : f.Since);
                }
                else FingerprintFails.Remove(deviceId!);
            }
            if (result == null) throw new ApiEx(401, "Invalid credentials");
            return new JsonResult(200, result);
        });

        // ---------- fingerprint self-enrolment on the worker PC (C# server only) ----------
        // First login is by ID + password. While logged in, the worker PC asks for a free slot, stores the finger in the sensor
        // under that number, then links it to the logged-in account. From then on the finger alone logs in (/auth/fingerprint).
        // Both calls also need the sensor device's secret, so only the registered sensor PC can link a finger.
        bool DeviceSecretOk(Conn con, string deviceId, string secret)
        {
            var cred = con.One("SELECT secret_hash FROM device_credentials WHERE device_id=?", deviceId);
            var expected = Encoding.ASCII.GetBytes(cred != null ? (string)cred["secret_hash"]! : new string('0', 64));
            var given = Encoding.ASCII.GetBytes(Sec.TokenHash(secret));
            return CryptographicOperations.FixedTimeEquals(expected, given) && cred != null;
        }

        Row OperatorOnly(HttpContext c)
        {
            var u = User(c);
            if (u == null) throw new ApiEx(401, "Login required");
            if ((string?)u["role"] != "OPERATOR") throw new ApiEx(403, "Fingerprint login is only for operator accounts");
            return u;
        }

        // Next free slot number on this sensor, plus the caller's current link (so the PC can show "re-register").
        Post("/auth/me/fingerprint/slot", async c =>
        {
            var me = OperatorOnly(c);
            var b = await B.ReadAsync(c, strip: false);
            var deviceId = b.Str("device_id", id: true);
            var secret = b.Str("device_secret", min: 1, max: 200);
            // start_from: the PC asks again with a higher number when the sensor says that slot already holds an unknown finger
            var startValue = b.Int("start_from", required: false, min: 1, max: 1000);
            b.Finish();
            return new JsonResult(200, db.Read(con =>
            {
                if (!DeviceSecretOk(con, deviceId!, secret!)) throw new ApiEx(401, "Invalid credentials");
                var used = new HashSet<long>(con.All("SELECT sensor_slot_id AS r FROM fingerprints WHERE sensor_id=? AND status='ACTIVE'", deviceId)
                    .Select(r => Convert.ToInt64(r["r"], CultureInfo.InvariantCulture)));
                long next = startValue ?? 1;
                while (used.Contains(next)) next++;
                var mine = ActiveFingerprint(con, (string)me["user_id"]!);
                bool linked = mine != null;
                return new Row
                {
                    ["registration_id"] = next,
                    ["current_device_id"] = linked ? mine!["d"] : null,
                    ["current_registration_id"] = linked ? Convert.ToInt64(mine!["r"], CultureInfo.InvariantCulture) : null,
                };
            }));
        });

        // Link the finger the sensor just stored to the logged-in account (replaces an older link; the old slot is returned so the PC can delete it).
        Put("/auth/me/fingerprint", async c =>
        {
            var me = OperatorOnly(c);
            var b = await B.ReadAsync(c, strip: false);
            var deviceId = b.Str("device_id", id: true);
            var secret = b.Str("device_secret", min: 1, max: 200);
            var slotValue = b.Int("registration_id", min: 1, max: 1000);
            b.Finish();
            var slot = slotValue!.Value;
            var userId = (string)me["user_id"]!;
            return new JsonResult(200, db.Write(con =>
            {
                if (!DeviceSecretOk(con, deviceId!, secret!)) throw new ApiEx(401, "Invalid credentials");
                var replaced = LinkFingerprint(con, userId, deviceId!, slot);
                Sec.RecordEvent(con, "FINGERPRINT_SELF_ENROLLED", userId, me, new Row { ["device_id"] = deviceId, ["registration_id"] = slot });
                return new Row
                {
                    ["user_id"] = userId,
                    ["fingerprint_device_id"] = deviceId,
                    ["fingerprint_registration_id"] = slot,
                    ["replaced_device_id"] = replaced?.Device,
                    ["replaced_registration_id"] = replaced?.Slot,
                };
            }));
        });

        // ---------- server events and WebSocket ----------
        Get("/server-events", c =>
        {
            var after = Q.Int(c, "after", 0, 0)!.Value;
            var limit = Q.Int(c, "limit", 200, 1, 1000)!.Value;
            return new JsonResult(200, Events(db, after, limit));
        });

        app.Map("/ws/notifications", async (HttpContext c) =>
        {
            if (!c.WebSockets.IsWebSocketRequest) { c.Response.StatusCode = 400; return; }
            await NotificationSocket(c, db, cfg);
        });

        // ---------- PC process events ----------
        // v5: /pc-events (POST, batch, GET) moved to WorkLog.cs

        // ---------- command history ----------
        Post("/commands", async c =>
        {
            var b = await B.ReadAsync(c);
            var commandId = b.Str("command_id", id: true);
            var deviceId = b.Str("device_id", id: true);
            var targetId = b.Str("target_id", id: true);
            var productId = b.Str("product_id", required: false, nullable: true);
            var action = b.Str("action", min: 1, max: 80);
            var parameters = b.Obj("parameters");
            var timeout = b.Int("timeout_ms", required: false, min: 0, gt: true, max: 3600000, def: 10000);
            b.Finish();
            var payload = PyJson.Dumps(new Row
            {
                ["target_id"] = targetId,
                ["parameters"] = parameters.HasValue ? (object)parameters.Value : new Row(),
            }, sortKeys: true);
            var user = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                var old = con.One("SELECT * FROM command_logs WHERE command_id=?", commandId);
                if (old != null)
                {
                    if (!Eq(old["device_id"], deviceId) || !Eq(old["product_id"], productId) || !Eq(old["command_type"], action)
                        || !Eq(old["payload_json"], payload) || !Eq(old["timeout_ms"], timeout))
                        throw new ApiEx(409, "Command ID reused with different data");
                    return old;
                }
                // v4 copy (design: "신규 명령 차단"): a device that is Disconnected / Reconnecting / Verifying / Faulted takes no new commands.
                // Devices that never reported a recovery state are not affected.
                var targetDevice = con.One("SELECT recovery_state FROM devices WHERE device_id=?", deviceId);
                if (Recovery.BlocksCommands((string?)targetDevice?["recovery_state"]))
                    throw new ApiEx(409, $"Device is not ready for commands (recovery_state {targetDevice!["recovery_state"]})");
                con.Exec(@"INSERT INTO command_logs(command_id,device_id,product_id,command_type,payload_json,timeout_ms,requested_by)
                    VALUES (?,?,?,?,?,?,?)", commandId, deviceId, productId, action, payload, timeout, user?["user_id"]);
                Sec.RecordEvent(con, "COMMAND_RECORDED", commandId!, user, new Row { ["target_id"] = targetId });
                return RowOr404(con, "command_logs", "command_id", commandId);
            }));
        });

        Patch("/commands/{command_id}", async c =>
        {
            var commandId = Rv(c, "command_id");
            var b = await B.ReadAsync(c);
            var status = b.Lit("status", new[] { "RECEIVED", "RUNNING", "COMPLETED", "FAILED", "TIMED_OUT", "CANCELLED" });
            var reason = b.Str("failure_reason", required: false, min: 1, max: 1000, nullable: true);
            b.Finish();
            var allowed = new Dictionary<string, string[]>
            {
                ["SENT"] = new[] { "RECEIVED", "FAILED", "TIMED_OUT", "CANCELLED" },
                ["RECEIVED"] = new[] { "RUNNING", "COMPLETED", "FAILED", "TIMED_OUT", "CANCELLED" },
                ["RUNNING"] = new[] { "COMPLETED", "FAILED", "TIMED_OUT", "CANCELLED" },
            };
            var user = User(c);
            return new JsonResult(200, db.Write(con =>
            {
                var old = RowOr404(con, "command_logs", "command_id", commandId);
                var oldStatus = (string)old["status"]!;
                if (oldStatus == status)
                {
                    if (!Eq(old["failure_reason"], reason)) throw new ApiEx(409, "Status already recorded with different reason");
                    return old;
                }
                if (!allowed.TryGetValue(oldStatus, out var next) || !next.Contains(status!)) throw new ApiEx(409, "Invalid command state transition");
                if ((status == "FAILED" || status == "TIMED_OUT") && string.IsNullOrEmpty(reason)) throw new ApiEx(422, "Failure reason required");
                var received = status == "RECEIVED" ? Sec.UtcNow() : old["received_at"];
                var completed = status is "COMPLETED" or "FAILED" or "TIMED_OUT" or "CANCELLED" ? Sec.UtcNow() : null;
                con.Exec("UPDATE command_logs SET status=?,received_at=?,completed_at=?,failure_reason=? WHERE command_id=?", status, received, completed, reason, commandId);
                Sec.RecordEvent(con, "COMMAND_STATUS", commandId, user, new Row { ["status"] = status });
                return RowOr404(con, "command_logs", "command_id", commandId);
            }));
        });

        Get("/commands", c =>
        {
            var deviceId = Q.Str(c, "device_id");
            var productId = Q.Str(c, "product_id");
            var limit = Q.Int(c, "limit", 100, 1, 200)!.Value;
            var clauses = new List<string>(); var args = new List<object?>();
            if (deviceId != null) { clauses.Add("device_id=?"); args.Add(deviceId); }
            if (productId != null) { clauses.Add("product_id=?"); args.Add(productId); }
            var where = clauses.Count > 0 ? " WHERE " + string.Join(" AND ", clauses) : "";
            args.Add(limit);
            return new JsonResult(200, db.Read(con => con.All("SELECT * FROM command_logs" + where + " ORDER BY rowid DESC LIMIT ?", args.ToArray())));
        });

        // ---------- pallets ----------
        Post("/pallets", async c =>
        {
            var b = await B.ReadAsync(c);
            var id = b.Str("pallet_id", id: true);
            var name = b.Str("name", min: 1, max: 100);
            b.Finish();
            var user = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                var old = con.One("SELECT * FROM pallets WHERE pallet_id=?", id);
                if (old != null)
                {
                    if ((string?)old["name"] != name) throw new ApiEx(409, "Pallet ID conflict");
                    return old;
                }
                con.Exec("INSERT INTO pallets(pallet_id,name) VALUES (?,?)", id, name);
                Sec.RecordEvent(con, "PALLET_CREATED", id!, user);
                return RowOr404(con, "pallets", "pallet_id", id);
            }));
        });

        Get("/pallets", c => new JsonResult(200, db.Read(con => Rows(con, "pallets"))));

        Post("/pallet-cycles", async c =>
        {
            var b = await B.ReadAsync(c);
            var cycleId = b.Str("cycle_id", id: true);
            var palletId = b.Str("pallet_id", id: true);
            b.Finish();
            var user = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                var old = con.One("SELECT * FROM pallet_cycles WHERE cycle_id=?", cycleId);
                if (old != null)
                {
                    if ((string?)old["pallet_id"] != palletId) throw new ApiEx(409, "Cycle ID conflict");
                    return old;
                }
                con.Exec("INSERT INTO pallet_cycles(cycle_id,pallet_id) VALUES (?,?)", cycleId, palletId);
                Sec.RecordEvent(con, "CYCLE_STARTED", cycleId!, user);
                return RowOr404(con, "pallet_cycles", "cycle_id", cycleId);
            }));
        });

        Get("/pallet-cycles/{cycle_id}", c => new JsonResult(200, db.Read(con =>
        {
            var id = Rv(c, "cycle_id");
            var result = RowOr404(con, "pallet_cycles", "cycle_id", id);
            result["loads"] = con.All("SELECT * FROM loading_records WHERE cycle_id=? ORDER BY slot_number", id);
            return result;
        })));

        Post("/pallet-cycles/{cycle_id}/loads", async c =>
        {
            var cycleId = Rv(c, "cycle_id");
            var b = await B.ReadAsync(c);
            var loadingId = b.Str("loading_id", id: true);
            var productId = b.Str("product_id", id: true);
            var slot = b.Int("slot_number", min: 1, max: 6);
            b.Finish();
            var user = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                var old = con.One("SELECT * FROM loading_records WHERE loading_id=?", loadingId);
                if (old != null)
                {
                    if ((string?)old["cycle_id"] != cycleId || (string?)old["product_id"] != productId || Convert.ToInt64(old["slot_number"]) != slot)
                        throw new ApiEx(409, "Loading ID conflict");
                    return old;
                }
                var latest = con.One("SELECT * FROM inspections WHERE product_id=? ORDER BY rowid DESC LIMIT 1", productId);
                if (latest == null || (string?)latest["final_result"] != "OK") throw new ApiEx(409, "Latest inspection must be OK before normal loading");
                con.Exec("INSERT INTO loading_records(loading_id,cycle_id,slot_number,product_id) VALUES (?,?,?,?)", loadingId, cycleId, slot, productId);
                Sec.RecordEvent(con, "LOAD_RESERVED", loadingId!, user);
                return RowOr404(con, "loading_records", "loading_id", loadingId);
            }));
        });

        Patch("/loads/{loading_id}", async c =>
        {
            var loadingId = Rv(c, "loading_id");
            var b = await B.ReadAsync(c);
            var status = b.Lit("status", new[] { "LOADED", "CANCELLED" });
            b.Finish();
            var user = User(c);
            return new JsonResult(200, db.Write(con =>
            {
                var old = RowOr404(con, "loading_records", "loading_id", loadingId);
                if ((string?)old["status"] == status) return old;
                if ((string?)old["status"] != "RESERVED") throw new ApiEx(409, "Only RESERVED load can be confirmed or cancelled");
                con.Exec("UPDATE loading_records SET status=?,loaded_at=? WHERE loading_id=?", status, status == "LOADED" ? Sec.UtcNow() : null, loadingId);
                if (status == "LOADED") con.Exec("UPDATE products SET process_status='LOADED' WHERE product_id=?", old["product_id"]);
                Sec.RecordEvent(con, "LOAD_STATUS", loadingId, user, new Row { ["status"] = status });
                return RowOr404(con, "loading_records", "loading_id", loadingId);
            }));
        });

        Patch("/pallet-cycles/{cycle_id}", async c =>
        {
            var cycleId = Rv(c, "cycle_id");
            var b = await B.ReadAsync(c);
            var status = b.Lit("status", new[] { "READY", "CANCELLED" });
            b.Finish();
            var user = User(c);
            return new JsonResult(200, db.Write(con =>
            {
                var old = RowOr404(con, "pallet_cycles", "cycle_id", cycleId);
                if ((string?)old["status"] == status) return old;
                if ((string?)old["status"] != "LOADING") throw new ApiEx(409, "Cycle is not LOADING");
                var loads = con.All("SELECT * FROM loading_records WHERE cycle_id=? AND status IN ('RESERVED','LOADED')", cycleId);
                if (status == "READY" && (loads.Count != 6 || loads.Any(x => (string?)x["status"] != "LOADED")))
                    throw new ApiEx(409, "All six slots must be physically confirmed LOADED");
                if (status == "CANCELLED" && loads.Count > 0) throw new ApiEx(409, "Cancel reservations and verify pallet empty first");
                con.Exec("UPDATE pallet_cycles SET status=?,finished_at=? WHERE cycle_id=?", status, status == "CANCELLED" ? Sec.UtcNow() : null, cycleId);
                Sec.RecordEvent(con, "CYCLE_STATUS", cycleId, user, new Row { ["status"] = status });
                return RowOr404(con, "pallet_cycles", "cycle_id", cycleId);
            }));
        });

        // ---------- transport ----------
        Post("/transport-jobs", async c =>
        {
            var b = await B.ReadAsync(c);
            var jobId = b.Str("job_id", id: true);
            var agvId = b.Str("agv_id", id: true);
            var jobType = b.Lit("job_type", new[] { "NORMAL_PALLET", "REJECT_COLLECTION" });
            var cycleId = b.Str("cycle_id", required: false, nullable: true);
            b.Finish();
            var user = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                var old = con.One("SELECT * FROM transport_jobs WHERE job_id=?", jobId);
                if (old != null)
                {
                    if ((string?)old["agv_id"] != agvId || (string?)old["job_type"] != jobType || (string?)old["cycle_id"] != cycleId)
                        throw new ApiEx(409, "Job ID conflict");
                    return old;
                }
                var device = RowOr404(con, "devices", "device_id", agvId);
                if (!string.Equals((string?)device["device_type"], "AGV", StringComparison.OrdinalIgnoreCase)) throw new ApiEx(409, "AGV device required");
                if (jobType == "NORMAL_PALLET")
                {
                    var cycle = RowOr404(con, "pallet_cycles", "cycle_id", cycleId);
                    if ((string?)cycle["status"] != "READY") throw new ApiEx(409, "Pallet must be READY");
                    if (con.One("SELECT 1 FROM transport_jobs WHERE cycle_id=? AND status NOT IN ('FAILED','CANCELLED','COMPLETED')", cycleId) != null)
                        throw new ApiEx(409, "Pallet already has an active job");
                }
                else if (cycleId != null) throw new ApiEx(422, "Reject collection cannot reference a pallet cycle");
                con.Exec("INSERT INTO transport_jobs(job_id,agv_id,job_type,cycle_id) VALUES (?,?,?,?)", jobId, agvId, jobType, cycleId);
                Sec.RecordEvent(con, "TRANSPORT_RECORDED", jobId!, user);
                return RowOr404(con, "transport_jobs", "job_id", jobId);
            }));
        });

        // v4 copy: optional filters so a recovering PC can ask "which job does this AGV have open?" (no filter = same as before)
        Get("/transport-jobs", c =>
        {
            var agv = Q.Str(c, "agv_id", id: true);
            var status = Q.Lit(c, "status", new[] { "REQUESTED", "DEPARTED", "ARRIVED", "UNLOADED", "RETURNING", "COMPLETED", "FAILED", "CANCELLED" });
            var activeOnly = Q.Bool(c, "active", false);
            var clauses = new List<string>(); var args = new List<object?>();
            if (agv != null) { clauses.Add("agv_id=?"); args.Add(agv); }
            if (status != null) { clauses.Add("status=?"); args.Add(status); }
            if (activeOnly) clauses.Add("status NOT IN ('COMPLETED','FAILED','CANCELLED')");
            var where = clauses.Count > 0 ? " WHERE " + string.Join(" AND ", clauses) : "";
            return new JsonResult(200, db.Read(con => con.All("SELECT * FROM transport_jobs" + where + " ORDER BY rowid DESC LIMIT 200", args.ToArray())));
        });

        Patch("/transport-jobs/{job_id}", async c =>
        {
            var jobId = Rv(c, "job_id");
            var b = await B.ReadAsync(c);
            var status = b.Lit("status", new[] { "DEPARTED", "ARRIVED", "UNLOADED", "RETURNING", "COMPLETED", "FAILED", "CANCELLED" });
            var reason = b.Str("failure_reason", required: false, min: 1, max: 1000, nullable: true);
            b.Finish();
            var normal = new Dictionary<string, string>
            {
                ["REQUESTED"] = "DEPARTED", ["DEPARTED"] = "ARRIVED", ["ARRIVED"] = "UNLOADED", ["UNLOADED"] = "RETURNING", ["RETURNING"] = "COMPLETED",
            };
            var columns = new Dictionary<string, string>
            {
                ["DEPARTED"] = "departed_at", ["ARRIVED"] = "arrived_at", ["UNLOADED"] = "unloaded_at", ["RETURNING"] = "returning_at", ["COMPLETED"] = "completed_at",
            };
            var user = User(c);
            return new JsonResult(200, db.Write(con =>
            {
                var old = RowOr404(con, "transport_jobs", "job_id", jobId);
                var oldStatus = (string)old["status"]!;
                if (oldStatus == status)
                {
                    if (!Eq(old["failure_reason"], reason)) throw new ApiEx(409, "Existing status has different reason");
                    return old;
                }
                if (!normal.ContainsKey(oldStatus)) throw new ApiEx(409, "Terminal transport job");
                if (status != "FAILED" && status != "CANCELLED" && normal[oldStatus] != status) throw new ApiEx(409, "Invalid transport state transition");
                if (status == "CANCELLED" && oldStatus != "REQUESTED") throw new ApiEx(409, "Moving AGV requires failure/recovery, not cancellation");
                if (status == "FAILED" && string.IsNullOrEmpty(reason)) throw new ApiEx(422, "Failure reason required");
                var column = columns.TryGetValue(status!, out var col) ? col : "completed_at";
                con.Exec($"UPDATE transport_jobs SET status=?,{column}=?,failure_reason=? WHERE job_id=?", status, Sec.UtcNow(), reason, jobId);
                if (old["cycle_id"] != null)
                {
                    var cycle = old["cycle_id"];
                    if (status == "UNLOADED")
                    {
                        var loaded = con.All("SELECT * FROM loading_records WHERE cycle_id=? AND status='LOADED'", cycle);
                        con.Exec("UPDATE loading_records SET status='UNLOADED',unloaded_at=? WHERE cycle_id=? AND status='LOADED'", Sec.UtcNow(), cycle);
                        foreach (var item in loaded) con.Exec("UPDATE products SET process_status='TRANSPORTED' WHERE product_id=?", item["product_id"]);
                    }
                    string? state = status switch
                    {
                        "DEPARTED" => "TRANSPORTING", "ARRIVED" => "UNLOADING", "UNLOADED" => "UNLOADING",
                        "RETURNING" => "RETURNING", "COMPLETED" => "COMPLETED", "FAILED" => "ERROR", _ => null,
                    };
                    if (state != null)
                        con.Exec("UPDATE pallet_cycles SET status=?,finished_at=? WHERE cycle_id=?", state, state == "COMPLETED" ? Sec.UtcNow() : null, cycle);
                }
                else if (status == "UNLOADED")
                {
                    con.Exec("UPDATE reject_records SET status='COLLECTED',collected_at=? WHERE collection_job_id=? AND status='EJECTED'", Sec.UtcNow(), jobId);
                }
                Sec.RecordEvent(con, "TRANSPORT_STATUS", jobId, user, new Row { ["status"] = status });
                return RowOr404(con, "transport_jobs", "job_id", jobId);
            }));
        });

        // ---------- rejects ----------
        Post("/reject-records", async c =>
        {
            var b = await B.ReadAsync(c);
            var rejectId = b.Str("reject_id", id: true);
            var productId = b.Str("product_id", id: true);
            var inspectionId = b.Str("inspection_id", id: true);
            var jobId = b.Str("collection_job_id", id: true);
            b.Finish();
            var user = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                var old = con.One("SELECT * FROM reject_records WHERE reject_id=?", rejectId);
                if (old != null)
                {
                    if ((string?)old["reject_id"] != rejectId || (string?)old["product_id"] != productId || (string?)old["inspection_id"] != inspectionId || (string?)old["collection_job_id"] != jobId)
                        throw new ApiEx(409, "Reject ID conflict");
                    return old;
                }
                var job = RowOr404(con, "transport_jobs", "job_id", jobId);
                var js = (string?)job["status"];
                if ((string?)job["job_type"] != "REJECT_COLLECTION" || (js != "REQUESTED" && js != "ARRIVED")) throw new ApiEx(409, "Collection job unavailable");
                var latest = con.One("SELECT inspection_id FROM inspections WHERE product_id=? ORDER BY rowid DESC LIMIT 1", productId);
                if (latest == null || (string?)latest["inspection_id"] != inspectionId) throw new ApiEx(409, "Use latest inspection");
                con.Exec("INSERT INTO reject_records(reject_id,product_id,inspection_id,collection_job_id) VALUES (?,?,?,?)", rejectId, productId, inspectionId, jobId);
                Sec.RecordEvent(con, "REJECT_RECORDED", rejectId!, user);
                return RowOr404(con, "reject_records", "reject_id", rejectId);
            }));
        });

        Patch("/reject-records/{reject_id}", async c =>
        {
            var rejectId = Rv(c, "reject_id");
            var b = await B.ReadAsync(c);
            var status = b.Lit("status", new[] { "EJECTED", "FAILED" });
            b.Finish();
            var user = User(c);
            return new JsonResult(200, db.Write(con =>
            {
                var old = RowOr404(con, "reject_records", "reject_id", rejectId);
                if ((string?)old["status"] == status) return old;
                if ((string?)old["status"] != "PENDING") throw new ApiEx(409, "Reject is not PENDING");
                con.Exec("UPDATE reject_records SET status=?,ejected_at=? WHERE reject_id=?", status, status == "EJECTED" ? Sec.UtcNow() : null, rejectId);
                if (status == "EJECTED") con.Exec("UPDATE products SET process_status='REJECTED' WHERE product_id=?", old["product_id"]);
                Sec.RecordEvent(con, "REJECT_STATUS", rejectId, user, new Row { ["status"] = status });
                return RowOr404(con, "reject_records", "reject_id", rejectId);
            }));
        });

        Get("/reject-records", c => new JsonResult(200, db.Read(con => Rows(con, "reject_records"))));

        // ---------- defect location ----------
        Put("/defects/{defect_id}/location", async c =>
        {
            if (!long.TryParse(Rv(c, "defect_id"), out var defectId))
                throw new ApiEx(422, new List<object> { B.Err("int_parsing", new object[] { "path", "defect_id" }, "Input should be a valid integer, unable to parse string as an integer", Rv(c, "defect_id")) });
            var b = await B.ReadAsync(c);
            var imageId = b.Str("image_id", id: true);
            var system = b.Lit("coordinate_system", new[] { "IMAGE_PIXELS", "ALIGNED_PIXELS", "NORMALIZED" });
            var x = b.Num("x", min: 0);
            var y = b.Num("y", min: 0);
            var w = b.Num("width", min: 0, gt: true);
            var h = b.Num("height", min: 0, gt: true);
            b.Finish();
            var user = User(c);
            return new JsonResult(200, db.Write(con =>
            {
                var defect = RowOr404(con, "defects", "defect_id", defectId);
                var image = RowOr404(con, "inspection_images", "image_id", imageId);
                if ((string?)defect["inspection_id"] != (string?)image["inspection_id"]) throw new ApiEx(409, "Image belongs to another inspection");
                if (system == "ALIGNED_PIXELS" && (string?)image["image_type"] != "ALIGNED") throw new ApiEx(422, "Use ALIGNED image for aligned coordinates");
                double maxX = system == "NORMALIZED" ? 1 : Convert.ToDouble(image["width_px"]);
                double maxY = system == "NORMALIZED" ? 1 : Convert.ToDouble(image["height_px"]);
                if (x + w > maxX || y + h > maxY) throw new ApiEx(422, "Box outside image");
                con.Exec("UPDATE defects SET image_id=?,coordinate_system=?,x=?,y=?,width=?,height=? WHERE defect_id=?", imageId, system, x, y, w, h, defectId);
                Sec.RecordEvent(con, "DEFECT_LOCATION", defectId.ToString(), user);
                return RowOr404(con, "defects", "defect_id", defectId);
            }));
        });

        // ---------- reports ----------
        (string Where, List<object?> Args) Period(HttpContext c)
        {
            var from = Q.Date(c, "date_from");
            var to = Q.Date(c, "date_to");
            var clauses = new List<string>(); var values = new List<object?>();
            foreach (var (v, op) in new[] { (from, ">="), (to, "<=") })
            {
                if (v != null)
                {
                    if (!v.Value.Aware) throw new ApiEx(422, "Include timezone in report dates");
                    clauses.Add("i.started_at" + op + "?");
                    values.Add(Q.Utc(v.Value.At));
                }
            }
            if (from != null && to != null && from.Value.At > to.Value.At) throw new ApiEx(422, "Invalid date range");
            return (clauses.Count > 0 ? string.Join(" AND ", clauses) : "1=1", values);
        }

        Get("/reports/summary", c =>
        {
            var (where, args) = Period(c);
            return new JsonResult(200, db.Read(con =>
            {
                var counts = con.All($"SELECT i.final_result,count(*) n FROM inspections i WHERE {where} GROUP BY i.final_result", args.ToArray())
                    .ToDictionary(r => (string)r["final_result"]!, r => Convert.ToInt64(r["n"]));
                var distinct = con.Count($"SELECT count(DISTINCT i.product_id) FROM inspections i WHERE {where}", args.ToArray());
                var defects = con.All($@"SELECT d.defect_code,count(DISTINCT d.inspection_id) inspection_count
                    FROM defects d JOIN inspections i ON i.inspection_id=d.inspection_id WHERE {where} GROUP BY d.defect_code", args.ToArray());
                var thickness = con.One($@"SELECT count(*) sample_count,min(r.measured_value) minimum_mm,
                    max(r.measured_value) maximum_mm,avg(r.measured_value) average_mm FROM inspection_results r
                    JOIN inspections i ON i.inspection_id=r.inspection_id WHERE {where}
                    AND r.item_code='THICKNESS' AND r.result IN ('OK','NG') AND i.final_result IN ('OK','NG')", args.ToArray());
                long g(string k) => counts.TryGetValue(k, out var v) ? v : 0;
                long ok = g("OK"), ng = g("NG");
                return new Row
                {
                    ["scope"] = "inspection_attempts", ["distinct_products"] = distinct, ["total"] = counts.Values.Sum(),
                    ["ok"] = ok, ["ng"] = ng, ["failed"] = g("FAILED"), ["pending"] = g("PENDING"),
                    ["ng_rate"] = ok + ng > 0 ? (double)ng / (ok + ng) : null, ["ng_rate_denominator"] = ok + ng,
                    ["defects"] = defects, ["thickness"] = thickness,
                };
            }));
        });

        app.MapGet("/reports/inspections.csv", (HttpContext c) =>
        {
            var (where, args) = Period(c);
            var rows = db.Read(con => con.All($@"SELECT i.inspection_id,i.product_id,p.qr_number,i.rule_id,
                i.started_at,i.finished_at,i.final_result FROM inspections i
                JOIN products p ON p.product_id=i.product_id WHERE {where} ORDER BY i.started_at,i.rowid", args.ToArray()));
            string Cell(object? v)
            {
                var s = v == null ? "" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!;
                return s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
            }
            var sb = new StringBuilder();
            sb.Append("inspection_id,product_id,qr_number,rule_id,started_at_utc,finished_at_utc,final_result\r\n");
            foreach (var r in rows) sb.Append(string.Join(",", r.Values.Select(Cell))).Append("\r\n");
            var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
            c.Response.Headers["Content-Disposition"] = "attachment; filename=\"inspection_report.csv\"";
            return Results.Bytes(bytes, "text/csv");
        });

        // ---------- backups ----------
        var backupLock = new SemaphoreSlim(1, 1);

        Post("/backups", async c =>
        {
            await Task.CompletedTask;
            if (!backupLock.Wait(0)) throw new ApiEx(409, "Backup already running");
            var backupId = "BACKUP-" + Guid.NewGuid().ToString("N");
            string? archive = null;
            try
            {
                Directory.CreateDirectory(cfg.BackupDir);
                archive = Path.Combine(cfg.BackupDir, backupId + ".zip");
                var temp = Path.Combine(Path.GetTempPath(), "gear-backup-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(temp);
                try
                {
                    var snapshot = Path.Combine(temp, "gear_inspection.db");
                    using (var con = db.Open())
                    {
                        using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshot, Pooling = false }.ToString());
                        dest.Open();
                        con.C.BackupDatabase(dest);
                    }
                    List<Row> imageRows;
                    using (var sc = new Conn(snapshot, false)) imageRows = sc.All("SELECT file_path FROM inspection_images WHERE storage_status='READY' UNION SELECT file_path FROM cam2_images");
                    using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
                    {
                        zip.CreateEntryFromFile(snapshot, "DB/gear_inspection.db", CompressionLevel.Optimal);
                        foreach (var item in imageRows)
                        {
                            var path = Path.GetFullPath(Path.Combine(cfg.ImageDir, (string)item["file_path"]!));
                            if (!Core.IsInside(cfg.ImageDir, path) || !File.Exists(path)) throw new ApiEx(409, "Referenced image missing; backup aborted");
                            var rel = Path.GetRelativePath(cfg.ImageDir, path).Replace('\\', '/');
                            zip.CreateEntryFromFile(path, "images/" + rel, CompressionLevel.Optimal);
                        }
                        var manifest = zip.CreateEntry("manifest.json");
                        using var w = new StreamWriter(manifest.Open(), new UTF8Encoding(false));
                        w.Write(PyJson.Dumps(new Row { ["backup_id"] = backupId, ["schema_version"] = 5L, ["created_at_utc"] = Sec.UtcNow(), ["image_count"] = (long)imageRows.Count }));
                    }
                    var user = User(c);
                    db.Write(con =>
                    {
                        con.Exec("INSERT INTO backup_runs(backup_id,file_name,created_by) VALUES (?,?,?)", backupId, Path.GetFileName(archive), user?["user_id"]);
                        Sec.RecordEvent(con, "BACKUP_CREATED", backupId, user);
                        return 0;
                    });
                    return (IResult)new JsonResult(201, new Row { ["backup_id"] = backupId, ["image_count"] = (long)imageRows.Count, ["download_url"] = $"/backups/{backupId}" });
                }
                finally { try { Directory.Delete(temp, true); } catch { } }
            }
            catch
            {
                if (archive != null) { try { File.Delete(archive); } catch { } }
                throw;
            }
            finally { backupLock.Release(); }
        });

        app.MapGet("/backups/{backup_id}", (HttpContext c) =>
        {
            var record = db.Read(con => RowOr404(con, "backup_runs", "backup_id", Rv(c, "backup_id")));
            var path = Path.GetFullPath(Path.Combine(cfg.BackupDir, (string)record["file_name"]!));
            if (!Core.IsInside(cfg.BackupDir, path) || !File.Exists(path)) throw new ApiEx(404, "Backup file unavailable");
            return Results.File(path, "application/zip", Path.GetFileName(path));
        });
    }
}
