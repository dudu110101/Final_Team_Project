using System.Windows.Input;
using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin;

public sealed partial class StationViewModel
{
    private readonly HashSet<long> _announcedFaults = [];
    private long? _selectedAlarmId;
    public event Action<InspectionNavigationRequest>? InspectionNavigationRequested;
    public event Action<InspectionAlarm>? EquipmentFaultDetected;

    public IReadOnlyList<DisplayOption<InspectionOperatingMode>> OperatingModeChoices { get; } =
    [new(InspectionOperatingMode.Manual, "직접 검사"), new(InspectionOperatingMode.Automatic, "자동 요청 받기")];
    public bool HasEquipmentProblem => _inspection.State == InspectionState.ERROR || HasActiveAlarms;
    public bool SelectedFrameHasProblem => HasEquipmentProblem || (SelectedFrame.Result.HasData && (SelectedFrame.Result.IsFailed || !SelectedFrame.Result.Pass));
    public bool HasProblemBanner => LoggedIn && (HasEquipmentProblem || _resultRows.FirstOrDefault()?.PredictedJudgement == VisionJudgement.NG);
    public bool CanStartInspection => LoggedIn && !Inspecting && !Running && _inspection.Interlock.Permit;
    public string ProblemBannerTitle => HasEquipmentProblem
        ? InspectionPresentation.Describe(_alarmRows.FirstOrDefault(a => a.ResolvedAt == null) ?? new(0, _inspection.ErrorCode ?? "ERROR", "검사 오류", DateTimeOffset.Now, true)).Title + " · 원인과 해결 보기"
        : "불량 제품이 있습니다 · 검사 결과 보기";
    public string ProblemBannerDetail => HasEquipmentProblem ? _inspection.Interlock.Summary.Replace("Recipe", "검사 기준").Replace("원인 해소·알람 확인·상태 점검·복구 승인 필요", "원인을 해결한 뒤 검사 준비를 다시 확인하세요")
        : _resultRows.FirstOrDefault() is { } result ? InspectionPresentation.ResultCause(result) : "";
    public string FriendlyRequestStatus => SelectedAlarm?.Code is "CAMERA_VIDEO_LOST"
        ? "메인 화면의 카메라 영상 경보를 확인하고 있습니다." : HasEquipmentProblem ? "새 검사 차단 · 문제 원인을 확인해 주세요" : _requestStatus.Split('·')[0].Trim() switch
    {
        "CACHED_RESULT" => "이미 처리한 요청입니다. 이전 결과를 보여주며 검사 수량은 늘지 않습니다.",
        "IN_PROGRESS" => "같은 요청을 이미 검사하고 있습니다. 중복 실행하지 않습니다.",
        "COMPLETE" => _resultRows.FirstOrDefault() is { } result ? $"검사를 마쳤습니다 · {InspectionPresentation.JudgementLabel(result.PredictedJudgement)}" : "검사를 마쳤습니다.",
        "BUSY" => "다른 검사가 진행 중입니다. 현재 검사가 끝난 뒤 새로 요청하세요.",
        "INTERLOCK" => "검사를 시작할 수 없습니다 · " + InterlockSummary,
        "ID_CONFLICT" => "같은 요청 번호의 내용을 바꿀 수 없습니다. 새 번호를 만들어 요청하세요.",
        "INSPECTION_ID_CONFLICT" => "이미 사용한 검사 번호입니다. 재검사는 새 검사 번호로 요청하세요.",
        "INVALID_REQUEST" => "요청 번호·제품 번호·제한시간을 확인하세요.",
        "CANCELLED" => "검사를 중단했습니다. 취소한 작업은 정상·불량으로 집계하지 않습니다.",
        "FRAME_TIMEOUT" or "INSPECTION_TIMEOUT" or "QR_READ_FAIL" or "CAMERA_DISCONNECTED" or "COMM_LOST" or "ESTOP_ACTIVE" or "PROCESS_UNRESPONSIVE" or "COMMAND_TIMEOUT" => ProblemBannerTitle,
        _ => _requestStatus.Replace("인터록", "검사 조건").Replace("Recipe", "검사 기준")
    };

    public InspectionAlarm? SelectedAlarm
    {
        get => _alarmRows.FirstOrDefault(a => a.Id == _selectedAlarmId)
            ?? _alarmRows.FirstOrDefault(a => a.ResolvedAt == null) ?? _alarmRows.FirstOrDefault();
        set { if (value != null && value.Id != _selectedAlarmId) { _selectedAlarmId = value.Id; Changed(); } }
    }
    public string SelectedProblemTitle => SelectedAlarm is { } alarm ? InspectionPresentation.Describe(alarm).Title : "현재 기록된 장비 오류가 없습니다";
    public string SelectedProblemCause => SelectedAlarm is { } alarm ? InspectionPresentation.Describe(alarm).Cause : "장비 상태와 검사 가능 조건을 확인할 수 있습니다.";
    public string SelectedProblemResolution => SelectedAlarm is { } alarm ? InspectionPresentation.Describe(alarm).Resolution : "문제가 발생하면 이곳에 원인과 해결 순서가 표시됩니다.";
    public string SelectedProblemState => SelectedAlarm is { } alarm
        ? $"{alarm.Time} · {alarm.State} · 진단 코드 {alarm.Code}" : "";
    public InspectionResult? SelectedProblemResult => SelectedAlarm is { } alarm
        ? _resultRows.FirstOrDefault(r => r.ErrorCode == alarm.Code && r.FinishedAt >= alarm.OccurredAt
            && (alarm.ResolvedAt == null || r.FinishedAt <= alarm.ResolvedAt)) : null;
    public bool HasSelectedProblemResult => SelectedProblemResult != null;
    public string SelectedProblemOutcome => SelectedProblemResult is { } result
        ? $"해당 검사: {result.ProductId}\n처리 결과: 검사 실패 · 판정 불가\n검사 번호: {result.InspectionId}"
        : SelectedAlarm?.Code is "CAMERA_VIDEO_LOST"
            ? (SelectedAlarm.ResolvedAt != null ? "영상 수신이 복구되었습니다." : "경보 이력에 영상 끊김이 기록되었습니다.")
        : SelectedAlarm == null ? "" : SelectedAlarm.ResolvedAt != null
            ? "검사 결과가 없는 상태에서 발견되었으며 해결된 문제입니다. 기존 제품의 결과를 이번 사고의 결과로 사용하지 않습니다."
            : "검사 결과가 없는 상태에서 발견된 문제입니다. 새 검사를 차단하고 있습니다. 기존 제품의 결과를 이번 결과로 사용하지 않습니다.";
    public bool SelectedResultIsProblem => SelectedResult?.HasProblem == true;
    public string SelectedResultCause => SelectedResult is { } result ? InspectionPresentation.ResultCause(result) : "검사 기록을 선택하면 정상·불량 이유와 측정값을 확인할 수 있습니다.";

    public ICommand OpenProblemCommand { get; private set; } = null!;
    public ICommand OpenSelectedProblemResultCommand { get; private set; } = null!;

    private void InitializeUserExperience()
    {
        OpenProblemCommand = new UiCommand(OpenProblem);
        OpenSelectedProblemResultCommand = new UiCommand(_ =>
        {
            if (SelectedProblemResult is { } result) OpenResult(result);
        });
    }

    private void OpenProblem(object? context)
    {
        if (!LoggedIn || _disposed) return;
        if (context is InspectionAlarm alarm)
        {
            _selectedAlarmId = alarm.Id;
            Changed();
            InspectionNavigationRequested?.Invoke(new(InspectionPanel.DeviceStatus, Alarm: alarm));
            return;
        }
        if (context is Frame frame)
        {
            if (frame.LiveImageUnavailable || frame.Record.ExecutionFailed || (HasEquipmentProblem && !frame.IsArchived)) { OpenEquipmentProblem(); return; }
            context = frame.Record;
        }
        if (context is Inspection record)
        {
            var match = _resultRows.FirstOrDefault(r => r.CommandId == record.CommandId);
            if (match != null) { OpenResult(match); return; }
            SetStatus("해당 장치 검사에 연결된 측정값이 없습니다.");
            return;
        }
        if (context is InspectionResult supplied) { OpenResult(supplied); return; }
        if (HasEquipmentProblem) OpenEquipmentProblem();
        else if (_resultRows.FirstOrDefault() is { } result) OpenResult(result);
        else InspectionNavigationRequested?.Invoke(new(InspectionPanel.DeviceStatus));
    }

    private void OpenEquipmentProblem()
    {
        var alarm = _alarmRows.FirstOrDefault(a => a.ResolvedAt == null) ?? _alarmRows.FirstOrDefault();
        if (alarm != null) SelectedAlarm = alarm;
        InspectionNavigationRequested?.Invoke(new(InspectionPanel.DeviceStatus, Alarm: alarm));
    }
    private void OpenResult(InspectionResult result)
    {
        if (result.IsSimulation) return;
        SelectedResult = result;
        Changed();
        InspectionNavigationRequested?.Invoke(new(InspectionPanel.Results, result));
    }
    private void AnnounceNewFaults()
    {
        if (_disposed || !LoggedIn) return;
        foreach (var alarm in _alarmRows.Where(a => a.CauseActive && a.ResolvedAt == null && !_announcedFaults.Contains(a.Id)).OrderBy(a => a.Id))
        {
            _announcedFaults.Add(alarm.Id);
            EquipmentFaultDetected?.Invoke(alarm);
        }
    }
}
