// CAM2 inspection records of the worker PC (upper appearance + side height) and their photos.
//  - The PC already sends CAM2_TOP / CAM2_SIDE / CAM2_FINAL as old style /pc-events (stage 검사, JSON in message).
//    WorkLog.Store calls Apply in the same transaction, which keeps ONE row per gear in cam2_inspections.
//  - POST /cam2/images stores a photo; it may arrive before or after the events, so it is linked by
//    product_id (upper camera) or side_event_id (side camera, the final event names it).
// The server records the PC's own judgement; it does not judge again. These tables are added next to the existing
// schema (user_version stays 5) and are never removed by the work log cleanup.
using System.Globalization;
using System.Text.Json;

namespace GearServer;

using Row = Dictionary<string, object?>;

public static class Cam2
{
    public const string Schema = @"
CREATE TABLE IF NOT EXISTS cam2_inspections(
    device_id TEXT NOT NULL REFERENCES devices(device_id),
    product_id TEXT NOT NULL,
    captured_at TEXT NOT NULL,
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    finished_at TEXT,
    final_result TEXT NOT NULL DEFAULT 'PENDING' CHECK (final_result IN ('PENDING','OK','NG')),
    appearance TEXT,
    qr_status TEXT,
    qr_number INTEGER,
    teeth_count INTEGER,
    diameter_mm REAL,
    diameter_status TEXT,
    contamination_status TEXT,
    appearance_reason TEXT,
    height_status TEXT,
    height_mm REAL,
    height_note TEXT,
    side_event_id TEXT,
    reason TEXT,
    display_id TEXT,
    PRIMARY KEY (device_id, product_id)
);
CREATE INDEX IF NOT EXISTS ix_cam2_inspections_captured ON cam2_inspections(captured_at);
CREATE TABLE IF NOT EXISTS cam2_side_readings(
    event_id TEXT PRIMARY KEY,
    device_id TEXT NOT NULL REFERENCES devices(device_id),
    occurred_at TEXT NOT NULL,
    height_status TEXT,
    height_mm REAL,
    received_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);
CREATE TABLE IF NOT EXISTS cam2_images(
    image_id TEXT PRIMARY KEY,
    device_id TEXT NOT NULL REFERENCES devices(device_id),
    product_id TEXT,
    side_event_id TEXT,
    kind TEXT NOT NULL CHECK (kind IN ('ORIGINAL','ANNOTATED','COLOR','QR','TEETH','SIDE')),
    file_path TEXT NOT NULL,
    width_px INTEGER NOT NULL,
    height_px INTEGER NOT NULL,
    size_bytes INTEGER NOT NULL,
    uploaded_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    CHECK ((product_id IS NULL) <> (side_event_id IS NULL))
);
CREATE INDEX IF NOT EXISTS ix_cam2_images_product ON cam2_images(product_id);
CREATE INDEX IF NOT EXISTS ix_cam2_images_side ON cam2_images(side_event_id);";

    static readonly string[] Kinds = { "ORIGINAL", "ANNOTATED", "COLOR", "QR", "TEETH", "SIDE" };
    const int MaxImage = 10 * 1024 * 1024;

    // The worker PC shows "yyyyMMdd-QR" (or -N001 without a readable QR). Same text here.
    const string QrDisplayId = "strftime('%Y%m%d',captured_at,'localtime')||'-'||printf('%03d',qr_number)";
    const string FillDisplayId = "UPDATE cam2_inspections SET display_id=" + QrDisplayId +
        " WHERE display_id IS NULL AND qr_status='REGISTERED' AND qr_number>=0";

    // adds the column to a database made before it existed and numbers the old QR records
    public static void Migrate(Conn con)
    {
        if (con.One("SELECT 1 AS x FROM pragma_table_info('cam2_inspections') WHERE name='display_id'") == null)
            con.Exec("ALTER TABLE cam2_inspections ADD COLUMN display_id TEXT");
        con.Exec(FillDisplayId);
    }

    static void SetDisplayId(Conn con, string deviceId, string product, string? sent)
    {
        if (sent is { Length: > 0 and <= 40 })
            con.Exec("UPDATE cam2_inspections SET display_id=? WHERE device_id=? AND product_id=?", sent, deviceId, product);
        else
            con.Exec(FillDisplayId + " AND device_id=? AND product_id=?", deviceId, product);
    }

    // ---------- events -> one row per gear ----------
    // A message the server cannot read stays an ordinary event; it is never refused because of this summary.
    public static void Apply(Conn con, string deviceId, string eventId, string message, Row? user)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(message); }
        catch (JsonException) { return; }
        using (doc)
        {
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return;
            string? Text(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            long? Whole(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
            double? Number(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) ? n : null;
            string? Utc(string name) => DateTimeOffset.TryParse(Text(name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at)
                ? at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null;

            var kind = Text("kind");
            if (kind == "CAM2_SIDE")
            {
                con.Exec("INSERT OR IGNORE INTO cam2_side_readings(event_id,device_id,occurred_at,height_status,height_mm) VALUES (?,?,?,?,?)",
                    eventId, deviceId, Utc("occurredAt") ?? Sec.UtcNow(), Text("heightStatus"), Number("heightMm"));
                return;
            }
            if (kind is not ("CAM2_TOP" or "CAM2_FINAL")) return;
            var product = Text("localProductId");
            if (product == null || !Pat.Id.IsMatch(product)) return;
            var now = Sec.UtcNow();

            if (kind == "CAM2_TOP")
            {
                // never overwrites what the final record already said about the height and the verdict
                con.Exec(@"INSERT INTO cam2_inspections(device_id,product_id,captured_at,updated_at,appearance,qr_status,qr_number,
                        teeth_count,diameter_mm,diameter_status,contamination_status,appearance_reason) VALUES (?,?,?,?,?,?,?,?,?,?,?,?)
                    ON CONFLICT(device_id,product_id) DO UPDATE SET captured_at=excluded.captured_at,updated_at=excluded.updated_at,
                        appearance=excluded.appearance,qr_status=excluded.qr_status,qr_number=excluded.qr_number,teeth_count=excluded.teeth_count,
                        diameter_mm=excluded.diameter_mm,diameter_status=excluded.diameter_status,
                        contamination_status=excluded.contamination_status,appearance_reason=excluded.appearance_reason",
                    deviceId, product, Utc("occurredAt") ?? now, now, Text("appearance"), Text("qrStatus"), Whole("qrNumber"),
                    Whole("teethCount"), Number("diameterMm"), Text("diameterStatus"), Text("contaminationStatus"), Text("reason"));
                SetDisplayId(con, deviceId, product, Text("displayProductId"));
                return;
            }

            var verdict = Text("finalResult") is "OK" or "NG" ? Text("finalResult")! : "PENDING";
            var side = Text("sideEventId");
            con.Exec(@"INSERT INTO cam2_inspections(device_id,product_id,captured_at,updated_at,finished_at,final_result,appearance,qr_status,qr_number,
                    height_status,height_mm,height_note,side_event_id,reason) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?)
                ON CONFLICT(device_id,product_id) DO UPDATE SET updated_at=excluded.updated_at,finished_at=excluded.finished_at,
                    final_result=excluded.final_result,appearance=COALESCE(excluded.appearance,appearance),
                    qr_status=COALESCE(excluded.qr_status,qr_status),qr_number=COALESCE(excluded.qr_number,qr_number),
                    height_status=excluded.height_status,height_mm=excluded.height_mm,height_note=excluded.height_note,
                    side_event_id=excluded.side_event_id,reason=excluded.reason",
                deviceId, product, Utc("capturedAt") ?? Utc("occurredAt") ?? now, now, Utc("occurredAt") ?? now, verdict, Text("appearance"),
                Text("qrStatus"), Whole("qrNumber"), Text("heightStatus"), Number("heightMm"), Text("heightNote"),
                side != null && Pat.Id.IsMatch(side) ? side : null, Text("reason"));
            SetDisplayId(con, deviceId, product, Text("displayProductId"));
            Sec.RecordEvent(con, "CAM2_INSPECTION", product, user, new Row { ["device_id"] = deviceId, ["final_result"] = verdict });
        }
    }

    // ---------- reading (phone admin app) ----------
    // CAM2 gears and the records of the old inspection API in one list, counted the same way as the server manager:
    // a gear whose final record has not arrived after 10 minutes counts as FAILED. Two '?' parameters: that cut-off time.
    const string State = @"CASE WHEN c.final_result IN ('OK','NG') THEN c.final_result
            WHEN c.finished_at IS NOT NULL OR c.updated_at<? THEN 'FAILED' ELSE 'PENDING' END";

    const string Records = @"WITH records AS (
        SELECT 'cam2' AS source, c.device_id, c.product_id, COALESCE(c.display_id,c.product_id) AS display_id, NULL AS inspection_id, " + State + @" AS state, c.captured_at AS inspected_at,
            c.finished_at, c.appearance, c.qr_status, c.qr_number, c.height_status, c.height_mm, c.height_note,
            COALESCE(c.reason, c.appearance_reason) AS reason,
            (SELECT count(*) FROM cam2_images i WHERE i.device_id=c.device_id AND (i.product_id=c.product_id OR i.side_event_id=c.side_event_id)) AS photo_count
        FROM cam2_inspections c
        UNION ALL
        SELECT 'legacy', NULL, i.product_id, i.product_id, i.inspection_id, i.final_result, i.started_at, i.finished_at, NULL, NULL, p.qr_number,
            NULL, NULL, NULL, i.failure_reason, 0
        FROM inspections i JOIN products p ON p.product_id=i.product_id) ";

    static string Cutoff() => DateTime.UtcNow.AddMinutes(-10).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    static (List<string> Where, List<object?> Args) Filter(HttpContext c)
    {
        var where = new List<string>();
        var args = new List<object?> { Cutoff() };
        if (Q.Date(c, "date_from") is { } from)
        {
            if (!from.Aware) throw new ApiEx(422, "Use timezone-aware dates, e.g. 2026-11-10T00:00:00+09:00");
            where.Add("inspected_at>=?");
            args.Add(Q.Utc(from.At));
        }
        return (where, args);
    }

    static string Where(List<string> clauses) => clauses.Count > 0 ? " WHERE " + string.Join(" AND ", clauses) : "";

    static void MapReading(WebApplication app, Db db)
    {
        app.MapGet("/inspection-records", (HttpContext c) =>
        {
            var (where, args) = Filter(c);
            if (Q.Lit(c, "state", new[] { "OK", "NG", "PENDING", "FAILED" }) is { } state) { where.Add("state=?"); args.Add(state); }
            if (Q.Int(c, "qr_number", null, 0, 100000) is { } qr) { where.Add("qr_number=?"); args.Add(qr); }
            if (Q.Str(c, "product_id") is { Length: > 0 } product) { where.Add("(instr(lower(product_id), lower(?))>0 OR instr(lower(display_id), lower(?))>0)"); args.Add(product); args.Add(product); }
            var limit = Q.Int(c, "limit", 50, 1, 200)!.Value;
            var offset = Q.Int(c, "offset", 0, 0)!.Value;
            return (IResult)new JsonResult(200, db.Read(con =>
            {
                var total = con.Count(Records + "SELECT count(*) FROM records" + Where(where), args.ToArray());
                var rows = con.All(Records + "SELECT * FROM records" + Where(where) + " ORDER BY inspected_at DESC, product_id LIMIT ? OFFSET ?",
                    args.Append(limit).Append(offset).ToArray());
                return new Row { ["total"] = total, ["items"] = rows };
            }));
        });

        app.MapGet("/inspection-records/summary", (HttpContext c) =>
        {
            var (where, args) = Filter(c);
            return (IResult)new JsonResult(200, db.Read(con =>
            {
                var counts = con.All(Records + "SELECT state,count(*) n FROM records" + Where(where) + " GROUP BY state", args.ToArray())
                    .ToDictionary(r => (string)r["state"]!, r => Convert.ToInt64(r["n"]));
                long Of(string key) => counts.TryGetValue(key, out var n) ? n : 0;
                return new Row { ["total"] = counts.Values.Sum(), ["ok"] = Of("OK"), ["ng"] = Of("NG"), ["pending"] = Of("PENDING"), ["failed"] = Of("FAILED") };
            }));
        });

        // one gear with every measured value and the list of its photos
        app.MapGet("/cam2/inspections/{device_id}/{product_id}", (HttpContext c) =>
        {
            var device = Convert.ToString(c.Request.RouteValues["device_id"], CultureInfo.InvariantCulture);
            var product = Convert.ToString(c.Request.RouteValues["product_id"], CultureInfo.InvariantCulture);
            return (IResult)new JsonResult(200, db.Read(con =>
            {
                var row = con.One("SELECT c.*, " + State + " AS state FROM cam2_inspections c WHERE c.device_id=? AND c.product_id=?",
                    Cutoff(), device, product) ?? throw new ApiEx(404, "cam2_inspections: not found");
                row["images"] = con.All(@"SELECT image_id,kind,width_px,height_px,uploaded_at FROM cam2_images
                    WHERE device_id=? AND (product_id=? OR side_event_id=?) ORDER BY uploaded_at, image_id", device, product, row["side_event_id"]);
                return row;
            }));
        });
    }

    // ---------- photos ----------
    public static void Map(WebApplication app, Db db, Settings cfg)
    {
        MapReading(app, db);

        app.MapPost("/cam2/images", (Delegate)((HttpContext c) => Upload(c, db, cfg)));

        app.MapGet("/cam2/images/{image_id}", (HttpContext c) =>
        {
            var record = db.Read(con => Core.Require(con, "cam2_images", "image_id", Convert.ToString(c.Request.RouteValues["image_id"], CultureInfo.InvariantCulture)));
            var target = Path.GetFullPath(Path.Combine(cfg.ImageDir, (string)record["file_path"]!));
            if (!Core.IsInside(cfg.ImageDir, target) || !File.Exists(target)) throw new ApiEx(404, "Image file unavailable");
            return Results.File(target, target.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg");
        });
    }

    static ApiEx Bad(string name, string message) =>
        new(422, new List<object> { B.Err("value_error", new object[] { "query", name }, message, null) });

    static async Task<IResult> Upload(HttpContext c, Db db, Settings cfg)
    {
        var imageId = Q.Str(c, "image_id", id: true) ?? throw Bad("image_id", "Field required");
        var deviceId = Q.Str(c, "device_id", id: true) ?? throw Bad("device_id", "Field required");
        var kind = Q.Lit(c, "kind", Kinds, required: true)!;
        var product = Q.Str(c, "product_id", id: true);
        var side = Q.Str(c, "side_event_id", id: true);
        if ((product == null) == (side == null) || (kind == "SIDE") != (side != null))
            throw Bad("kind", "SIDE photos need side_event_id, other photos need product_id");

        IFormFile? file = null;
        if (c.Request.HasFormContentType) file = (await c.Request.ReadFormAsync()).Files.GetFile("file");
        if (file == null) throw new ApiEx(422, new List<object> { B.Err("missing", new object[] { "body", "file" }, "Field required", null) });
        if (file.Length > MaxImage) throw new ApiEx(413, "Maximum image size is 10 MiB");
        byte[] data;
        using (var memory = new MemoryStream())
        {
            await file.CopyToAsync(memory);
            data = memory.ToArray();
        }
        var info = ImageInfo.Read(data) ?? throw new ApiEx(422, "Invalid image file");
        db.Read(con => Core.Require(con, "devices", "device_id", deviceId));

        var relative = $"cam2/{DateTime.UtcNow:yyyyMMdd}/{Guid.NewGuid():N}{(info.Kind == "PNG" ? ".png" : ".jpg")}";
        var target = Path.Combine(cfg.ImageDir, relative);
        var user = Core.User(c);
        bool written = false;
        try
        {
            var (status, row) = db.Write(con =>
            {
                var old = con.One("SELECT * FROM cam2_images WHERE image_id=?", imageId);
                if (old != null)
                {
                    var path = Path.GetFullPath(Path.Combine(cfg.ImageDir, (string)old["file_path"]!));
                    if ((string?)old["device_id"] != deviceId || (string?)old["kind"] != kind || (string?)old["product_id"] != product
                        || (string?)old["side_event_id"] != side || !Core.IsInside(cfg.ImageDir, path))
                        throw new ApiEx(409, "image_id already exists with different data");
                    if (File.Exists(path))
                    {
                        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) throw new ApiEx(409, "image_id already exists with different data");
                    }
                    else   // the file was lost: the same photo sent again restores it
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        File.WriteAllBytes(path, data);
                    }
                    return (200, old);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, data);
                written = true;
                con.Exec(@"INSERT INTO cam2_images(image_id,device_id,product_id,side_event_id,kind,file_path,width_px,height_px,size_bytes)
                    VALUES (?,?,?,?,?,?,?,?,?)", imageId, deviceId, product, side, kind, relative, info.Width, info.Height, (long)data.Length);
                Sec.RecordEvent(con, "CAM2_IMAGE_STORED", imageId, user, new Row { ["device_id"] = deviceId, ["kind"] = kind });
                return (201, Core.Require(con, "cam2_images", "image_id", imageId));
            });
            return new JsonResult(status, row);
        }
        catch
        {
            if (written) try { File.Delete(target); } catch (IOException) { }
            throw;
        }
    }
}
