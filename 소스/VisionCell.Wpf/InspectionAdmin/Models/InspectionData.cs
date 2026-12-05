namespace VisionCell.InspectionAdmin.Models;

public enum VisionJudgement { OK, NG, INVALID }
public enum InspectionOperatingMode { Manual, Automatic }
public sealed record OperationResult(bool Success, string Message);
public sealed record InspectionCameraFrame(int Channel, string ImageUri, DateTimeOffset CapturedAt);

// 중앙 서버 측정 항목과 이름·단위를 맞추되, 내부 메타데이터를 서버 요청 본문과 분리합니다.
public sealed record VisionMeasurements(bool? HolePresent, double? HoleDiameterMm,
    int? ToothCount, int? ForeignObjectCount, int? QrSlot, string? FailureReason = null)
{
    public static VisionMeasurements Unavailable(string reason) => new(null, null, null, null, null, reason);
    public IReadOnlyList<MeasurementValue> ToMeasurements(bool holeRequired)
    {
        // QR 실패 등으로 제품-측정 연결이 무효이면 서버용 배열도 정상값으로 내보내지 않습니다.
        bool invalid = FailureReason != null;
        return new MeasurementValue[]
        {
            new("HOLE_PRESENT", !invalid && HolePresent.HasValue ? (HolePresent.Value ? 1 : 0) : null, "bool", !invalid && HolePresent.HasValue ? null : FailureReason ?? "MEASUREMENT_UNAVAILABLE"),
            new("HOLE_SIZE", invalid ? null : HoleDiameterMm, "mm", !invalid && HoleDiameterMm.HasValue ? null : FailureReason ?? "HOLE_NOT_MEASURABLE"),
            new("TOOTH_COUNT", invalid ? null : ToothCount, "count", !invalid && ToothCount.HasValue ? null : FailureReason ?? "MEASUREMENT_UNAVAILABLE"),
            new("FOREIGN_OBJECT", invalid ? null : ForeignObjectCount, "count", !invalid && ForeignObjectCount.HasValue ? null : FailureReason ?? "MEASUREMENT_UNAVAILABLE")
        }.Where(m => holeRequired || m.ItemCode != "HOLE_SIZE").ToArray();
    }
}
public sealed record MeasurementValue(string ItemCode, double? MeasuredValue, string Unit, string? FailureReason);

public sealed record InspectionRecipe(string RecipeId, int Version, string PartNo,
    bool HoleRequired, double HoleMinMm, double HoleMaxMm, int ExpectedToothCount, int ForeignObjectMaxCount)
{
    public string Label => $"{RecipeId} v{Version}";
}

public sealed record CameraSettings(int Width, int Height, int Fps, double ExposureMs)
{
    public string Label => $"{Width}×{Height} / {Fps} fps / 노출 {ExposureMs:F1} ms";
}
public sealed record InterlockStatus(bool CameraConnected, bool CameraReady, bool EquipmentReady,
    bool RecipeApplied, bool EstopActive, bool CommunicationHealthy, bool InspectionBusy,
    bool RecoveryRequired, IReadOnlyList<string> BlockingReasons)
{
    public bool Permit => BlockingReasons.Count == 0;
    public string Summary => Permit ? "검사 허용" : string.Join(" / ", BlockingReasons);
}

public sealed record InspectionAlarm(long Id, string Code, string Description, DateTimeOffset OccurredAt,
    bool CauseActive, bool Acknowledged = false, DateTimeOffset? ResolvedAt = null)
{
    public string State => ResolvedAt != null ? "해결 완료" : CauseActive ? "문제 지속 중" : Acknowledged ? "검사 재준비 대기" : "내용 확인 필요";
    public string DisplayTitle => InspectionPresentation.Describe(this).Title;
    public string Time => OccurredAt.ToString("HH:mm:ss");
}
public sealed record InspectionCommandMessage(DateTimeOffset Time, string Type, string CommandId,
    string ProductId, string InspectionId, string Code, string Message, bool IsReplay = false);
public sealed record PerformanceSample(string CommandId, DateTimeOffset FinishedAt, double FrameMs,
    double InspectionMs, double TotalMs, double CpuPercent, VisionJudgement Judgement, string? ErrorCode);
