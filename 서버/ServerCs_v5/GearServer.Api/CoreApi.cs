// Port of Server/app.py: products, inspection rules, inspections (judgement), images, devices, errors, statistics.
using System.Text.Json;

namespace GearServer;

using Row = Dictionary<string, object?>;

public sealed class Settings
{
    public string DbPath = "";
    public string ImageDir = "";
    public string BackupDir = "";
    public bool RequireAuth = true;
    public string AdvertisedUrl = "";   // env GEAR_ADVERTISED_URL (empty when unset)
    public string? AdminDir;            // mobile admin web app folder (served read-only)
    public int HeartbeatTimeoutSeconds = 30;   // v4 copy: a device with heartbeat watching is Disconnected after this many seconds of silence
    public int HeartbeatCheckSeconds = 5;      // how often the server looks for silent devices
    public string LogDir = "";                 // v5: pc_events-YYYYMMDD.log files (one line per received work-log event)
    public string ArchiveDir = "";             // v5: CSV files of the work log written just before it is deleted
    public double WorklogRetentionHours = 0;   // v5: work log older than this is archived to CSV and then deleted (0 = off, the default until server_config.json sets it)
    public int WorklogCleanupSeconds = 1800;   // v5: how often the server looks for work log to archive
}

public static class Core
{
    static readonly string[] Items = { "HOLE_PRESENT", "HOLE_SIZE", "TOOTH_COUNT", "FOREIGN_OBJECT", "THICKNESS" };
    static readonly Dictionary<string, string> Units = new()
    {
        ["HOLE_PRESENT"] = "bool", ["HOLE_SIZE"] = "mm", ["TOOTH_COUNT"] = "count", ["FOREIGN_OBJECT"] = "count", ["THICKNESS"] = "mm",
    };
    const int MaxImage = 10 * 1024 * 1024;

    public static Row? User(HttpContext c) => c.Items.TryGetValue("user", out var u) ? u as Row : null;

    // app.py require(): 404 text "<table>: record not found"
    public static Row Require(Conn con, string table, string key, object? value)
    {
        var row = con.One($"SELECT * FROM {table} WHERE {key}=?", value);
        if (row == null) throw new ApiEx(404, $"{table}: record not found");
        return row;
    }

    static Row DecodeRule(Row row)
    {
        var result = new Row(row);
        var json = (string)result["foreign_object_rule_json"]!;
        result.Remove("foreign_object_rule_json");
        int max = 0;
        using (var doc = JsonDocument.Parse(json))
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("max_count", out var mc) && mc.TryGetInt32(out var n)) max = n;
        result["foreign_object_max_count"] = (long)max;
        result["hole_required"] = Convert.ToInt64(result["hole_required"]) != 0;
        result["is_active"] = Convert.ToInt64(result["is_active"]) != 0;
        return result;
    }

    static Row Detail(Conn con, string inspectionId)
    {
        var result = Require(con, "inspections", "inspection_id", inspectionId);
        foreach (var (table, key) in new[] { ("inspection_results", "measurements"), ("inspection_images", "images"), ("defects", "defects") })
            result[key] = con.All($"SELECT * FROM {table} WHERE inspection_id=?", inspectionId);
        return result;
    }

    static double D(object? v) => Convert.ToDouble(v);
    static bool Truthy(object? v) => v != null && Convert.ToInt64(v) != 0;

    public static void Map(WebApplication app, Db db, Settings cfg)
    {
        void Get(string p, Func<HttpContext, IResult> h) => app.MapGet(p, (HttpContext c) => h(c));
        void Post(string p, Func<HttpContext, Task<IResult>> h) => app.MapPost(p, (Delegate)((HttpContext c) => h(c)));
        void Put(string p, Func<HttpContext, Task<IResult>> h) => app.MapPut(p, (Delegate)((HttpContext c) => h(c)));
        void Patch(string p, Func<HttpContext, Task<IResult>> h) => app.MapMethods(p, new[] { "PATCH" }, (Delegate)((HttpContext c) => h(c)));

        string Rv(HttpContext c, string name) => Convert.ToString(c.Request.RouteValues[name], System.Globalization.CultureInfo.InvariantCulture)!;

        Get("/health", c =>
        {
            db.Read(con => con.Scalar("SELECT 1"));
            return new JsonResult(200, new Row
            {
                ["status"] = "ok", ["role"] = "central_server", ["database"] = "connected", ["schema_version"] = 5L,
                ["authentication_required"] = cfg.RequireAuth,
                ["configured_server_url"] = string.IsNullOrEmpty(cfg.AdvertisedUrl) ? "http://127.0.0.1:8004" : cfg.AdvertisedUrl,
                ["time_utc"] = Sec.UtcNow(),
            });
        });

        // ---------- products ----------
        Post("/products", async c =>
        {
            var b = await B.ReadAsync(c);
            var productId = b.Str("product_id", required: false, id: true) ?? "PROD-" + Guid.NewGuid().ToString("N");
            var qr = b.Int("qr_number", min: 1, max: 6);
            b.Finish();
            var user = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                var existing = con.One("SELECT * FROM products WHERE product_id=?", productId);
                if (existing != null)
                {
                    if (Convert.ToInt64(existing["qr_number"]) != qr) throw new ApiEx(409, "Same product_id has a different QR");
                    return existing;
                }
                con.Exec("INSERT INTO products(product_id,qr_number) VALUES (?,?)", productId, qr);
                Sec.RecordEvent(con, "PRODUCT_REGISTERED", productId, user);
                return Require(con, "products", "product_id", productId);
            }));
        });

        Get("/products", c =>
        {
            var qr = Q.Int(c, "qr_number", null, 1, 6);
            var limit = Q.Int(c, "limit", 50, 1, 200)!.Value;
            var offset = Q.Int(c, "offset", 0, 0)!.Value;
            return new JsonResult(200, db.Read(con =>
            {
                var where = qr.HasValue && qr != 0 ? "WHERE qr_number=?" : "";
                var args = qr.HasValue && qr != 0 ? new object?[] { qr } : new object?[0];
                var total = con.Count($"SELECT count(*) FROM products {where}", args);
                var rows = con.All($"SELECT * FROM products {where} ORDER BY created_at DESC, product_id LIMIT ? OFFSET ?", args.Append(limit).Append(offset).ToArray());
                return new Row { ["total"] = total, ["items"] = rows };
            }));
        });

        Get("/products/{product_id}", c => new JsonResult(200, db.Read(con => Require(con, "products", "product_id", Rv(c, "product_id")))));

        // ---------- inspection rules ----------
        Post("/inspection-rules", async c =>
        {
            var b = await B.ReadAsync(c);
            var ruleId = b.Str("rule_id", id: true);
            var partNo = b.Str("part_no", min: 1, max: 80);
            var version = b.Int("version", min: 1);
            var holeRequired = b.Bool("hole_required", def: true);
            var holeMin = b.Num("hole_min_mm", required: false, min: 0, nullable: true);
            var holeMax = b.Num("hole_max_mm", required: false, min: 0, nullable: true);
            var teeth = b.Int("expected_tooth_count", min: 0, gt: true);
            var thMin = b.Num("thickness_min_mm", min: 0);
            var thMax = b.Num("thickness_max_mm", min: 0);
            var foreign = b.Int("foreign_object_max_count", required: false, min: 0, def: 0);
            var active = b.Bool("is_active", def: true);
            b.Finish(() =>
            {
                if (thMax < thMin) return "thickness_max_mm must be >= thickness_min_mm";
                if (holeRequired == true && (holeMin == null || holeMax == null)) return "A required hole needs both size limits in mm";
                if (holeMin != null && holeMax != null && holeMax < holeMin) return "hole_max_mm must be >= hole_min_mm";
                return null;
            });
            var user = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                // Insert first so a duplicate version cannot deactivate the existing rule.
                con.Exec(@"INSERT INTO inspection_rules(rule_id,part_no,version,hole_required,hole_min_mm,hole_max_mm,
                    expected_tooth_count,thickness_min_mm,thickness_max_mm,foreign_object_rule_json,is_active)
                    VALUES (?,?,?,?,?,?,?,?,?,?,0)",
                    ruleId, partNo, version, holeRequired, holeMin, holeMax, teeth, thMin, thMax,
                    PyJson.Dumps(new Row { ["max_count"] = foreign }));
                if (active == true)
                {
                    con.Exec("UPDATE inspection_rules SET is_active=0 WHERE part_no=?", partNo);
                    con.Exec("UPDATE inspection_rules SET is_active=1 WHERE rule_id=?", ruleId);
                }
                if (user != null) con.Exec("UPDATE inspection_rules SET created_by=? WHERE rule_id=?", user["user_id"], ruleId);
                Sec.RecordEvent(con, "RULE_REGISTERED", ruleId!, user, new Row { ["part_no"] = partNo, ["version"] = version });
                return DecodeRule(Require(con, "inspection_rules", "rule_id", ruleId));
            }));
        });

        Get("/inspection-rules", c =>
        {
            var partNo = Q.Str(c, "part_no");
            var activeOnly = Q.Bool(c, "active_only", true);
            var clauses = new List<string>(); var args = new List<object?>();
            if (!string.IsNullOrEmpty(partNo)) { clauses.Add("part_no=?"); args.Add(partNo); }
            if (activeOnly) clauses.Add("is_active=1");
            var where = clauses.Count > 0 ? " WHERE " + string.Join(" AND ", clauses) : "";
            return new JsonResult(200, db.Read(con =>
                con.All("SELECT * FROM inspection_rules" + where + " ORDER BY part_no,version DESC", args.ToArray()).Select(DecodeRule).ToList()));
        });

        Get("/inspection-rules/{rule_id}", c => new JsonResult(200, db.Read(con => DecodeRule(Require(con, "inspection_rules", "rule_id", Rv(c, "rule_id"))))));

        // ---------- inspections ----------
        Post("/inspections", async c =>
        {
            var b = await B.ReadAsync(c);
            var inspectionId = b.Str("inspection_id", id: true)!;
            var productId = b.Str("product_id", id: true)!;
            var ruleId = b.Str("rule_id", id: true)!;
            b.Finish();
            var user = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                var prior = con.One("SELECT * FROM inspections WHERE inspection_id=?", inspectionId);
                if (prior != null)
                {
                    if ((string?)prior["product_id"] != productId || (string?)prior["rule_id"] != ruleId)
                        throw new ApiEx(409, "inspection_id is already used with different data");
                    return Detail(con, inspectionId);
                }
                var product = Require(con, "products", "product_id", productId);
                var rule = Require(con, "inspection_rules", "rule_id", ruleId);
                if (!Truthy(rule["is_active"])) throw new ApiEx(409, "Cannot start using an inactive rule");
                if (Truthy(rule["hole_required"]) && (rule["hole_min_mm"] == null || rule["hole_max_mm"] == null))
                    throw new ApiEx(409, "Required hole size limits are not configured");
                var ps = (string?)product["process_status"];
                if (ps != "INPUT" && ps != "INSPECTED") throw new ApiEx(409, "Product is not available for inspection");
                if (con.One("SELECT 1 FROM inspections WHERE product_id=? AND final_result='PENDING'", productId) != null)
                    throw new ApiEx(409, "Product already has a pending inspection");
                con.Exec("INSERT INTO inspections(inspection_id,product_id,rule_id) VALUES (?,?,?)", inspectionId, productId, ruleId);
                if (user != null) con.Exec("UPDATE inspections SET operator_id=? WHERE inspection_id=?", user["user_id"], inspectionId);
                con.Exec("UPDATE products SET process_status='INSPECTING' WHERE product_id=?", productId);
                Sec.RecordEvent(con, "INSPECTION_STARTED", inspectionId, user, new Row { ["product_id"] = productId });
                return Detail(con, inspectionId);
            }));
        });

        // one measurement item -> (outcome, defect)
        (string, string?) Evaluate(Row rule, string code, double? value, string? failure)
        {
            if (failure != null) return ("FAILED", null);
            bool ok; string defect;
            switch (code)
            {
                case "HOLE_PRESENT":
                    ok = value == Convert.ToInt64(rule["hole_required"]);
                    defect = Truthy(rule["hole_required"]) ? "HOLE_MISSING" : "UNEXPECTED_HOLE"; break;
                case "HOLE_SIZE":
                    ok = D(rule["hole_min_mm"]) <= value && value <= D(rule["hole_max_mm"]); defect = "HOLE_SIZE_OUT_OF_RANGE"; break;
                case "TOOTH_COUNT":
                    ok = value == Convert.ToInt64(rule["expected_tooth_count"]); defect = "TOOTH_COUNT_MISMATCH"; break;
                case "THICKNESS":
                    ok = D(rule["thickness_min_mm"]) <= value && value <= D(rule["thickness_max_mm"]); defect = "THICKNESS_OUT_OF_RANGE"; break;
                default:
                    {
                        using var doc = JsonDocument.Parse((string)rule["foreign_object_rule_json"]!);
                        var root = doc.RootElement;
                        foreach (var p in root.EnumerateObject())
                            if (p.Name != "max_count") throw new ApiEx(409, "Unsupported foreign object rule; configure max_count");
                        long threshold = 0;
                        if (root.TryGetProperty("max_count", out var mc))
                        {
                            if (mc.ValueKind != JsonValueKind.Number || !mc.TryGetInt64(out threshold) || threshold < 0 || mc.GetRawText().Contains('.'))
                                throw new ApiEx(409, "Invalid foreign object count threshold");
                        }
                        ok = value <= threshold; defect = "FOREIGN_OBJECT"; break;
                    }
            }
            return ok ? ("OK", null) : ("NG", defect);
        }

        Put("/inspections/{inspection_id}/results", async c =>
        {
            var inspectionId = Rv(c, "inspection_id");
            var b = await B.ReadAsync(c);
            var arr = b.Arr("measurements", 1, 5);
            var list = new List<(string Code, double? Value, string Unit, string? Failure)>();
            if (arr != null)
            {
                int idx = 0;
                foreach (var el in arr.Value.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object)
                    {
                        b.AddError("model_attributes_type", "measurements", "Input should be a valid dictionary or object to extract fields from", el); idx++; continue;
                    }
                    var m = b.Child(el, idx++);
                    var code = m.Lit("item_code", Items);
                    var value = m.Num("measured_value", required: false, min: 0, nullable: true);
                    var unit = m.Str("unit");
                    var failure = m.Str("failure_reason", required: false, min: 1, max: 1000, nullable: true);
                    m.Finish(() =>
                    {
                        if (unit != Units[code!]) return $"{code} unit must be {Units[code!]}";
                        if (failure != null) { if (value != null) return "Failed measurement must use null measured_value"; }
                        else if (value == null) return "measured_value or failure_reason is required";
                        if (value != null)
                        {
                            if (code == "HOLE_PRESENT" && value != 0 && value != 1) return "HOLE_PRESENT must be 0 or 1";
                            if ((code == "TOOTH_COUNT" || code == "FOREIGN_OBJECT") && value != Math.Floor(value.Value)) return "Counts must be whole numbers";
                        }
                        return null;
                    });
                    b.Merge(m);
                    list.Add((code ?? "", value, unit ?? "", failure));
                }
            }
            b.Finish(() =>
            {
                var codes = list.Select(x => x.Code).ToList();
                return codes.Count != codes.Distinct().Count() ? "Duplicate measurement item" : null;
            });
            var user = User(c);
            return new JsonResult(200, db.Write(con =>
            {
                var record = Require(con, "inspections", "inspection_id", inspectionId);
                var rule = Require(con, "inspection_rules", "rule_id", record["rule_id"]);
                var codes = list.Select(m => m.Code).ToHashSet();
                var required = Truthy(rule["hole_required"]) ? Items.ToHashSet() : Items.Where(i => i != "HOLE_SIZE").ToHashSet();
                if (!codes.SetEquals(required))
                    throw new ApiEx(422, $"Required measurement items: [{string.Join(", ", required.OrderBy(x => x, StringComparer.Ordinal).Select(x => "'" + x + "'"))}]; report a failure explicitly when unavailable");
                if ((string?)record["final_result"] != "PENDING")
                {
                    var saved = con.All("SELECT * FROM inspection_results WHERE inspection_id=?", inspectionId)
                        .ToDictionary(r => (string)r["item_code"]!, r => (r["measured_value"] == null ? (double?)null : D(r["measured_value"]), (string?)r["unit"], (string?)r["failure_reason"]));
                    var incoming = list.ToDictionary(m => m.Code, m => (m.Value, (string?)m.Unit, m.Failure));
                    bool same = saved.Count == incoming.Count && saved.All(kv => incoming.TryGetValue(kv.Key, out var o) && o.Equals(kv.Value));
                    if (!same) throw new ApiEx(409, "Completed inspection cannot be overwritten; create a new inspection_id");
                    return Detail(con, inspectionId);
                }
                var outcomes = new List<string>(); var failures = new List<string>();
                foreach (var m in list)
                {
                    var (outcome, defect) = Evaluate(rule, m.Code, m.Value, m.Failure);
                    outcomes.Add(outcome);
                    if (m.Failure != null) failures.Add($"{m.Code}: {m.Failure}");
                    con.Exec("INSERT INTO inspection_results(inspection_id,item_code,measured_value,unit,result,failure_reason) VALUES (?,?,?,?,?,?)",
                        inspectionId, m.Code, m.Value, m.Unit, outcome, m.Failure);
                    if (defect != null) con.Exec("INSERT INTO defects(inspection_id,defect_code) VALUES (?,?)", inspectionId, defect);
                }
                var final = outcomes.Contains("FAILED") ? "FAILED" : outcomes.Contains("NG") ? "NG" : "OK";
                con.Exec("UPDATE inspections SET final_result=?,finished_at=?,failure_reason=? WHERE inspection_id=?",
                    final, Sec.UtcNow(), failures.Count > 0 ? string.Join("; ", failures) : null, inspectionId);
                con.Exec("UPDATE products SET process_status='INSPECTED' WHERE product_id=?", record["product_id"]);
                Sec.RecordEvent(con, "INSPECTION_COMPLETED", inspectionId, user, new Row { ["product_id"] = record["product_id"], ["final_result"] = final });
                return Detail(con, inspectionId);
            }));
        });

        Get("/inspections", c =>
        {
            var productId = Q.Str(c, "product_id");
            var qr = Q.Int(c, "qr_number", null, 1, 6);
            var finalResult = Q.Lit(c, "final_result", new[] { "PENDING", "OK", "NG", "FAILED" });
            var defectCode = Q.Str(c, "defect_code");
            var from = Q.Date(c, "date_from");
            var to = Q.Date(c, "date_to");
            var limit = Q.Int(c, "limit", 50, 1, 200)!.Value;
            var offset = Q.Int(c, "offset", 0, 0)!.Value;
            var clauses = new List<string>(); var args = new List<object?>();
            if (productId != null) { clauses.Add("i.product_id=?"); args.Add(productId); }
            if (qr != null) { clauses.Add("p.qr_number=?"); args.Add(qr); }
            if (finalResult != null) { clauses.Add("i.final_result=?"); args.Add(finalResult); }
            foreach (var (dt, symbol) in new[] { (from, ">="), (to, "<=") })
            {
                if (dt != null)
                {
                    if (!dt.Value.Aware) throw new ApiEx(422, "Use timezone-aware dates, e.g. 2026-11-10T00:00:00+09:00");
                    clauses.Add("i.started_at" + symbol + "?");
                    args.Add(Q.Utc(dt.Value.At));
                }
            }
            if (from != null && to != null && from.Value.At > to.Value.At) throw new ApiEx(422, "date_from must be <= date_to");
            if (!string.IsNullOrEmpty(defectCode))
            {
                clauses.Add("EXISTS (SELECT 1 FROM defects d WHERE d.inspection_id=i.inspection_id AND d.defect_code=?)");
                args.Add(defectCode);
            }
            var query = " FROM inspections i JOIN products p ON p.product_id=i.product_id";
            if (clauses.Count > 0) query += " WHERE " + string.Join(" AND ", clauses);
            return new JsonResult(200, db.Read(con =>
            {
                var total = con.Count("SELECT count(*)" + query, args.ToArray());
                var rows = con.All("SELECT i.*,p.qr_number" + query + " ORDER BY i.started_at DESC,i.inspection_id LIMIT ? OFFSET ?", args.Append(limit).Append(offset).ToArray());
                return new Row { ["total"] = total, ["items"] = rows };
            }));
        });

        Get("/inspections/{inspection_id}", c => new JsonResult(200, db.Read(con => Detail(con, Rv(c, "inspection_id")))));

        // ---------- images ----------
        Post("/inspections/{inspection_id}/images", async c =>
        {
            var inspectionId = Rv(c, "inspection_id");
            var imageType = Q.Lit(c, "image_type", new[] { "ORIGINAL", "ANNOTATED", "ALIGNED" }, required: true);
            var cameraId = Q.Str(c, "camera_id");
            var imageId = Q.Str(c, "image_id", id: true);
            IFormFile? file = null;
            if (c.Request.HasFormContentType)
            {
                var form = await c.Request.ReadFormAsync();
                file = form.Files.GetFile("file");
            }
            if (file == null)
                throw new ApiEx(422, new List<object> { B.Err("missing", new object[] { "body", "file" }, "Field required", null) });
            var user = User(c);
            db.Read(con =>
            {
                Require(con, "inspections", "inspection_id", inspectionId);
                if (!string.IsNullOrEmpty(cameraId)) Require(con, "devices", "device_id", cameraId);
                return 0;
            });
            byte[] data;
            using (var ms = new MemoryStream())
            {
                using var s = file.OpenReadStream();
                var buf = new byte[81920]; int read; long total = 0;
                while ((read = await s.ReadAsync(buf)) > 0)
                {
                    total += read; ms.Write(buf, 0, read);
                    if (total > MaxImage) throw new ApiEx(413, "Maximum image size is 10 MiB");
                }
                data = ms.ToArray();
            }
            var info = ImageInfo.Read(data);
            if (info == null) throw new ApiEx(422, "Invalid image file");
            var (kind, width, height) = info.Value;
            if ((long)width * height > 25_000_000) throw new ApiEx(422, "Use PNG/JPEG up to 25 million pixels");
            Directory.CreateDirectory(cfg.ImageDir);
            imageId ??= "IMG-" + Guid.NewGuid().ToString("N");
            var target = System.IO.Path.Combine(cfg.ImageDir, "IMGFILE-" + Guid.NewGuid().ToString("N") + (kind == "PNG" ? ".png" : ".jpg"));
            try
            {
                return new JsonResult(201, db.Write(con =>
                {
                    var previous = con.One("SELECT * FROM inspection_images WHERE image_id=?", imageId);
                    if (previous != null)
                    {
                        var priorPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(cfg.ImageDir, (string)previous["file_path"]!));
                        bool sameMeta = (string?)previous["inspection_id"] == inspectionId && (string?)previous["image_type"] == imageType
                            && (string?)previous["camera_id"] == (string.IsNullOrEmpty(cameraId) ? null : cameraId);
                        if (!sameMeta || !IsInside(cfg.ImageDir, priorPath) || !File.Exists(priorPath) || !File.ReadAllBytes(priorPath).AsSpan().SequenceEqual(data))
                            throw new ApiEx(409, "image_id already exists with different or missing data");
                        var res = new Row(previous) { ["download_url"] = $"/images/{imageId}" };
                        return res;
                    }
                    File.WriteAllBytes(target, data);
                    con.Exec(@"INSERT INTO inspection_images(image_id,inspection_id,image_type,file_path,storage_status,
                        camera_id,width_px,height_px) VALUES (?,?,?,?,'READY',?,?,?)",
                        imageId, inspectionId, imageType, System.IO.Path.GetFileName(target), string.IsNullOrEmpty(cameraId) ? null : cameraId, width, height);
                    var row = Require(con, "inspection_images", "image_id", imageId);
                    Sec.RecordEvent(con, "IMAGE_STORED", imageId!, user, new Row { ["inspection_id"] = inspectionId });
                    row["download_url"] = $"/images/{imageId}";
                    return row;
                }));
            }
            catch
            {
                try { File.Delete(target); } catch { }
                throw;
            }
        });

        app.MapGet("/images/{image_id}", (HttpContext c) =>
        {
            var record = db.Read(con => Require(con, "inspection_images", "image_id", Rv(c, "image_id")));
            var target = System.IO.Path.GetFullPath(System.IO.Path.Combine(cfg.ImageDir, (string)record["file_path"]!));
            if (!IsInside(cfg.ImageDir, target) || !File.Exists(target)) throw new ApiEx(404, "Image file unavailable");
            var type = target.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            return Results.File(target, type);
        });

        // ---------- devices ----------
        Post("/devices", async c =>
        {
            var b = await B.ReadAsync(c);
            var id = b.Str("device_id", id: true);
            var name = b.Str("name", min: 1, max: 100);
            var type = b.Str("device_type", min: 1, max: 50);
            b.Finish();
            var user = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                con.Exec("INSERT INTO devices(device_id,name,device_type) VALUES (?,?,?)", id, name, type);
                Sec.RecordEvent(con, "DEVICE_REGISTERED", id!, user);
                return Require(con, "devices", "device_id", id);
            }));
        });

        Get("/devices", c => new JsonResult(200, db.Read(con => con.All("SELECT * FROM devices ORDER BY device_id"))));

        Patch("/devices/{device_id}/status", async c =>
        {
            var deviceId = Rv(c, "device_id");
            var b = await B.ReadAsync(c);
            var conn = b.Lit("connection_status", new[] { "ONLINE", "OFFLINE", "UNKNOWN" });
            var op = b.Str("operating_status", min: 1, max: 50);
            b.Finish();
            var user = User(c);
            return new JsonResult(200, db.Write(con =>
            {
                Require(con, "devices", "device_id", deviceId);
                con.Exec("UPDATE devices SET connection_status=?,operating_status=?,last_seen_at=? WHERE device_id=?", conn, op, Sec.UtcNow(), deviceId);
                Sec.RecordEvent(con, "DEVICE_REPORTED", deviceId, user, new Row { ["connection_status"] = conn, ["operating_status"] = op });
                return Require(con, "devices", "device_id", deviceId);
            }));
        });

        // ---------- errors ----------
        Post("/errors", async c =>
        {
            var b = await B.ReadAsync(c);
            var errorId = b.Str("error_id", id: true);
            var deviceId = b.Str("device_id", required: false, nullable: true);
            var productId = b.Str("product_id", required: false, nullable: true);
            var commandId = b.Str("command_id", required: false, nullable: true);
            var code = b.Str("error_code", min: 1, max: 80);
            var severity = b.Lit("severity", new[] { "INFO", "WARNING", "ERROR", "CRITICAL" }, required: false, def: "ERROR");
            var description = b.Str("description", min: 1, max: 2000);
            var occurredAt = b.Str("occurred_at", required: false, nullable: true, max: 19);   // v5: time the PC saw the problem (UTC 'YYYY-MM-DD HH:MM:SS')
            b.Finish();
            if (occurredAt != null && !WorkLog.TryTime(occurredAt, out _))
                throw new ApiEx(422, new List<object> { B.Err("value_error", new object[] { "body", "occurred_at" }, "Value error, use UTC time like 2026-11-24 01:08:53", occurredAt) });
            var user = User(c);
            return new JsonResult(201, db.Write(con =>
            {
                // v5: same ID + same content = the stored row again (safe to resend); same ID + other content = 409
                var old = con.One("SELECT * FROM error_logs WHERE error_id=?", errorId);
                if (old != null)
                {
                    bool same = Equals(old["device_id"], deviceId) && Equals(old["product_id"], productId) && Equals(old["command_id"], commandId)
                        && Equals(old["error_code"], code) && Equals(old["severity"], severity) && Equals(old["description"], description)
                        && (occurredAt == null || Equals(old["occurred_at"], occurredAt));
                    if (!same) throw new ApiEx(409, "Error ID reused with different data");
                    return old;
                }
                con.Exec(@"INSERT INTO error_logs(error_id,device_id,product_id,command_id,error_code,severity,description,occurred_at)
                    VALUES (?,?,?,?,?,?,?,COALESCE(?,CURRENT_TIMESTAMP))", errorId, deviceId, productId, commandId, code, severity, description, occurredAt);
                Sec.RecordEvent(con, "ERROR_RECORDED", errorId!, user, new Row { ["device_id"] = deviceId, ["error_code"] = code });
                return Require(con, "error_logs", "error_id", errorId);
            }));
        });

        Get("/errors", c =>
        {
            var unresolved = Q.Bool(c, "unresolved_only", false);
            var limit = Q.Int(c, "limit", 50, 1, 200)!.Value;
            var offset = Q.Int(c, "offset", 0, 0)!.Value;
            var where = unresolved ? " WHERE resolved_at IS NULL" : "";
            return new JsonResult(200, db.Read(con => con.All("SELECT * FROM error_logs" + where + " ORDER BY occurred_at DESC,error_id LIMIT ? OFFSET ?", limit, offset)));
        });

        Patch("/errors/{error_id}/resolve", async c =>
        {
            var errorId = Rv(c, "error_id");
            var b = await B.ReadAsync(c);
            var resolution = b.Str("resolution", min: 1, max: 2000);
            var resolvedAt = b.Str("resolved_at", required: false, nullable: true, max: 19);   // v5: time the PC saw it fixed
            b.Finish();
            if (resolvedAt != null && !WorkLog.TryTime(resolvedAt, out _))
                throw new ApiEx(422, new List<object> { B.Err("value_error", new object[] { "body", "resolved_at" }, "Value error, use UTC time like 2026-11-24 01:08:53", resolvedAt) });
            var user = User(c);
            return new JsonResult(200, db.Write(con =>
            {
                var prior = Require(con, "error_logs", "error_id", errorId);
                if (prior["resolved_at"] != null)
                {
                    if ((string?)prior["resolution"] != resolution) throw new ApiEx(409, "Error was already resolved");
                    return prior;
                }
                if (resolvedAt != null && string.CompareOrdinal(resolvedAt, (string)prior["occurred_at"]!) < 0)
                    throw new ApiEx(422, new List<object> { B.Err("value_error", new object[] { "body", "resolved_at" }, "Value error, resolved_at is before occurred_at", resolvedAt) });
                con.Exec("UPDATE error_logs SET resolved_at=?,resolution=? WHERE error_id=?", resolvedAt ?? Sec.UtcNow(), resolution, errorId);
                if (user != null) con.Exec("UPDATE error_logs SET resolved_by=? WHERE error_id=?", user["user_id"], errorId);
                Sec.RecordEvent(con, "ERROR_RESOLVED", errorId, user);
                return Require(con, "error_logs", "error_id", errorId);
            }));
        });

        // ---------- statistics ----------
        Get("/statistics", c => new JsonResult(200, db.Read(con =>
        {
            var counts = con.All("SELECT final_result,count(*) n FROM inspections GROUP BY final_result")
                .ToDictionary(r => (string)r["final_result"]!, r => Convert.ToInt64(r["n"]));
            long g(string k) => counts.TryGetValue(k, out var v) ? v : 0;
            long ok = g("OK"), ng = g("NG");
            var defects = con.All("SELECT defect_code,count(*) AS occurrence_count,count(DISTINCT inspection_id) AS inspection_count FROM defects GROUP BY defect_code");
            return new Row
            {
                ["scope"] = "all_time_inspection_attempts", ["total"] = counts.Values.Sum(), ["ok"] = ok, ["ng"] = ng,
                ["failed"] = g("FAILED"), ["pending"] = g("PENDING"),
                ["ng_rate"] = ok + ng > 0 ? (double)ng / (ok + ng) : null, ["ng_rate_denominator"] = ok + ng,
                ["defects"] = defects,
            };
        })));
    }

    public static bool IsInside(string root, string path)
    {
        var r = System.IO.Path.GetFullPath(root).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        return System.IO.Path.GetFullPath(path).StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }
}
