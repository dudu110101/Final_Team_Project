using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace VisionCell.Wpf;

internal sealed partial class CentralServerClient : IDisposable, PalletArm.ICam3EventTransport
{
    internal CentralServerClient(Uri address) : this(address, new HttpClientHandler { AllowAutoRedirect = false }) { }

    internal CentralServerClient(Uri address, HttpMessageHandler handler)
    {
        ServerAddress = address.AbsoluteUri;
        _http = new HttpClient(new SessionHandler(handler, _sessionStop.Token))
            { BaseAddress = address, Timeout = TimeSpan.FromSeconds(5) };
    }
    public string ServerAddress { get; }
    private readonly CancellationTokenSource _sessionStop = new();
    private readonly HttpClient _http;
    private static readonly HttpRequestOptionsKey<bool> LogoutRequest = new("VisionCell.SessionLogout");

    private sealed class SessionHandler(HttpMessageHandler inner, CancellationToken session) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            if (request.Options.TryGetValue(LogoutRequest, out bool logout) && logout)
                return await base.SendAsync(request, cancellation).ConfigureAwait(false);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(session, cancellation);
            linked.Token.ThrowIfCancellationRequested();
            return await base.SendAsync(request, linked.Token).ConfigureAwait(false);
        }
    }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public Task<ServerHealth> ReadHealthAsync(CancellationToken cancellation) =>
        GetAsync<ServerHealth>("health", cancellation);

    internal async Task<ServerDevice[]> ReadDevicesAsync(CancellationToken cancellation)
    {
        var devices = await GetAsync<ServerDevice[]>("devices", cancellation);
        if (devices.Any(device => device is null || string.IsNullOrWhiteSpace(device.DeviceId)))
            throw new InvalidDataException("중앙 서버의 장비 ID 목록을 확인하세요.");
        return devices;
    }

    internal async Task RegisterCam2DeviceAsync(CancellationToken cancellation)
    {
        using var response = await _http.PostAsJsonAsync("devices", new
        {
            device_id = StationViewModel.Cam2DeviceId,
            device_type = StationViewModel.Cam2DeviceType,
            name = "CAM 2 외관·높이 검사"
        }, cancellation);
        if (response.StatusCode != System.Net.HttpStatusCode.Conflict)
            response.EnsureSuccessStatusCode();
    }

    public async Task<ServerSession> LoginAsync(string username, string password, CancellationToken cancellation)
    {
        using var response = await _http.PostAsJsonAsync("auth/login", new { username, password }, cancellation);
        var session = await ReadAsync<ServerSession>(response, cancellation);
        if (string.IsNullOrWhiteSpace(session.AccessToken))
            throw new InvalidDataException("서버 로그인 응답에 세션 토큰이 없습니다.");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return session;
    }

    public async Task<ServerSnapshot> ReadSnapshotAsync(long cursor, CancellationToken cancellation)
    {
        var stats = GetAsync<ServerStatistics>("statistics", cancellation);
        var inspections = GetAsync<InspectionPage>("inspections?limit=50", cancellation);
        var events = GetAsync<EventPage>($"pc-events?after={cursor}&limit=200", cancellation);
        var errors = GetAsync<ServerError[]>("errors?limit=200", cancellation);
        await Task.WhenAll(stats, inspections, events, errors);
        var inspectionPage = await inspections;
        var eventPage = await events;
        if (inspectionPage.Items is null || eventPage.Items is null)
            throw new InvalidDataException("중앙 서버의 조회 목록 형식을 확인하세요.");
        return new(await stats, inspectionPage.Items, eventPage, await errors);
    }

    public async Task<InspectionDetail> ReadInspectionAsync(string id, CancellationToken cancellation)
    {
        var detail = await GetAsync<InspectionDetail>($"inspections/{Uri.EscapeDataString(id)}", cancellation);
        if (detail.Measurements is null) throw new InvalidDataException("측정값 목록 형식을 확인하세요.");
        return detail;
    }

    internal void StopSessionRequests()
    {
        _sessionStop.Cancel();
        _http.CancelPendingRequests();
    }

    public async Task LogoutAsync()
    {
        if (_http.DefaultRequestHeaders.Authorization is null) return;
        using var request = new HttpRequestMessage(HttpMethod.Post, "auth/logout");
        request.Options.Set(LogoutRequest, true);
        using var response = await _http.SendAsync(request).ConfigureAwait(false);
    }

    private async Task<T> GetAsync<T>(string route, CancellationToken cancellation)
    {
        using var response = await _http.GetAsync(route, cancellation);
        return await ReadAsync<T>(response, cancellation);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellation)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(Json, cancellation)
            ?? throw new InvalidDataException("서버 응답이 비어 있습니다.");
    }

    public void Dispose()
    {
        _http.Dispose();
        _sessionStop.Dispose();
    }
}

internal sealed record ServerHealth(string Status, string Database, int SchemaVersion, bool? AuthenticationRequired)
{
    public bool IsConnected => Status == "ok" && Database == "connected";
}
internal sealed record ServerSession(string AccessToken, string UserId, string Role);
internal sealed record ServerStatistics(int Total, int Ok, int Ng, int Failed, int Pending, double? NgRate)
{
    public string Summary => $"전체 {Total:N0}건    정상 {Ok:N0}    불량 {Ng:N0}    측정 실패 {Failed:N0}    대기 {Pending:N0}    불량률 {NgRate?.ToString("P1") ?? "—"}";
}
internal sealed record ServerInspection(string InspectionId, string ProductId, int QrNumber, string StartedAt, string FinalResult)
{
    public string LocalTime => ServerTime.Local(StartedAt);
}
internal sealed record InspectionPage(ServerInspection[] Items);
internal sealed record InspectionDetail(ServerMeasurement[] Measurements);
internal sealed record ServerMeasurement(string ItemCode, double? MeasuredValue, string? Unit, string Result, string? FailureReason);
internal sealed record ProcessEvent(long Sequence, string DeviceId, string? ProductId, int? QrNumber, string Stage,
    string Result, string Message, string Source, string ReceivedAt, string? OccurredAt = null,
    string? EventType = null, string? EventId = null, JsonElement Detail = default)
{
    public string LocalTime => ServerTime.Local(Metadata("occurredAt") ?? OccurredAt ?? ReceivedAt);
    public string DisplayMessage => Metadata("message") ?? Message;
    private string? Metadata(string name)
    {
        try
        {
            using var document = JsonDocument.Parse(Message);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
internal sealed record EventPage(ProcessEvent[] Items, long NextCursor);
internal sealed record ServerDevice(string DeviceId, string Name, string ConnectionStatus, string OperatingStatus, string? LastSeenAt,
    string? DeviceType = null)
{
    internal static bool IsRegistered(ServerDevice[] devices, string id, string type)
    {
        var matches = devices.Where(device => device.DeviceId == id).Take(2).ToArray();
        return matches.Length == 1 && string.Equals(matches[0].DeviceType, type, StringComparison.OrdinalIgnoreCase);
    }

    public string LocalTime => ServerTime.Local(LastSeenAt);
}
internal sealed record ServerError(string? DeviceId, string ErrorCode, string Severity, string Description, string OccurredAt,
    string? ResolvedAt, string? ErrorId = null)
{
    public string LocalTime => ServerTime.Local(OccurredAt);
    public string State => ResolvedAt is null ? "미해결" : "해결";
}
internal sealed record ServerSnapshot(ServerStatistics Statistics, ServerInspection[] Inspections, EventPage Events,
    ServerError[] Errors);

internal static class ServerTime
{
    public static string Local(string? value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToLocalTime().ToString("MM-dd HH:mm:ss") : value ?? "—";
}
