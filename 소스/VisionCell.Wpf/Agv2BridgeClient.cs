using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisionCell.Wpf;

internal sealed record Agv2Event(long Sequence, string EventId, string? JobId, string Kind,
    string Position, int? Angle, string? Detail, DateTimeOffset OccurredAt)
{
    internal int Step => Agv2Stages.Step(Kind, Position);
    internal string Message => Step > 0
        ? $"{Step}단계 {Agv2Stages.Names[Step - 1]} · {Agv2Text.Position(Position)}"
        : $"{Agv2Text.Position(Position)} · {Agv2Text.Action(Kind, Angle)}";
}

// The four stages of one AGV 2 run shown on the worker PC and in the server's AGV work log.
// Keep this table the same as Agv.Step in the server (GearServer.Api\Agv.cs).
internal static class Agv2Stages
{
    internal static readonly string[] Names = { "적재 후 출발", "지게 하강 명령", "분류부로 출발", "분류부 도착" };

    internal static int Step(string? kind, string? position) => (kind, position) switch
    {
        ("moving", "outbound") => 1,
        ("lift_commanded", "unload") => 2,
        ("moving", "to_pickup") => 3,
        ("marker_stop", "pickup") => 4,
        _ => 0,
    };
}

internal sealed record Agv2Snapshot(string JournalId, long Cursor, string State, string Position,
    string Action, int? Angle, string? JobId, string? Detail, bool? MotorStopped, Agv2Event[] Events,
    Agv2Timings? Timings = null)
{
    internal bool Active => State is "running" or "stopping";
    internal bool CanChangeTimings => Timings is not null &&
        (State is "idle" or "completed" or "stopped" || (State == "fault" && MotorStopped == true));
}

internal sealed record Agv2Timings(double StartReverse, double StartTurn, double UnloadReverse, double UnloadTurn,
    double PickupReverse, double PickupTurn,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Agv2ForkAngles? ForkAngles = null);

internal sealed record Agv2ForkAngles(int Departure, int Unload, int Pickup, int Home);

internal sealed class Agv2BridgeClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal static readonly Uri DefaultAddress = new("http://192.168.1.16:8092/");

    internal static Uri? ParseAddress(string input)
    {
        string text = input.Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            string host = text.TrimEnd('/');
            if (!host.StartsWith('[') && IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
                host = $"[{host}]";
            if (!host.Contains(':') || host.EndsWith(']'))
                host += $":{DefaultAddress.Port}";
            text = "http://" + host;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out var address) &&
            address.Scheme is "http" or "https" && address.HostNameType != UriHostNameType.Unknown &&
            address.Port > 0 && address.UserInfo.Length == 0 && address.Query.Length == 0 &&
            address.Fragment.Length == 0 && address.AbsolutePath == "/" ? address : null;
    }

    private readonly HttpClient _http;
    internal Uri Address { get; }
    internal string DeviceId { get; }

    internal Agv2BridgeClient(Uri address, string token, string deviceId, HttpMessageHandler? handler = null)
    {
        Address = address;
        DeviceId = deviceId;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            { BaseAddress = address, Timeout = TimeSpan.FromSeconds(2) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    internal async Task<Agv2Snapshot> ReadAsync(string? journal, long after, CancellationToken token)
    {
        using var response = await _http.GetAsync($"status?after={after}&journal={Uri.EscapeDataString(journal ?? "")}", token);
        await EnsureSuccessAsync(response, token);
        var result = await response.Content.ReadFromJsonAsync<Agv2Snapshot>(Json, token);
        if (result is null || string.IsNullOrWhiteSpace(result.JournalId) || result.Events is null ||
            result.State is not ("idle" or "running" or "stopping" or "stopped" or "completed" or "fault"))
            throw new InvalidDataException("라파가 올바른 AGV 상태를 보내지 않았습니다.");
        return result;
    }

    internal async Task RequestAsync(bool start, CancellationToken token)
    {
        using var response = await _http.PostAsync(start ? "start" : "stop", null, token);
        await EnsureSuccessAsync(response, token);
    }

    internal async Task<Agv2Timings> SaveTimingsAsync(Agv2Timings timings, CancellationToken token)
    {
        using var body = new StringContent(JsonSerializer.Serialize(timings, Json), Encoding.UTF8, "application/json");
        using var response = await _http.PutAsync("settings", body, token);
        await EnsureSuccessAsync(response, token);
        var saved = await response.Content.ReadFromJsonAsync<Agv2Timings>(Json, token);
        if (saved is null || saved != timings) throw new InvalidDataException("라파의 저장 확인 값이 입력과 다릅니다.");
        return saved;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        string? detail = null;
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            if (body.RootElement.TryGetProperty("detail", out var value) && value.ValueKind == JsonValueKind.String)
                detail = value.GetString();
        }
        catch (JsonException) { }
        throw new HttpRequestException(detail ?? $"라파 응답 오류 ({(int)response.StatusCode})", null, response.StatusCode);
    }

    public void Dispose() => _http.Dispose();
}

internal static class Agv2Text
{
    internal static string Position(string? value) => value switch
    {
        "equipment" => "설비 출발 위치", "outbound" => "1번 하차장으로 이동 중", "unload" => "1번 하차장",
        "to_pickup" => "3번 픽업 위치로 이동 중", "pickup" => "3번 픽업 위치",
        "return" => "설비 복귀 중", "home" => "설비 복귀 정지선", _ => "위치 확인 전",
    };

    internal static string Target(string? value) => value switch
    {
        "equipment" or "outbound" => "1번 하차장", "unload" or "to_pickup" => "3번 픽업 위치",
        "pickup" or "return" => "설비 복귀 정지선", _ => "—",
    };

    internal static string Action(string? kind, int? angle) => kind switch
    {
        "started" => "주행 시작", "moving" => "주행 중", "marker_stop" => "0000 감지 · 정지 명령",
        "lift_commanded" => $"지게 {angle}° 명령", "completed" => "복귀 완료",
        "stopping" => "정지 요청 처리 중", "stopped" => "정지 명령 처리됨", "fault" => "운행 오류", _ => "대기 중",
    };
}
