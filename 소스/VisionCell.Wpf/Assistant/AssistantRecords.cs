using System.Text.Json;
using VisionCell.Wpf.PalletArm;

namespace VisionCell.Wpf.Assistant;

internal static class AssistantRecords
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static readonly HashSet<string> Cam1Kinds = ["SUPPLY_FINISHED", "DEVICE_STATE", "ALARM_OPENED", "ALARM_RESOLVED"];
    internal static readonly HashSet<string> Cam2Kinds = ["CAM2_TOP", "CAM2_SIDE", "CAM2_FINAL"];
    internal static readonly HashSet<string> Cam3Kinds = ["OPERATION_STARTED", "OPERATION_COMPLETED", "OBJECT_DETECTED",
        "PALLET_INSPECTED", "PALLET_REPLACED", "PICKUP_STARTED", "PICKUP_RETRY", "PICKUP_VERIFIED", "PLACEMENT_STARTED",
        "PLACEMENT_INSPECTED", "PLACEMENT_VERIFIED", "STAGE_UPDATE", "MOTORS_ENABLED", "BELT_STARTED", "BELT_STOPPED",
        "AUTOMATION_STOPPED", "CONNECTION_CHANGED"];

    internal static AssistantRecord? ReadPc(AssistantDevice device, Stream stream, RecordSource source) => device switch
    {
        AssistantDevice.Cam1 => JsonSerializer.Deserialize<PendingPcEvent<Cam1WorkEvent>>(stream, Json)?.Event is { } cam1
            ? FromJson(device, cam1.EventId, cam1.Result, cam1.Message, source) : null,
        AssistantDevice.Cam2 => JsonSerializer.Deserialize<PendingPcEvent<Cam2WorkEvent>>(stream, Json)?.Event is { } cam2
            ? FromJson(device, cam2.EventId, cam2.Result, cam2.Message, source) : null,
        AssistantDevice.Cam3 => JsonSerializer.Deserialize<PendingPcEvent<Cam3WorkEvent>>(stream, Json)?.Event is { } cam3 &&
            Cam3Kinds.Contains(cam3.EventType) ? FromCam3(cam3, source) : null,
        _ => null
    };

    private static AssistantRecord FromCam3(Cam3WorkEvent row, RecordSource source)
    {
        var (pi, arduino) = row.EventType == "CONNECTION_CHANGED" ? Connectivity(row.Evidence) : (null, null);
        return new(AssistantDevice.Cam3, row.EventType, row.Result, source, row.OccurredAt,
            row.EventId, AssistantParsing.WorkId(row.OperationId), Phase: row.Phase, Slot: row.Slot, Attempt: row.Attempt,
            Relay: pi, Arduino: arduino);
    }

    internal static AssistantRecord? FromServer(ProcessEvent row, string? cam2, string? agv2)
    {
        if (row.Source != "LIVE") return null;
        var device = Device(row.DeviceId, cam2, agv2);
        if (device is null) return null;
        if (device == AssistantDevice.Cam1 && row.EventType == "SUPPLY_GEAR_DONE") return FromCam1Supply(row);
        var record = FromJson(device.Value, AssistantParsing.WorkId(row.EventId) ?? $"server:{row.Sequence}", row.Result, row.Message,
            RecordSource.Server, AssistantParsing.Time(row.OccurredAt), AssistantParsing.Time(row.ReceivedAt));
        return record is not null && device == AssistantDevice.Cam3 ? record with { Phase = row.Stage } : record;
    }

    private static AssistantRecord? FromCam1Supply(ProcessEvent row)
    {
        if (row.Result is not ("COMPLETED" or "ABORTED") || row.Detail.ValueKind != JsonValueKind.Object ||
            !Guid.TryParse(String(row.Detail, "session_id"), out var session) || Int(row.Detail, "gear_no") is not > 0)
            return null;
        return new(AssistantDevice.Cam1, "SUPPLY_FINISHED", row.Result, RecordSource.Server,
            AssistantParsing.Time(row.OccurredAt) ?? AssistantParsing.Time(String(row.Detail, "ended_at")),
            AssistantParsing.WorkId(row.EventId) ?? $"server:{row.Sequence}", session.ToString("D"),
            AssistantParsing.Time(row.ReceivedAt), Error: String(row.Detail, "abort_cause"), Gear: Int(row.Detail, "gear_no"),
            StartedAt: AssistantParsing.Time(String(row.Detail, "started_at")),
            CylinderAt: AssistantParsing.Time(String(row.Detail, "cylinder_started_at")), RecordedMessage: DisplayField(row.Message));
    }

    internal static bool Cam1SupplyReadable(ProcessEvent row)
    {
        if (row.EventType is { Length: > 0 } and not "SUPPLY_GEAR_DONE") return true;
        return FromServer(row, null, null) is { Kind: "SUPPLY_FINISHED", OccurredAt: not null, Work: not null, Gear: > 0,
            Result: "COMPLETED" or "ABORTED" or "FAILED" or "CANCELLED" };
    }

    internal static AssistantRecord? FromServerError(ServerError error, string? cam2, string? agv2)
    {
        if (AssistantParsing.Time(error.OccurredAt) is not { } time) return null;
        var device = Device(error.DeviceId, cam2, agv2) ?? AssistantDevice.Server;
        var resolved = AssistantParsing.Time(error.ResolvedAt);
        string? id = AssistantParsing.WorkId(error.ErrorId);
        if (device == AssistantDevice.Cam1 && Guid.TryParse(id, out var incident))
            return new(device, "ALARM_OPENED", "FAILED", RecordSource.Server, time, "error:" + incident.ToString("N"),
                Error: error.ErrorCode, Incident: incident.ToString("N"), Active: error.ResolvedAt is null, ResolvedAt: resolved,
                RecordedMessage: DisplayField(error.Description));
        return new(device, "SERVER_ERROR", error.ResolvedAt is null ? "OPEN" : "RESOLVED",
            RecordSource.Server, time, id is not null ? $"error:{id}" : $"error:{error.DeviceId}:{error.ErrorCode}:{time.UtcTicks}",
            Error: error.ErrorCode, Active: error.ResolvedAt is null, ResolvedAt: resolved, RecordedMessage: DisplayField(error.Description));
    }

    internal static AssistantDevice? Device(string? id, string? cam2, string? agv2)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (id == Cam1EventOutbox.SupplyDeviceId) return AssistantDevice.Cam1;
        if (id == (cam2 ?? StationViewModel.Cam2DeviceId)) return AssistantDevice.Cam2;
        if (id == "CAM3-ARM") return AssistantDevice.Cam3;
        return id == agv2 ? AssistantDevice.Agv2 : null;
    }

    private static AssistantRecord? FromJson(AssistantDevice device, string key, string result, string? message,
        RecordSource source, DateTimeOffset? occurred = null, DateTimeOffset? received = null)
    {
        if (message is null) return null;
        try
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var kind = String(root, device == AssistantDevice.Cam2 ? "kind" : "eventType");
            if (kind is null || !Known(device, kind)) return null;
            var (pi, arduino) = device == AssistantDevice.Cam3 && kind == "CONNECTION_CHANGED"
                ? Connectivity(String(root, "evidence")) : (Bool(root, "piConnected"), Bool(root, "arduinoResponding"));
            string workProperty = device == AssistantDevice.Cam2 ? "localProductId" : device == AssistantDevice.Agv2 ? "jobId" : "operationId";
            string? incident = Guid.TryParse(String(root, "incidentId"), out var id) ? id.ToString("N") : null;
            var eventTime = AssistantParsing.Time(String(root, "occurredAt"));
            if (kind == "CAM2_SIDE" && Bool(root, "captureTimeKnown") == false)
            {
                received ??= eventTime;
                eventTime = occurred = null;
            }
            if (kind == "CAM2_FINAL" && String(root, "sideEventId") is not null &&
                AssistantParsing.Time(String(root, "capturedAt")) is { } top)
            {
                bool? sideCaptured = Bool(root, "sideCaptureTimeKnown");
                var reported = eventTime ?? occurred;
                if (sideCaptured != true && reported is { } later && later.LocalDateTime.Date != top.LocalDateTime.Date)
                {
                    eventTime = occurred = null;
                    if (sideCaptured == false) received ??= later;
                }
                else if (sideCaptured == false) eventTime = top;
            }
            return new(device, kind, result, source, eventTime ?? occurred,
                key, AssistantParsing.WorkId(String(root, workProperty)), received,
                Phase: device == AssistantDevice.Cam3 ? String(root, "phase") : null, Error: String(root, "errorCode"), Incident: incident,
                Slot: Int(root, "slot"), Attempt: Int(root, "attempt"), Gear: Int(root, "gear"),
                Appearance: String(root, "appearance"), Height: String(root, "heightStatus"), Qr: String(root, "qrStatus"),
                Relay: pi, Arduino: arduino, Camera: Bool(root, "cameraLive"), SessionOpen: Bool(root, "sessionOpen"),
                StartedAt: AssistantParsing.Time(String(root, "startedAt")), CylinderAt: AssistantParsing.Time(String(root, "cylinderStartedAt")),
                Pallet: DisplayField(String(root, "palletId"), 80), Cycle: AssistantParsing.WorkId(String(root, "localPalletCycleId")),
                Method: String(root, "verificationMethod"), RecordedMessage: DisplayField(String(root, "message")),
                InspectionDetail: source == RecordSource.Server && kind == "CAM2_FINAL" && AssistantRecordText.Verdict(result) == "불량"
                    ? AssistantDailyQuality.Read(root) : null,
                Occupancy: root.TryGetProperty("occupancy", out var cells) && cells.ValueKind == JsonValueKind.Array &&
                    cells.GetArrayLength() == 6 ? cells.EnumerateArray().Select(cell =>
                        cell.ValueKind == JsonValueKind.String ? cell.GetString() ?? "Unknown" : "Unknown").ToArray() : null);
        }
        catch (JsonException) when (source == RecordSource.Server) { return null; }
    }

    private static bool Known(AssistantDevice device, string kind) => device switch
    {
        AssistantDevice.Cam1 => Cam1Kinds.Contains(kind),
        AssistantDevice.Cam2 => Cam2Kinds.Contains(kind),
        AssistantDevice.Cam3 => Cam3Kinds.Contains(kind),
        AssistantDevice.Agv2 => kind is "fault" or "stopped" or "completed" or "moving" or "marker_stop",
        _ => false
    };

    private static (bool? Pi, bool? Arduino) Connectivity(string? evidence)
    {
        if (evidence is null) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(evidence);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? (Bool(doc.RootElement, "piResponding"), Bool(doc.RootElement, "arduinoResponding")) : (null, null);
        }
        catch (JsonException) { return (null, null); }
    }

    private static string? String(JsonElement root, string key) =>
        root.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    // These values are displayed verbatim as server evidence, never sent to the language model.
    internal static string? DisplayField(string? text, int limit = 160)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string line = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= limit ? line : line[..(limit - 1)] + "…";
    }
    private static int? Int(JsonElement root, string key) =>
        root.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int value) ? value : null;
    private static bool? Bool(JsonElement root, string key) => root.TryGetProperty(key, out var item)
        ? item.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;
}

internal static class AssistantRecordText
{
    internal static string Describe(AssistantRecord row) => row.Kind switch
    {
        "LINE_STOPPED" => "메인 라인 표시가 가동 중에서 정지로 변경",
        "EMERGENCY_REQUESTED" => "PC 긴급 정지 요청 기록 · 실제 장비 정지 확인 필요",
        "CAMERA_LOST" => "카메라 영상 수신 끊김 기록",
        "CAMERA_RECOVERED" => "카메라 영상 수신 복구 기록",
        "ALARM_OPENED" => Fault(row.Error) + (row.ResolvedAt is { } resolved
            ? $" · 해결 기록 {AssistantLabels.Time(resolved)}" : ""),
        "ALARM_RESOLVED" => "복구 기록 · " + Fault(row.Error),
        "SERVER_ERROR" => (row.Result == "RESOLVED" ? "서버 오류 기록 · 해결 표시 · " : "서버 오류 기록 · 미해결 표시 · ") +
            (row.Device == AssistantDevice.Server ? "대상 장비 미확인 · " : "") + Fault(row.Error),
        "SUPPLY_STARTED" => "기어 공급 작업 시작 기록",
        "CYLINDER_STARTED" => "실린더 왕복 시작 기록",
        "SUPPLY_FINISHED" when row.Result == "COMPLETED" => "공급 완료 기록 · 투입 감지와 왕복 시간 종료",
        "SUPPLY_FINISHED" => "공급 중단 기록 · " + Fault(row.Error),
        "DEVICE_STATE" => row.SessionOpen == false ? "공급부 PC 세션 종료 기록" :
            $"공급부 상태 기록 · 라파 중계 {Reply(row.Relay)} · 아두이노 {Reply(row.Arduino)} · 영상 {Video(row.Camera)}",
        "CONNECTION_CHANGED" => row.Result == "DISCONNECTED" ? "작업자 연결 해제 기록" :
            $"장비 통신 · 라파 중계 {Reply(row.Relay)} · 아두이노 {Reply(row.Arduino)}",
        "AGV_LINK_LOST" => "AGV2 라파 중계 응답 확인 불가",
        "AGV_LINK_RECOVERED" => "AGV2 라파 중계 응답 재수신",
        "fault" => "AGV2 운행 오류 기록",
        "stopped" => "AGV2 정지 명령 처리 기록",
        "completed" => "AGV2 복귀 완료 기록",
        "moving" or "marker_stop" => "AGV2 운행 단계 기록",
        "CAM2_TOP" => "CAM2 상단 외관 검사 기록",
        "CAM2_SIDE" => "CAM2 측면 높이 검사 기록",
        "CAM2_FINAL" => "CAM2 최종 판정 · " + Verdict(row.Result),
        "OPERATION_STARTED" => "적재부 작업 시작 기록",
        "OPERATION_COMPLETED" => (row.Phase == "적재" ? "적재 단계" : "분류·집기 단계") + (row.Result switch
        {
            "FAILED" => " 작업 실패 기록",
            "CANCELLED" => " 후속 명령 취소 기록",
            _ => " 작업 절차 종료",
        }),
        "OBJECT_DETECTED" => "D22 물체 감지",
        "PALLET_INSPECTED" => "집기 전 카메라로 팔레트 칸 확인",
        "PALLET_REPLACED" => "카메라로 교체한 팔레트가 비어 있음을 확인",
        "PICKUP_STARTED" => "집기 시도 시작 기록",
        "PICKUP_RETRY" => $"집기 재시도 기록{Attempt(row.Attempt)}",
        "PICKUP_VERIFIED" when row.Result == "INFERRED_SUCCESS" => "D22 감지 해제 · 집기 추정 (직접 파지 측정 아님)",
        "PICKUP_VERIFIED" when row.Result == "FAILED" => $"D22 물체 감지 유지 · 집기 확인 실패{Attempt(row.Attempt)}",
        "PLACEMENT_STARTED" => "적재 시작 기록" + Slot(row.Slot),
        "PLACEMENT_INSPECTED" => (row.Result == "SUCCESS" ? "후퇴 후 적재 칸 영상 감지" : "후퇴 후 적재 칸 영상에서 물체 미확인") + Slot(row.Slot),
        "PLACEMENT_VERIFIED" => "적재 칸 물체를 카메라 영상으로 확인" + Slot(row.Slot),
        "STAGE_UPDATE" when row.Result == "COMMAND_ACK" => "목표 명령값 응답 확인 · 실제 위치 미측정",
        "MOTORS_ENABLED" => "모터 활성화 명령 응답 · 실제 위치 미측정",
        "BELT_STARTED" => "벨트 시작 명령 응답",
        "BELT_STOPPED" => "벨트 정지 명령 응답",
        "AUTOMATION_STOPPED" => "적재 자동 운전 중단 기록",
        _ => "단계 기록"
    };

    internal static string Verdict(string result) => result switch
    {
        "OK" or "PASS" or "정상" => "정상",
        "NG" or "DEFECT" or "불량" => "불량",
        "FAILED" => "측정 실패",
        "PENDING" or "대기" => "판정 대기",
        _ => "판정 코드 확인 불가"
    };

    internal static string Fault(string? code) => code switch
    {
        "CAMERA" => "카메라 영상 수신 오류",
        "SERIAL" => "라파 중계에서 아두이노 시리얼 응답 확인 실패",
        "LINK" or "STALE" => "장비 통신 연결 또는 갱신 응답 확인 실패",
        "AUTH" => "장비 중계 인증 응답 오류",
        "VERSION" => "장비 중계 프로토콜 확인 오류",
        "WATCHDOG" => "아두이노 통신 감시 정지 기록",
        "REMOTE_BUSY" => "장비 중계 사용 중 응답",
        "CYLINDER_ABORTED" => "실린더 왕복 중단 상태 기록",
        "ESTOP" => "긴급 정지 요청 기록",
        "STOPPED" => "작업 정지 기록",
        _ => "상세 원인 분류 불가"
    };

    internal static string Reply(bool? value) => value == true ? "응답 확인" : "응답 확인 불가";
    internal static string Video(bool? value) => value == true ? "수신 확인" : "수신 확인 불가";
    internal static bool ValidSlot(int? slot) => slot is >= 1 and <= 6;
    private static string Slot(int? slot) => ValidSlot(slot) ? $" · {slot}번 칸" : "";
    private static string Attempt(int? attempt) => attempt is > 0 and <= 20 ? $" · 시도 {attempt}회차" : "";
}
