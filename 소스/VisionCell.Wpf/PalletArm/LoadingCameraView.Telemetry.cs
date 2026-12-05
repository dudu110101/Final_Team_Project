using System.Net.Http;

namespace VisionCell.Wpf.PalletArm;

public partial class LoadingCameraView
{
    private string? _eventOperationId;
    private DateTimeOffset _eventStarted;
    private int? _eventSlot;
    private int _eventAttempt;
    private string _eventPhase = "분류";
    private string _localPalletCycle = Guid.NewGuid().ToString("N");
    private string? _lastConnectivity;
    private Cam3EventOutbox.PalletIdentification? _pickupPallet;

    private void BeginEventOperation(string status)
    {
        _eventOperationId = Guid.NewGuid().ToString("N");
        _eventStarted = DateTimeOffset.Now;
        _eventSlot = null;
        _eventAttempt = 0;
        _eventPhase = "분류";
        EmitEvent("OPERATION_STARTED", "STARTED", status);
        if (status == "센서 물체 감지 · 자동 집기 요청")
            EmitEvent("OBJECT_DETECTED", "DETECTED", "D22 감지로 자동 작업 시작", "D22", "LOW");
    }

    private void EmitEvent(string type, string result, string message, string? method = null,
        string? evidence = null, string[]? occupancy = null, bool completed = false,
        string? cam2FinalEventId = null, string? placementPalletId = null)
    {
        _station?.Cam3Events.Capture(new Cam3WorkEvent(Guid.NewGuid().ToString("N"), DateTimeOffset.Now,
            _eventOperationId, type, type == "CONNECTION_CHANGED" ? "통신" : _eventPhase, result,
            message, _eventSlot, _eventAttempt,
            completed && _eventOperationId is not null ? (long)(DateTimeOffset.Now - _eventStarted).TotalMilliseconds : null,
            method, evidence, _localPalletCycle, occupancy, Cam2FinalEventId: cam2FinalEventId, PlacementPalletId: placementPalletId));
    }

    private void FinishEventOperation(string result, string message)
    {
        EmitEvent("OPERATION_COMPLETED", result, message, completed: true);
        _eventOperationId = null;
        _eventSlot = null;
        _eventAttempt = 0;
        _eventPhase = "분류";
    }

    private void RecordConnectivity(bool online, Exception? error = null, bool requestedDisconnect = false)
    {
        bool? piResponding = online ? true : error is HttpRequestException { StatusCode: not null } ? true : null;
        bool? arduinoResponding = online ? true : error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadGateway } ? false : null;
        string key = $"{online}:{piResponding}:{arduinoResponding}:{requestedDisconnect}";
        if (key == _lastConnectivity) return;
        _lastConnectivity = key;
        string evidence = System.Text.Json.JsonSerializer.Serialize(new
        {
            piResponding, arduinoResponding,
            equipmentConnected = online,
            state = requestedDisconnect ? "USER_DISCONNECTED" : online ? "CONNECTED" : "UNCONFIRMED",
            observation = online ? "POSE_REPLY_VALIDATED" : "HTTP_OR_SERIAL_RESPONSE",
            error = error is null ? null : ConnectionError(error)
        });
        EmitEvent("CONNECTION_CHANGED", online ? "CONNECTED" : requestedDisconnect ? "DISCONNECTED" : "UNKNOWN",
            requestedDisconnect ? "작업자가 장비 연결을 해제함" : online ? "라파 중계·아두이노 자세 응답 확인" : "장비 통신 응답 확인 불가",
            "HTTP_SERIAL", evidence);
    }
}
