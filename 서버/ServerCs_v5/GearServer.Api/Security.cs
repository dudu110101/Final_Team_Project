// Passwords, bearer sessions, event log. Formats are identical to the Python server so both can use the same database:
//   password_hash = pbkdf2_sha256$600000$<salt hex>$<digest hex>
//   token_hash    = SHA-256 hex of the token, sessions last 8 hours, times are UTC "YYYY-MM-DD HH:MM:SS".
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GearServer;

public static class Sec
{
    public static string UtcNow() => DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string HashPassword(string password)
    {
        if (password.Length < 10 || password.Length > 128) throw new ArgumentException("Password must contain 10 to 128 characters");
        var salt = RandomNumberGenerator.GetBytes(16);
        var digest = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 600000, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2_sha256$600000${Convert.ToHexString(salt).ToLowerInvariant()}${Convert.ToHexString(digest).ToLowerInvariant()}";
    }

    public static bool VerifyPassword(string password, string encoded)
    {
        try
        {
            var parts = encoded.Split('$');
            if (parts.Length != 4 || parts[0] != "pbkdf2_sha256") return false;
            var rounds = int.Parse(parts[1], CultureInfo.InvariantCulture);
            var salt = Convert.FromHexString(parts[2]);
            var expected = Convert.FromHexString(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, rounds, HashAlgorithmName.SHA256, expected.Length == 0 ? 32 : expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or OverflowException) { return false; }
    }

    public static string TokenHash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public static Dictionary<string, object?> IssueSession(Conn con, string userId)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var expires = DateTime.UtcNow.AddHours(8).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        con.Exec("DELETE FROM auth_sessions WHERE expires_at<=?", UtcNow());
        con.Exec("INSERT INTO auth_sessions(token_hash,user_id,expires_at) VALUES (?,?,?)", TokenHash(token), userId, expires);
        return new() { ["access_token"] = token, ["token_type"] = "bearer", ["expires_at_utc"] = expires };
    }

    public static Dictionary<string, object?>? Authenticate(Conn con, string token) =>
        con.One(@"SELECT u.user_id,u.username,u.role FROM auth_sessions s
            JOIN users u ON u.user_id=s.user_id WHERE s.token_hash=? AND s.expires_at>? AND u.is_active=1",
            TokenHash(token), UtcNow());

    public static void RecordEvent(Conn con, string kind, string entityId, Dictionary<string, object?>? user, object? payload = null)
    {
        con.Exec("INSERT INTO server_events(kind,entity_id,actor_id,payload_json) VALUES (?,?,?,?)",
            kind, entityId, user?["user_id"], PyJson.Dumps(payload ?? new Dictionary<string, object?>()));
    }
}

public static class Migrations
{
    // Same statements as the Python server (network.py MIGRATION, security.py MIGRATION). All are idempotent.
    public const string Network = @"
BEGIN IMMEDIATE;
CREATE TABLE IF NOT EXISTS qr_events (
 sequence INTEGER PRIMARY KEY AUTOINCREMENT,
 event_id TEXT NOT NULL UNIQUE,
 device_id TEXT NOT NULL REFERENCES devices(device_id),
 product_id TEXT REFERENCES products(product_id),
 qr_number INTEGER CHECK(qr_number BETWEEN 1 AND 6),
 stage TEXT NOT NULL,
 result TEXT NOT NULL,
 message TEXT NOT NULL,
 source TEXT NOT NULL CHECK(source IN ('LIVE','TEST')),
 received_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);
CREATE INDEX IF NOT EXISTS ix_qr_events_product ON qr_events(product_id,sequence);
PRAGMA user_version=2;
COMMIT;
";

    // C# server only: per-device secret for fingerprint login. user_version is not changed, so the Python server still starts on the same DB.
    public const string Fingerprint = @"
BEGIN IMMEDIATE;
CREATE TABLE IF NOT EXISTS device_credentials(
 device_id TEXT PRIMARY KEY NOT NULL REFERENCES devices(device_id),
 secret_hash TEXT NOT NULL,created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
COMMIT;
";

    public const string Central = @"
BEGIN IMMEDIATE;
CREATE TABLE IF NOT EXISTS auth_sessions(
 token_hash TEXT PRIMARY KEY NOT NULL,user_id TEXT NOT NULL REFERENCES users(user_id),
 expires_at TEXT NOT NULL,created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
CREATE TABLE IF NOT EXISTS server_events(
 sequence INTEGER PRIMARY KEY AUTOINCREMENT,kind TEXT NOT NULL,entity_id TEXT NOT NULL,
 actor_id TEXT REFERENCES users(user_id),payload_json TEXT NOT NULL DEFAULT '{}',
 occurred_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
CREATE TABLE IF NOT EXISTS backup_runs(
 backup_id TEXT PRIMARY KEY NOT NULL,file_name TEXT NOT NULL UNIQUE,
 created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,created_by TEXT REFERENCES users(user_id));
CREATE INDEX IF NOT EXISTS ix_events_entity ON server_events(entity_id,sequence);
PRAGMA user_version=3;
COMMIT;
";
}

// Python's json.dumps(...) text format: ", " and ": " separators, optional sorted keys, non-ASCII kept as is.
public static class PyJson
{
    public static string Dumps(object? v, bool sortKeys = false)
    {
        var sb = new StringBuilder();
        Write(sb, v, sortKeys);
        return sb.ToString();
    }

    static void Write(StringBuilder sb, object? v, bool sort)
    {
        switch (v)
        {
            case null: sb.Append("null"); break;
            case bool b: sb.Append(b ? "true" : "false"); break;
            case string s: Str(sb, s); break;
            case int or long or short or byte: sb.Append(Convert.ToInt64(v).ToString(CultureInfo.InvariantCulture)); break;
            case double d: sb.Append(Dbl(d)); break;
            case System.Text.Json.JsonElement e: Elem(sb, e, sort); break;
            case IDictionary<string, object?> map:
                {
                    sb.Append('{');
                    var keys = map.Keys.ToList();
                    if (sort) keys.Sort(StringComparer.Ordinal);
                    bool first = true;
                    foreach (var k in keys)
                    {
                        if (!first) sb.Append(", ");
                        first = false;
                        Str(sb, k); sb.Append(": "); Write(sb, map[k], sort);
                    }
                    sb.Append('}');
                    break;
                }
            case System.Collections.IEnumerable list:
                {
                    sb.Append('[');
                    bool first = true;
                    foreach (var item in list)
                    {
                        if (!first) sb.Append(", ");
                        first = false;
                        Write(sb, item, sort);
                    }
                    sb.Append(']');
                    break;
                }
            default: Str(sb, v.ToString() ?? ""); break;
        }
    }

    static void Elem(StringBuilder sb, System.Text.Json.JsonElement e, bool sort)
    {
        switch (e.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Null: sb.Append("null"); break;
            case System.Text.Json.JsonValueKind.True: sb.Append("true"); break;
            case System.Text.Json.JsonValueKind.False: sb.Append("false"); break;
            case System.Text.Json.JsonValueKind.String: Str(sb, e.GetString()!); break;
            case System.Text.Json.JsonValueKind.Number:
                {
                    var raw = e.GetRawText();
                    if (raw.Contains('.') || raw.Contains('e') || raw.Contains('E')) sb.Append(Dbl(e.GetDouble()));
                    else sb.Append(raw);
                    break;
                }
            case System.Text.Json.JsonValueKind.Array:
                {
                    sb.Append('[');
                    bool first = true;
                    foreach (var item in e.EnumerateArray()) { if (!first) sb.Append(", "); first = false; Elem(sb, item, sort); }
                    sb.Append(']');
                    break;
                }
            case System.Text.Json.JsonValueKind.Object:
                {
                    sb.Append('{');
                    // duplicate keys: the last one wins (as in Python)
                    var map = new Dictionary<string, System.Text.Json.JsonElement>();
                    var order = new List<string>();
                    foreach (var p in e.EnumerateObject()) { if (!map.ContainsKey(p.Name)) order.Add(p.Name); map[p.Name] = p.Value; }
                    if (sort) order.Sort(StringComparer.Ordinal);
                    bool first = true;
                    foreach (var k in order)
                    {
                        if (!first) sb.Append(", ");
                        first = false;
                        Str(sb, k); sb.Append(": "); Elem(sb, map[k], sort);
                    }
                    sb.Append('}');
                    break;
                }
        }
    }

    static string Dbl(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) return "null";
        var s = d.ToString("R", CultureInfo.InvariantCulture);
        if (s.Contains('E'))
        {
            var parts = s.Split('E');
            var exp = int.Parse(parts[1], CultureInfo.InvariantCulture);
            return parts[0] + "e" + (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", CultureInfo.InvariantCulture);
        }
        return s.Contains('.') ? s : s + ".0";
    }

    static void Str(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
    }
}
