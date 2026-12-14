// Request parsing and validation helpers. The Python server uses FastAPI/pydantic; this reproduces its status codes,
// its {"detail": ...} error bodies and its field rules (extra fields forbidden, strict integers, ID pattern, ...).
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GearServer;

public class ApiEx : Exception
{
    public readonly int Status;
    public readonly object Detail;
    public readonly Dictionary<string, string>? Headers;
    public ApiEx(int status, object detail, Dictionary<string, string>? headers = null) : base(detail?.ToString())
    {
        Status = status; Detail = detail!; Headers = headers;
    }
}

public sealed class JsonResult : IResult
{
    readonly int _status; readonly object? _body;
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = null,
        DictionaryKeyPolicy = null,
    };
    public JsonResult(int status, object? body) { _status = status; _body = body; }
    public async Task ExecuteAsync(HttpContext c)
    {
        c.Response.StatusCode = _status;
        c.Response.ContentType = "application/json";
        await c.Response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(_body, Options));
    }
}

public static class Pat
{
    public static readonly Regex Id = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,79}\z", RegexOptions.Compiled);
    public const string IdText = "^[A-Za-z0-9][A-Za-z0-9_.-]{0,79}$";
}

// ---------- JSON body ----------
public sealed class B
{
    readonly JsonElement _root;
    readonly string _raw;
    readonly bool _strip;
    readonly List<Dictionary<string, object?>> _errs = new();
    readonly HashSet<string> _seen = new();

    B(JsonElement root, string raw, bool strip) { _root = root; _raw = raw; _strip = strip; }

    // v5: one item of a batch body, validated exactly like a body of its own (Finish() throws 422).
    public static B FromElement(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new ApiEx(422, new List<object> { Err("model_attributes_type", new object[] { "body" }, "Input should be a valid dictionary or object to extract fields from", el.GetRawText()) });
        return new B(el, el.GetRawText(), true);
    }

    public static async Task<B> ReadAsync(HttpContext c, bool strip = true)
    {
        using var reader = new StreamReader(c.Request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync();
        JsonElement el;
        try
        {
            using var doc = JsonDocument.Parse(text);
            el = doc.RootElement.Clone();
        }
        catch (JsonException je)
        {
            throw new ApiEx(422, new List<object> { Err("json_invalid", new object[] { "body", (long)(je.BytePositionInLine ?? 0) }, "JSON decode error", text) });
        }
        if (el.ValueKind != JsonValueKind.Object)
            throw new ApiEx(422, new List<object> { Err("model_attributes_type", new object[] { "body" }, "Input should be a valid dictionary or object to extract fields from", text) });
        return new B(el, text, strip);
    }

    public static Dictionary<string, object?> Err(string type, object[] loc, string msg, object? input) =>
        new() { ["type"] = type, ["loc"] = loc, ["msg"] = msg, ["input"] = input };

    void Add(string type, string name, string msg, JsonElement? input) =>
        _errs.Add(Err(type, new object[] { "body", name }, msg, input.HasValue ? (object)input.Value : null));

    JsonElement? Get(string name)
    {
        _seen.Add(name);
        return _root.TryGetProperty(name, out var v) ? v : null;
    }

    bool Missing(string name, bool required, out JsonElement? v, bool nullable)
    {
        v = Get(name);
        if (v == null)
        {
            if (required) _errs.Add(Err("missing", new object[] { "body", name }, "Field required", _root));
            return true;
        }
        if (v.Value.ValueKind == JsonValueKind.Null)
        {
            if (nullable) { v = null; return true; }
        }
        return false;
    }

    public string? Str(string name, bool required = true, int min = 0, int max = int.MaxValue, bool id = false, string? def = null, bool nullable = false)
    {
        if (Missing(name, required && def == null, out var v, nullable)) return def;
        if (v!.Value.ValueKind != JsonValueKind.String) { Add("string_type", name, "Input should be a valid string", v); return def; }
        var s = v.Value.GetString()!;
        if (_strip) s = s.Trim();
        if (s.Length < min)
        {
            Add("string_too_short", name, $"String should have at least {min} character{(min == 1 ? "" : "s")}", v); return def;
        }
        if (s.Length > max) { Add("string_too_long", name, $"String should have at most {max} characters", v); return def; }
        if (id && !Pat.Id.IsMatch(s)) { Add("string_pattern_mismatch", name, $"String should match pattern '{Pat.IdText}'", v); return def; }
        return s;
    }

    public string? Lit(string name, string[] allowed, bool required = true, string? def = null)
    {
        if (Missing(name, required && def == null, out var v, false)) return def;
        if (v!.Value.ValueKind != JsonValueKind.String || !allowed.Contains(v.Value.GetString()))
        {
            Add("literal_error", name, "Input should be " + string.Join(", ", allowed.Select(a => "'" + a + "'")), v); return def;
        }
        return v.Value.GetString();
    }

    // strict integer (JSON integer only, no 1.0, no strings)
    public long? Int(string name, bool required = true, long? min = null, long? max = null, bool gt = false, long? def = null, bool nullable = false)
    {
        if (Missing(name, required && def == null && !nullable, out var v, nullable)) return def;
        if (v!.Value.ValueKind != JsonValueKind.Number || !v.Value.TryGetInt64(out var n))
        {
            Add("int_type", name, "Input should be a valid integer", v); return def;
        }
        if (min.HasValue && (gt ? n <= min : n < min))
        {
            Add(gt ? "greater_than" : "greater_than_equal", name, $"Input should be greater than{(gt ? "" : " or equal to")} {min}", v); return def;
        }
        if (max.HasValue && n > max) { Add("less_than_equal", name, $"Input should be less than or equal to {max}", v); return def; }
        return n;
    }

    public double? Num(string name, bool required = true, double? min = null, bool gt = false, bool nullable = false)
    {
        if (Missing(name, required && !nullable, out var v, nullable)) return null;
        double d = 0;
        bool okNum = v!.Value.ValueKind == JsonValueKind.Number && v.Value.TryGetDouble(out d)
            || v.Value.ValueKind == JsonValueKind.String && double.TryParse(v.Value.GetString()!.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d);   // lax mode: "9.5" is accepted
        if (!okNum || double.IsNaN(d) || double.IsInfinity(d))
        {
            Add("float_type", name, "Input should be a valid number", v); return null;
        }
        if (min.HasValue && (gt ? d <= min : d < min))
        {
            Add(gt ? "greater_than" : "greater_than_equal", name, $"Input should be greater than{(gt ? "" : " or equal to")} {min.Value.ToString(CultureInfo.InvariantCulture)}", v); return null;
        }
        return d;
    }

    public bool? Bool(string name, bool required = true, bool? def = null)
    {
        if (Missing(name, required && def == null, out var v, false)) return def;
        switch (v!.Value.ValueKind)
        {
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number when v.Value.TryGetInt64(out var bn) && (bn == 0 || bn == 1): return bn == 1;
            case JsonValueKind.String:
                switch (v.Value.GetString()!.Trim().ToLowerInvariant())   // lax mode, like pydantic
                {
                    case "true": case "t": case "yes": case "y": case "on": case "1": return true;
                    case "false": case "f": case "no": case "n": case "off": case "0": return false;
                }
                break;
        }
        Add("bool_parsing", name, "Input should be a valid boolean, unable to interpret input", v); return def;
    }

    public JsonElement? Obj(string name)
    {
        if (Missing(name, false, out var v, false)) return null;
        if (v!.Value.ValueKind != JsonValueKind.Object) { Add("dict_type", name, "Input should be a valid dictionary", v); return null; }
        return v;
    }

    public JsonElement? Arr(string name, int min, int max)
    {
        if (Missing(name, true, out var v, false)) return null;
        if (v!.Value.ValueKind != JsonValueKind.Array) { Add("list_type", name, "Input should be a valid list", v); return null; }
        var n = v.Value.GetArrayLength();
        if (n < min) { Add("too_short", name, $"List should have at least {min} item{(min == 1 ? "" : "s")} after validation, not {n}", v); return null; }
        if (n > max) { Add("too_long", name, $"List should have at most {max} items after validation, not {n}", v); return null; }
        return v;
    }

    public bool HasErrors => _errs.Count > 0;

    public void AddError(string type, string name, string msg, JsonElement? input = null) => Add(type, name, msg, input);

    // Child object (used for measurement items).
    public B Child(JsonElement el, int index) => new(el, el.GetRawText(), _strip) { _prefix = new object[] { "body", "measurements", index } };
    object[]? _prefix;

    public void Merge(B child) { foreach (var e in child._errs) _errs.Add(e); }

    public void Finish(Func<string?>? modelValidator = null)
    {
        foreach (var prop in _root.EnumerateObject())
            if (!_seen.Contains(prop.Name))
                _errs.Add(Err("extra_forbidden", (_prefix ?? new object[] { "body" }).Append(prop.Name).ToArray(), "Extra inputs are not permitted", prop.Value));
        if (_errs.Count == 0 && modelValidator != null)
        {
            var msg = modelValidator();
            if (msg != null) _errs.Add(Err("value_error", _prefix ?? new object[] { "body" }, "Value error, " + msg, _root));
        }
        if (_prefix != null)
        {
            foreach (var e in _errs)
            {
                var loc = ((object[])e["loc"]!);
                if (loc.Length == 2 && loc[0] is string s0 && s0 == "body") { /* field of a child: re-prefix */ e["loc"] = _prefix.Append(loc[1]).ToArray(); }
            }
        }
        if (_errs.Count > 0 && _prefix == null) throw new ApiEx(422, _errs.Cast<object>().ToList());
    }
}

// ---------- query string ----------
public static class Q
{
    static ApiEx Bad(string type, string name, string msg, object? input) =>
        new(422, new List<object> { B.Err(type, new object[] { "query", name }, msg, input) });

    public static string? Str(HttpContext c, string name, bool id = false)
    {
        if (!c.Request.Query.TryGetValue(name, out var v)) return null;
        var s = v.ToString();
        if (id && !Pat.Id.IsMatch(s)) throw Bad("string_pattern_mismatch", name, $"String should match pattern '{Pat.IdText}'", s);
        return s;
    }

    public static long? Int(HttpContext c, string name, long? def, long? ge = null, long? le = null)
    {
        if (!c.Request.Query.TryGetValue(name, out var v)) return def;
        if (!long.TryParse(v.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
            throw Bad("int_parsing", name, "Input should be a valid integer, unable to parse string as an integer", v.ToString());
        if (ge.HasValue && n < ge) throw Bad("greater_than_equal", name, $"Input should be greater than or equal to {ge}", v.ToString());
        if (le.HasValue && n > le) throw Bad("less_than_equal", name, $"Input should be less than or equal to {le}", v.ToString());
        return n;
    }

    public static bool Bool(HttpContext c, string name, bool def)
    {
        if (!c.Request.Query.TryGetValue(name, out var v)) return def;
        switch (v.ToString().ToLowerInvariant())
        {
            case "true": case "1": case "yes": case "on": case "t": case "y": return true;
            case "false": case "0": case "no": case "off": case "f": case "n": return false;
        }
        throw Bad("bool_parsing", name, "Input should be a valid boolean, unable to interpret input", v.ToString());
    }

    public static string? Lit(HttpContext c, string name, string[] allowed, bool required = false)
    {
        if (!c.Request.Query.TryGetValue(name, out var v))
        {
            if (required) throw new ApiEx(422, new List<object> { B.Err("missing", new object[] { "query", name }, "Field required", null) });
            return null;
        }
        var s = v.ToString();
        if (!allowed.Contains(s)) throw Bad("literal_error", name, "Input should be " + string.Join(", ", allowed.Select(a => "'" + a + "'")), s);
        return s;
    }

    static readonly Regex DateRx = new(@"^(\d{4})-(\d\d)-(\d\d)(?:[T ](\d\d):(\d\d)(?::(\d\d)(?:\.(\d+))?)?)?(Z|z|[+-]\d\d:?\d\d)?$", RegexOptions.Compiled);

    // returns (instant, hasTimeZone)
    public static (DateTimeOffset At, bool Aware)? Date(HttpContext c, string name)
    {
        if (!c.Request.Query.TryGetValue(name, out var v)) return null;
        var s = v.ToString();
        var m = DateRx.Match(s);
        if (!m.Success) throw Bad("datetime_from_date_parsing", name, "Input should be a valid datetime or date, invalid character in year", s);
        try
        {
            int g(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture) : 0;
            double frac = m.Groups[7].Success ? double.Parse("0." + m.Groups[7].Value, CultureInfo.InvariantCulture) : 0;
            var local = new DateTime(g(1), g(2), g(3), g(4), g(5), g(6), DateTimeKind.Unspecified).AddSeconds(frac);
            if (!m.Groups[8].Success) return (new DateTimeOffset(local, TimeSpan.Zero), false);
            var z = m.Groups[8].Value;
            TimeSpan off = TimeSpan.Zero;
            if (z[0] == '+' || z[0] == '-')
            {
                var digits = z.Substring(1).Replace(":", "");
                off = new TimeSpan(int.Parse(digits.Substring(0, 2)), int.Parse(digits.Substring(2, 2)), 0);
                if (z[0] == '-') off = -off;
            }
            return (new DateTimeOffset(local, off), true);
        }
        catch (ArgumentException)
        {
            throw Bad("datetime_from_date_parsing", name, "Input should be a valid datetime or date, day value is outside expected range", s);
        }
    }

    public static string Utc(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
