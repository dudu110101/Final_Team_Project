using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace VisionCell.Wpf;

internal sealed partial class CentralServerClient
{
    // The journal is also read by PCs upgrading from the first CAM1 sender.
    private sealed record Cam1Detail(string EventType, DateTimeOffset OccurredAt, string? Message,
        Guid? OperationId, int? Gear, string? Mode, DateTimeOffset? StartedAt, DateTimeOffset? CylinderStartedAt,
        long? DurationMs, string? ErrorCode, Guid? IncidentId, string? Severity, bool? SessionOpen,
        bool? PiConnected, bool? ArduinoResponding, bool? CameraLive, string? Motor, int? CylinderPhase,
        bool? InletDetected, string? Host, int? ControlPort, int? CameraPort, int? ProtocolVersion,
        string? AppVersion, bool? Running, bool? LineRunning, bool? ReadyToSupply, string? FaultCode);
    private static readonly JsonSerializerOptions JournalJson = new(JsonSerializerDefaults.Web);

    private static Cam1Detail ReadCam1Detail(Cam1WorkEvent item)
    {
        Cam1Detail? d;
        try { d = JsonSerializer.Deserialize<Cam1Detail>(item.Message, JournalJson); }
        catch (JsonException) { throw new PcRecordRejectedException("공급부 기록의 JSON을 읽을 수 없습니다."); }
        if (d is null || d.OccurredAt == default || string.IsNullOrEmpty(item.EventId))
            throw new PcRecordRejectedException("발생 시각 또는 기록 ID가 없습니다.");

        return d;
    }

    internal static PcWorkItem? Cam1WorkItem(Cam1WorkEvent item, string deviceId)
    {
        var d = ReadCam1Detail(item);
        return d.EventType == "SUPPLY_FINISHED" ? BuildGear(item, deviceId, d) : null;
    }

    internal async Task SendCam1StatusAsync(Cam1WorkEvent item, string deviceId, CancellationToken token)
    {
        var d = ReadCam1Detail(item);
        switch (d.EventType)
        {
            case "DEVICE_STATE":
                // V5 timestamps heartbeats on receipt. A closed session or an old snapshot cannot prove liveness.
                var age = DateTimeOffset.UtcNow - d.OccurredAt;
                if (d.SessionOpen == true && age >= TimeSpan.FromSeconds(-10) && age < TimeSpan.FromSeconds(10))
                    await SendHeartbeatAsync(deviceId, d, token).ConfigureAwait(false);
                break;
            case "ALARM_OPENED":
            case "ALARM_RESOLVED":
                await SendAlarmAsync(deviceId, d, token).ConfigureAwait(false);
                break;
            default:
                throw new PcRecordRejectedException("알 수 없는 공급부 기록 종류입니다.");
        }
    }

    private static PcWorkItem BuildGear(Cam1WorkEvent item, string deviceId, Cam1Detail d)
    {
        if (d.OperationId is not Guid session || d.Gear is not >= 1 || d.StartedAt is not DateTimeOffset started ||
            d.Mode is not ("SINGLE" or "CONTINUOUS") || item.Result is not ("COMPLETED" or "CANCELLED" or "FAILED"))
            throw new PcRecordRejectedException("공급 운전 ID·순번·시작 시각·운전 모드 또는 결과를 확인하세요.");

        bool completed = item.Result == "COMPLETED";
        string outcome = completed ? "COMPLETED" : "ABORTED";
        var payload = new
        {
            item.EventId, DeviceId = deviceId, Station = "CAM1_SUPPLY", EventType = "SUPPLY_GEAR_DONE",
            JobId = item.EventId, JobSeq = 1, Stage = "공급", Result = outcome, Source = "LIVE",
            OccurredAt = Stamp(d.OccurredAt), Message = Nonempty(d.Message) ?? (completed ? "공급 완료" : "공급 중단"),
            Detail = new
            {
                SessionId = session.ToString("D"), GearNo = d.Gear, d.Mode, StartedAt = Stamp(started),
                CylinderStartedAt = d.CylinderStartedAt is { } cylinder ? Stamp(cylinder) : null,
                EndedAt = Stamp(d.OccurredAt), DurationMs = d.DurationMs is >= 0 and <= 86400000 ? d.DurationMs : null,
                Outcome = outcome, AbortCause = completed ? null : Nonempty(d.ErrorCode) ?? (item.Result == "CANCELLED" ? "STOPPED" : "UNKNOWN")
            }
        };
        return new PcWorkItem(item.EventId, payload);
    }

    private Task SendHeartbeatAsync(string deviceId, Cam1Detail d, CancellationToken token)
    {
        string operating = Nonempty(d.FaultCode) is not null ? "ERROR" : d.LineRunning == true ? "LINE_RUNNING" :
            d.Running == true ? "RUNNING" : d.ReadyToSupply == true ? "READY" : "IDLE";
        string? motor = d.Motor?.ToUpperInvariant() switch
        {
            "FAULT" => "ERROR", "HALTED" => "STOPPED", "JOGGING" => "MOVING", var mode => mode
        };
        string? cylinder = d.CylinderPhase switch
        {
            0 => "IDLE", 1 => "FORWARD", 2 => "전환 대기", 3 => "BACKWARD", 4 => "왕복 시간 종료", 5 => "ABORTED", _ => null
        };
        var detail = Known(("pi_connected", d.PiConnected), ("arduino_responding", d.ArduinoResponding),
            ("camera_live", d.CameraLive), ("motor_mode", Nonempty(motor)), ("cylinder_state", cylinder), ("inlet_detected", d.InletDetected));
        var link = Known(("pi_host", d.Host is { Length: > 0 and <= 100 } ? d.Host : null), ("control_port", d.ControlPort),
            ("video_port", d.CameraPort), ("protocol_version", d.ProtocolVersion), ("app_version", Nonempty(d.AppVersion)));
        return SendCam1RequestAsync(HttpMethod.Post, $"devices/{Uri.EscapeDataString(deviceId)}/heartbeat",
            new { OperatingStatus = operating, Detail = detail, LinkInfo = link }, "device_id", deviceId, token);
    }

    private Task SendAlarmAsync(string deviceId, Cam1Detail d, CancellationToken token)
    {
        if (d.IncidentId is not Guid incident || Nonempty(d.ErrorCode) is null)
            throw new PcRecordRejectedException("오류 식별자와 오류 코드가 필요합니다.");
        string id = incident.ToString("N");
        string description = Nonempty(d.Message) ?? d.ErrorCode!;
        if (d.EventType == "ALARM_OPENED")
        {
            string severity = d.ErrorCode == "ESTOP" ? "CRITICAL" : d.Severity switch
                { "HIGH" => "ERROR", "LOW" => "INFO", _ => "WARNING" };
            var payload = new { ErrorId = id, DeviceId = deviceId, d.ErrorCode, Severity = severity,
                Description = description, OccurredAt = Stamp(d.OccurredAt) };
            return SendCam1RequestAsync(HttpMethod.Post, "errors", payload, "error_id", id, token);
        }
        string resolvedAt = Stamp(d.OccurredAt);
        return SendCam1RequestAsync(HttpMethod.Patch, $"errors/{id}/resolve", new { Resolution = description, ResolvedAt = resolvedAt },
            "error_id", id, token, row => Matches(row, "resolved_at", resolvedAt));
    }

    private async Task SendCam1RequestAsync(HttpMethod method, string path, object payload, string idKey, string id,
        CancellationToken token, Func<JsonElement, bool>? verify = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(payload, options: Json) };
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity ||
            response.StatusCode == HttpStatusCode.NotFound && method == HttpMethod.Patch)
            throw new PcRecordRejectedException($"{method} {path} · HTTP {(int)response.StatusCode}");
        response.EnsureSuccessStatusCode();
        using var receipt = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        var row = receipt.RootElement;
        if (!Matches(row, idKey, id) || (verify is not null && !verify(row)))
            throw new IOException("V5 서버의 저장 확인 응답이 일치하지 않습니다.");
    }

    private static Dictionary<string, object> Known(params (string Key, object? Value)[] fields) =>
        fields.Where(field => field.Value is not null).ToDictionary(field => field.Key, field => field.Value!);
    private static bool Matches(JsonElement row, string key, string value) => row.ValueKind == JsonValueKind.Object &&
        row.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String && field.GetString() == value;
    private static string? Nonempty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static string Stamp(DateTimeOffset date) => date.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
