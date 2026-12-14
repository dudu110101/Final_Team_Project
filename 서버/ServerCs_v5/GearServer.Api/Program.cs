// Gear central server (C# / ASP.NET Core). Same API, database and behaviour as the Python server in ..\Server.
// No physical motion control is performed here.
using System.Text.Json;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.FileProviders;

namespace GearServer;

public static class Program
{
    // ServerCs folder (where server_config.json lives): walk up from the exe until it is found.
    static string FindRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "server_config.json")) && Directory.Exists(Path.Combine(dir.FullName, "GearServer.Api")))
                    return dir.FullName;
                if (File.Exists(Path.Combine(dir.FullName, "server_config.json")) && !Directory.Exists(Path.Combine(dir.FullName, "GearServer.Api")) && dir.FullName == start.TrimEnd('\\', '/'))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return AppContext.BaseDirectory;
    }

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);   // log file is read as UTF-8 by the manager window
        var root = FindRoot();
        JsonElement config = default;
        var configPath = Path.Combine(root, "server_config.json");
        if (File.Exists(configPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            config = doc.RootElement.Clone();
        }
        string CfgStr(string name, string def) => config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : def;
        bool CfgBool(string name, bool def) => config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : def;
        int CfgInt(string name, int def) => config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : def;

        string Rel(string p) => Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(root, p));
        var envAuth = Environment.GetEnvironmentVariable("GEAR_REQUIRE_AUTH");
        var cfg = new Settings
        {
            DbPath = Rel(Environment.GetEnvironmentVariable("GEAR_DB_PATH") ?? CfgStr("db_path", @"..\DB\gear_inspection.db")),
            ImageDir = Rel(Environment.GetEnvironmentVariable("GEAR_IMAGE_DIR") ?? Path.Combine("data", "images")),
            BackupDir = Rel(Environment.GetEnvironmentVariable("GEAR_BACKUP_DIR") ?? Path.Combine("data", "backups")),
            LogDir = Rel(Environment.GetEnvironmentVariable("GEAR_LOG_DIR") ?? "logs"),
            ArchiveDir = Rel(Environment.GetEnvironmentVariable("GEAR_WORKLOG_ARCHIVE_DIR") ?? Path.Combine("data", "worklog_archive")),
            WorklogRetentionHours = double.TryParse(Environment.GetEnvironmentVariable("GEAR_WORKLOG_RETENTION_HOURS"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var keepHours) && keepHours >= 0
                ? keepHours : config.ValueKind == JsonValueKind.Object && config.TryGetProperty("worklog_retention_hours", out var rh) && rh.ValueKind == JsonValueKind.Number ? rh.GetDouble() : 0,
            WorklogCleanupSeconds = int.TryParse(Environment.GetEnvironmentVariable("GEAR_WORKLOG_CLEANUP_SECONDS"), out var cleanSec) && cleanSec > 0 ? cleanSec : CfgInt("worklog_cleanup_minutes", 30) * 60,
            RequireAuth = envAuth != null ? envAuth == "1" : CfgBool("require_authentication", true),
            // environment variable first, then server_config.json "advertised_url"; empty = fall back to the built-in default text
            AdvertisedUrl = Environment.GetEnvironmentVariable("GEAR_ADVERTISED_URL") ?? CfgStr("advertised_url", ""),
            HeartbeatTimeoutSeconds = int.TryParse(Environment.GetEnvironmentVariable("GEAR_HEARTBEAT_TIMEOUT"), out var hbTimeout) && hbTimeout > 0 ? hbTimeout : CfgInt("heartbeat_timeout_seconds", 30),
            HeartbeatCheckSeconds = int.TryParse(Environment.GetEnvironmentVariable("GEAR_HEARTBEAT_CHECK"), out var hbCheck) && hbCheck > 0 ? hbCheck : CfgInt("heartbeat_check_seconds", 5),
        };
        var adminCandidates = new[]
        {
            Environment.GetEnvironmentVariable("GEAR_ADMIN_DIR"),
            CfgStr("admin_dir", ""),
            Path.Combine("..", "Server", "mobile_admin"),
            "mobile_admin",
        };
        foreach (var cand in adminCandidates)
        {
            if (string.IsNullOrEmpty(cand)) continue;
            var full = Rel(cand);
            if (Directory.Exists(full)) { cfg.AdminDir = full; break; }
        }

        var db = new Db(cfg.DbPath);

        // Startup check for schema v4 (DB_테이블_정리_v4): the DB must already be v4 (made by DB\v4_copy\migrate_v3_to_v4.py).
        // The old idempotent migrations are NOT run: they would set user_version back to 2/3.
        try
        {
            using var con = db.Open();
            var version = con.Count("PRAGMA user_version");
            if (version != 5) throw new InvalidOperationException($"Expected schema v5 database, found v{version}; run DB\\v5_copy\\migrate_v4_to_v5.py on a copy first");
            foreach (var table in new[] { "users", "fingerprints", "device_credentials", "auth_sessions", "server_events", "backup_runs", "qr_events",
                "products", "inspection_rules", "inspections", "inspection_results", "inspection_images", "defects", "devices", "error_logs",
                "device_recovery_events", "work_jobs" })
                con.Scalar($"SELECT 1 FROM {table} LIMIT 1");
            // connection recovery columns (v4) and the v5 work log columns (DB\v5_copy\migrate_v4_to_v5.py)
            con.Scalar("SELECT recovery_state,retry_count,last_error,outage_started_at,heartbeat_enabled,status_detail_json,link_info_json FROM devices LIMIT 1");
            con.Scalar("SELECT station,job_id,job_seq,event_type,occurred_at,detail_json FROM qr_events LIMIT 1");
            // CAM2 inspection records and photos: tables added next to the v5 schema (created once, nothing else changes)
            db.Write(c => c.Exec(Cam2.Schema));
db.Write(c => { Cam2.Migrate(c); return 0; });
            // AGV 2 runs with four stage times (same way)
            db.Write(c => c.Exec(Agv.Schema));
        }
        catch (Exception e) when (e is SqliteException or InvalidOperationException)
        {
            Console.Error.WriteLine("Startup failed: " + e.Message + "\nDatabase: " + cfg.DbPath);
            return 1;
        }
        Directory.CreateDirectory(cfg.ImageDir);

        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 64L * 1024 * 1024);
        if (!args.Any(a => a.StartsWith("--urls")) && Environment.GetEnvironmentVariable("ASPNETCORE_URLS") == null)
        {
            var host = CfgStr("default_bind_host", "0.0.0.0");
            builder.WebHost.UseUrls($"http://{host}:{CfgInt("default_port", 8002)}");
        }

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

        // v5: one log line for every login and for every refused write of the worker PC (/pc-events, /errors, heartbeat), with the caller's address.
        // Without it a PC that cannot get in (401, 404, 409, 422) leaves no trace on the server.
        app.Use(async (c, next) =>
        {
            await next();
            var path = c.Request.Path.Value ?? "";
            bool watched = c.Request.Method == "POST" && (path == "/auth/login" || path.StartsWith("/pc-events", StringComparison.Ordinal)
                || path.StartsWith("/errors", StringComparison.Ordinal) || path.EndsWith("/heartbeat", StringComparison.Ordinal));
            if (watched && (path == "/auth/login" || c.Response.StatusCode >= 300))
                Console.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z {c.Request.Method} {path} -> {c.Response.StatusCode} from {c.Connection.RemoteIpAddress}");
        });

        // Error handling + identity (login) check, in front of every route.
        app.Use(async (c, next) =>
        {
            try
            {
                if (cfg.AdminDir != null && c.Request.Path.Value == "/admin") { c.Response.Redirect("/admin/", false, true); return; }   // 307, like Starlette's mount
                await Central.Identity(c, () => next(), db, cfg);
            }
            catch (ApiEx e)
            {
                if (c.Response.HasStarted) throw;
                c.Response.Clear();
                if (e.Headers != null) foreach (var h in e.Headers) c.Response.Headers[h.Key] = h.Value;
                await new JsonResult(e.Status, new Dictionary<string, object?> { ["detail"] = e.Detail }).ExecuteAsync(c);
            }
            catch (SqliteException e) when (!c.Response.HasStarted)
            {
                c.Response.Clear();
                if (e.SqliteErrorCode == 19)   // constraint (duplicate ID, bad reference)
                    await new JsonResult(409, new Dictionary<string, object?> { ["detail"] = "Duplicate ID or invalid data relationship" }).ExecuteAsync(c);
                else
                {
                    app.Logger.LogError(e, "Database operation failed");
                    await new JsonResult(503, new Dictionary<string, object?> { ["detail"] = "Database unavailable; retry after checking server status" }).ExecuteAsync(c);
                }
            }
        });

        if (cfg.AdminDir != null)
        {
            // Phone admin app: static files only, served read-only from the web app folder.
            var types = new FileExtensionContentTypeProvider();
            types.Mappings[".webmanifest"] = "application/manifest+json";
            var files = new PhysicalFileProvider(cfg.AdminDir);
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files, RequestPath = "/admin" });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = files, RequestPath = "/admin", ContentTypeProvider = types, ServeUnknownFileTypes = false,
                OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache" });   // the phone app must always check for a newer screen
        }

        app.UseRouting();   // after the static files so /admin/ is served from the folder

        Core.Map(app, db, cfg);
        Central.Map(app, db, cfg);
        Recovery.Map(app, db, cfg);
        WorkLog.Map(app, db, cfg);
        Cam2.Map(app, db, cfg);
        Agv.Map(app, db);

        if (cfg.AdminDir != null)
        {
            // Opening the bare server address on a phone lands on the admin app.
            app.MapGet("/", () => Results.Redirect("/admin/", false, true));
        }

        // Unknown routes: FastAPI answers {"detail":"Not Found"}.
        // A known path with the wrong method answers 405 {"detail":"Method Not Allowed"}.
        List<(Microsoft.AspNetCore.Routing.Template.TemplateMatcher M, HashSet<string> Methods)>? known = null;
        app.MapFallback(async c =>
        {
            known ??= ((IEndpointRouteBuilder)app).DataSources.SelectMany(ds => ds.Endpoints).OfType<RouteEndpoint>()
                .Where(e => e.RoutePattern.RawText != null && !e.RoutePattern.RawText.Contains('*'))
                .Select(e => (new Microsoft.AspNetCore.Routing.Template.TemplateMatcher(Microsoft.AspNetCore.Routing.Template.TemplateParser.Parse(e.RoutePattern.RawText!), new Microsoft.AspNetCore.Routing.RouteValueDictionary()),
                    (e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? new List<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase)))
                .ToList();
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (m, methods) in known)
                if (m.TryMatch(c.Request.Path, new Microsoft.AspNetCore.Routing.RouteValueDictionary())) foreach (var x in methods) allowed.Add(x);
            if (allowed.Count > 0 && !allowed.Contains(c.Request.Method))
            {
                c.Response.Headers["Allow"] = string.Join(", ", allowed.OrderBy(x => x));
                await new JsonResult(405, new Dictionary<string, object?> { ["detail"] = "Method Not Allowed" }).ExecuteAsync(c);
                return;
            }
            await new JsonResult(404, new Dictionary<string, object?> { ["detail"] = "Not Found" }).ExecuteAsync(c);
        });

        Console.WriteLine($"Gear central server (C#) - database {cfg.DbPath}");
        Console.WriteLine($"authentication required: {cfg.RequireAuth}; web app: {cfg.AdminDir ?? "(not found)"}");
        _ = Task.Run(() => Recovery.Monitor(db, cfg, app.Lifetime.ApplicationStopping));
        _ = Task.Run(() => WorkLogCleanup.Loop(db, cfg, app.Lifetime.ApplicationStopping));
        Console.WriteLine($"heartbeat watching: timeout {cfg.HeartbeatTimeoutSeconds} s, check every {cfg.HeartbeatCheckSeconds} s");
        await app.RunAsync();
        return 0;
    }
}
