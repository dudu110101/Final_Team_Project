using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin.Services;

/// <summary>장치 어댑터가 제공하지 않은 상태와 명령을 미연결로 처리합니다.</summary>
public class RealInspectionService : IInspectionStationService
{
    public bool IsSimulation => false;
    public bool DeviceConnected => false;
    public InspectionState State => InspectionState.IDLE;
    public bool IsBusy => false;
    public string? ErrorCode => "REAL_NOT_IMPLEMENTED";
    public IReadOnlyList<InspectionTransition> History => Array.Empty<InspectionTransition>();
    public event Action<InspectionTransition>? StateChanged { add { } remove { } }
    public virtual event Action? SnapshotChanged { add { } remove { } }
    public InterlockStatus Interlock => new(false, false, false, false, false, false, false, false,
        ["장치 미연결 · 연결 상태를 확인하세요"]);
    public CameraSettings? Camera => null;
    public InspectionRecipe? Recipe => null;
    public bool EquipmentReady => false;
    public bool EstopActive => false;
    public bool RecipeApplied => false;
    public bool RecoveryVerified => false;
    public virtual bool IsCameraConnected(int channel) => false;
    public virtual string CameraStatus(int channel) => IsCameraConnected(channel) ? "연결됨" : "미연결";
    public virtual IReadOnlyList<InspectionAlarm> Alarms => [];
    public virtual int ActiveAlarmCount => 0;
    public IReadOnlyList<InspectionResult> Results => [];
    public IReadOnlyList<InspectionCommandMessage> Messages => [];
    public IReadOnlyList<PerformanceSample> Performance => [];
    public string FailureRate => "미수집";
    public long CancelledCount => 0;
    public double ObservedFps => double.NaN;
    public string HeartbeatSummary => "장치 미연결";
    public bool Prepare() => false;
    public bool ResetError() => false;
    public void Stop() { }
    public void PrepareForRequest(InspectionRequest request) { }
    public Task<OperationResult> CaptureOnlyAsync(CancellationToken cancellation = default) => Task.FromResult(Unavailable());
    public OperationResult ApplyCameraSettings(CameraSettings settings) => Unavailable();
    public OperationResult ApplyRecipe(InspectionRecipe recipe) => Unavailable();
    public void AcknowledgeAlarms() { }
    public OperationResult CheckRecoveryStatus() => Unavailable();
    public void RequestStatus() { }
    public Task<InspectionRunOutcome> InspectAsync(InspectionRequest request, CancellationToken cancellation = default)
        => Task.FromResult(new InspectionRunOutcome(InspectionRunStatus.Rejected, "REAL_NOT_IMPLEMENTED", "장치 미연결 · 통신 어댑터를 먼저 등록하세요."));
    public virtual void Dispose() { }
    private static OperationResult Unavailable() => new(false, "장치 미연결 · 상태를 확인할 수 없습니다.");
}
