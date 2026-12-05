using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin.Services;

/// <summary>관리 화면과 장치 어댑터 사이의 계약. 주소·인증·공통 프로토콜은 호스트가 소유합니다.</summary>
public interface IInspectionStationService : IInspectionService
{
    bool IsSimulation { get; }
    bool DeviceConnected { get; }
    event Action? SnapshotChanged;
    InterlockStatus Interlock { get; }
    CameraSettings? Camera { get; }
    InspectionRecipe? Recipe { get; }
    bool EquipmentReady { get; }
    bool EstopActive { get; }
    bool? SafetyStopActive => null;
    InspectionCameraFrame? GetLatestFrame(int channel) => null;
    bool RecipeApplied { get; }
    bool RecoveryVerified { get; }
    bool IsCameraConnected(int channel);
    IReadOnlyList<InspectionAlarm> Alarms { get; }
    int ActiveAlarmCount { get; }
    IReadOnlyList<InspectionResult> Results { get; }
    IReadOnlyList<InspectionCommandMessage> Messages { get; }
    IReadOnlyList<PerformanceSample> Performance { get; }
    string FailureRate { get; }
    long CancelledCount { get; }
    double ObservedFps { get; }
    string HeartbeatSummary { get; }
    void PrepareForRequest(InspectionRequest request);
    Task<OperationResult> CaptureOnlyAsync(CancellationToken cancellation = default);
    OperationResult ApplyCameraSettings(CameraSettings settings);
    OperationResult ApplyRecipe(InspectionRecipe recipe);
    void AcknowledgeAlarms();
    OperationResult CheckRecoveryStatus();
    void RequestStatus();
}
