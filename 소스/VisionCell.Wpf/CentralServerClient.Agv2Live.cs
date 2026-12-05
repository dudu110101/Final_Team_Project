using System.Net.Http;
using System.Net.Http.Json;

namespace VisionCell.Wpf;

internal sealed partial class CentralServerClient
{
    // Live position of AGV 2: the latest state is sent about every 2 seconds (the server keeps only the newest one).
    // It is not a work record: a missed report is simply replaced by the next one, so nothing is queued or retried.
    private string? _lastOfflineAgv;

    internal async Task<bool> SendAgv2LiveAsync(string deviceId, Agv2LiveReport? report, CancellationToken token)
    {
        if (report is null && _lastOfflineAgv == deviceId) return false;
        report ??= new Agv2LiveReport("offline", null, null, "라파 응답 없음", null, null, false, null);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"devices/{Uri.EscapeDataString(deviceId)}/agv-live")
        { Content = JsonContent.Create(report, options: Json) };
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        _lastOfflineAgv = report.Online ? null : deviceId;
        return true;
    }
}

internal sealed record Agv2LiveReport(string State, string? Position, string? PositionText, string? ActionText, int? Angle,
    string? JobId, bool Online, double? Progress);
