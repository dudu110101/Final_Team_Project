using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;

namespace VisionCell.Wpf;

internal sealed class Agv1Snapshot
{
    public required string State { get; init; }
    public required string Action { get; init; }
    public required int Marker { get; init; }
    public required int ForkAngle { get; init; }
    public required int Token { get; init; }
    public string? Fault { get; init; }

    public bool Active => State is "starting" or "running";
    public bool CanStart => State is "idle" or "paused" or "completed";
}

internal sealed class Agv1EspClient : IDisposable
{
    private readonly HttpClient _http;
    internal Uri Address => _http.BaseAddress!;

    internal Agv1EspClient(Uri address, HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(3),
            MaxResponseContentBufferSize = 8192,
        };
        _http.DefaultRequestHeaders.ConnectionClose = true;
    }

    internal static Uri? ParseAddress(string address)
    {
        address = address.Trim();
        if (address.Length == 0) return null;
        if (!address.Contains("://", StringComparison.Ordinal)) address = "http://" + address;
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp &&
            uri.Host.Length > 0 && uri.AbsolutePath == "/" && uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
    }

    internal Task<Agv1Snapshot> ReadAsync(CancellationToken cancellation) =>
        ExchangeAsync(HttpMethod.Get, "status", cancellation);

    internal Task<Agv1Snapshot> DriveAsync(bool start, int token, CancellationToken cancellation) =>
        ExchangeAsync(HttpMethod.Post, (start ? "start?t=" : "stop?t=") + token.ToString(CultureInfo.InvariantCulture), cancellation);

    private async Task<Agv1Snapshot> ExchangeAsync(HttpMethod method, string path, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(method, path);
        using var response = await _http.SendAsync(request, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException("AGV 1 상태 응답이 JSON 형식이 아닙니다.");

        var snapshot = await response.Content.ReadFromJsonAsync<Agv1Snapshot>(cancellationToken: cancellation)
            .ConfigureAwait(false);
        if (snapshot is not { Marker: >= 0 and <= 4, ForkAngle: >= 0 and <= 180, Token: >= 1 and <= ushort.MaxValue } ||
            snapshot.State is not ("idle" or "starting" or "running" or "paused" or "completed" or "fault") ||
            snapshot.Action is not ("none" or "wait" or "fork" or "reverse" or "turn_left" or "turn_right" or "follow"))
            throw new InvalidDataException("AGV 1 상태 응답이 펌웨어 규격과 다릅니다.");
        return snapshot;
    }

    public void Dispose() => _http.Dispose();
}
