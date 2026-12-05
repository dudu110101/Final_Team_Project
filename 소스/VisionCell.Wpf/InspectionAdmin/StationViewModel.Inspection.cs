using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin;

public sealed partial class StationViewModel
{
    private readonly string _sessionId = Guid.NewGuid().ToString("N")[..8];
    private InspectionOperatingMode _operatingMode = InspectionOperatingMode.Manual;
    private InspectionResult? _selectedResult;
    private IReadOnlyList<InspectionResult> _resultRows = [];
    private IReadOnlyList<InspectionAlarm> _alarmRows = [];
    private IReadOnlyList<InspectionCommandMessage> _messageRows = [];
    private IReadOnlyList<PerformanceSample> _performanceRows = [];
    private CameraSettings? _displayedCamera;
    private static readonly JsonSerializerOptions PreviewJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public IReadOnlyList<InspectionOperatingMode> OperatingModes { get; } = Enum.GetValues<InspectionOperatingMode>();
    public InspectionOperatingMode OperatingMode
    {
        get => _operatingMode;
        set
        {
            if (value == _operatingMode) return;
            if (!CanConfigure || !Enum.IsDefined(value)) { _requestStatus = "모드 변경 거부 · 진행 중 검사/연속 운전을 먼저 정지하세요."; Changed(); return; }
            _line.SetDrive(DriveState.Stopped);
            _operatingMode = value;
            Changed();
        }
    }
    public bool CanConfigure => LoggedIn && !Inspecting && !Running;
    public bool Camera1Connected => _inspection.IsCameraConnected(0);
    public bool EquipmentReady => _inspection.EquipmentReady;
    public bool RecipeIsApplied => _inspection.RecipeApplied;
    public InterlockStatus Interlock => _inspection.Interlock;
    public string InterlockSummary => _inspection.Interlock.Summary.Replace("Recipe", "검사 기준").Replace("원인 해소·알람 확인·상태 점검·복구 승인 필요", "원인을 해결하고 검사 준비를 다시 확인하세요").Replace("검사 진행 중 (BUSY)", "다른 검사가 진행 중입니다");
    public string CameraSummary => Camera1Connected && _inspection.Camera is { } settings ? settings.Label : "카메라 설정 미수집";
    public string RecipeSummary => _inspection.RecipeApplied && _inspection.Recipe is { } recipe ? $"{recipe.Label} / {recipe.PartNo} · 적용됨" : "검사 기준 미수신";
    public string HeartbeatSummary => _inspection.HeartbeatSummary.Replace("Normal", "정상 응답").Replace("Delayed", "응답 지연").Replace("Stopped", "응답 중단").Replace("TX", "보냄").Replace("RX", "받음");
    public string RecoverySummary => _inspection.RecoveryVerified ? "상태가 정상입니다 · 내용을 확인한 뒤 ‘검사 다시 준비’를 누르세요" : "원인 해결 → 내용 확인 → 복구 상태 확인 → 검사 다시 준비";
    public string ModeSummary => _operatingMode == InspectionOperatingMode.Manual ? "수동" : "자동";
    public string NewTrialSummary => $"검사 {InspectionResults.Count}건 · 실패율 {_inspection.FailureRate} · 취소 {_inspection.CancelledCount}건";
    public string FpsSummary => double.IsFinite(_inspection.ObservedFps) ? $"장치 FPS · {_inspection.ObservedFps:F1}" : "장치 FPS · 미수집";
    public string PerformanceSummary => _performanceRows.FirstOrDefault() is { } sample
        ? $"촬영 {sample.FrameMs:F0} ms / 분석 {sample.InspectionMs:F0} ms / 전체 {sample.TotalMs:F0} ms"
        : "처리 시간 · 미수집";
    public string ChartScale => _performanceRows.Count == 0 ? "0 ms" : $"최대 {_performanceRows.Take(30).Max(p => p.TotalMs):F0} ms · 최근 {Math.Min(30, _performanceRows.Count)}건 (오래된 순 →)";
    public PointCollection PerformancePoints
    {
        get
        {
            var samples = _performanceRows.Take(30).Reverse().ToArray();
            double max = Math.Max(1, samples.Select(p => p.TotalMs).DefaultIfEmpty(1).Max());
            if (samples.Length == 1) return new PointCollection(new[] { new Point(12, 15), new Point(14, 15) });
            return new PointCollection(samples.Select((p, i) => new Point(
                12 + i * 576.0 / Math.Max(1, samples.Length - 1), 145 - p.TotalMs / max * 130)));
        }
    }
    public IReadOnlyList<InspectionResult> InspectionResults => _resultRows;
    public IReadOnlyList<InspectionAlarm> InspectionAlarms => _alarmRows;
    public IReadOnlyList<InspectionCommandMessage> CommandMessages => _messageRows;
    public IReadOnlyList<PerformanceSample> PerformanceRows => _performanceRows;
    public InspectionResult? SelectedResult
    {
        get => _selectedResult ?? _resultRows.FirstOrDefault();
        set { if (value != _selectedResult) { _selectedResult = value; Changed(); } }
    }
    public string SelectedResultSummary => SelectedResult is { } r
        ? $"{r.CommandId} / {r.ProductId} / {r.InspectionId} · {r.Recipe.Label} · 비전 결과 {r.ResultLabel} · {r.ErrorCode ?? "검사 완료"}"
        : "선택한 검사 결과가 없습니다.";
    public IReadOnlyList<MeasurementComparison> MeasurementComparisons
    {
        get
        {
            if (SelectedResult is not { } r) return Array.Empty<MeasurementComparison>();
            return new[]
            {
                new MeasurementComparison("구멍 유무", F(r.Truth.HolePresent), F(r.Prediction.HolePresent), "bool", r.Prediction.HolePresent == null ? r.Prediction.FailureReason : ""),
                new("구멍 직경", F(r.Truth.HoleDiameterMm), F(r.Prediction.HoleDiameterMm), "mm", r.Prediction.HoleDiameterMm == null ? r.Prediction.FailureReason : ""),
                new("톱니 개수", F(r.Truth.ToothCount), F(r.Prediction.ToothCount), "count", r.Prediction.ToothCount == null ? r.Prediction.FailureReason : ""),
                new("이물질 개수", F(r.Truth.ForeignObjectCount), F(r.Prediction.ForeignObjectCount), "count", r.Prediction.ForeignObjectCount == null ? r.Prediction.FailureReason : ""),
                new("QR 적재 슬롯", F(r.Truth.QrSlot), F(r.Prediction.QrSlot), "1~6", r.Prediction.QrSlot == null ? r.Prediction.FailureReason : "")
            };
        }
    }
    public string MeasurementPayloadPreview => SelectedResult is { } r
        ? JsonSerializer.Serialize(new { measurements = r.Prediction.ToMeasurements(r.Recipe.HoleRequired) }, PreviewJson)
        : "{}";
    public string CommandMessagePreview => _messageRows.FirstOrDefault() is { } message
        ? JsonSerializer.Serialize(new { source = "DEVICE", message }, PreviewJson) : "{}";

    public string CameraWidth { get; set; } = "";
    public string CameraHeight { get; set; } = "";
    public string CameraFps { get; set; } = "";
    public string CameraExposure { get; set; } = "";
    public ICommand CaptureOnceCommand { get; private set; } = null!;
    public ICommand ApplyCameraCommand { get; private set; } = null!;
    public ICommand AcknowledgeAlarmsCommand { get; private set; } = null!;
    public ICommand CheckStatusCommand { get; private set; } = null!;

    private void InitializeInspectionControls()
    {
        CaptureOnceCommand = new UiCommand(_ => { _ = CaptureOnceAsync(); });
        ApplyCameraCommand = new UiCommand(_ =>
        {
            if (!CanApplyCameraSettings) { SetStatus("카메라 연결 및 검사 정지 상태를 확인하세요."); return; }
            if (!int.TryParse(CameraWidth, out int width) || !int.TryParse(CameraHeight, out int height)
                || !int.TryParse(CameraFps, out int fps) || !Number(CameraExposure, out double exposure))
            { SetStatus("카메라 설정에 올바른 숫자를 입력하세요."); return; }
            SetStatus(_inspection.ApplyCameraSettings(new(width, height, fps, exposure)).Message);
        });
        AcknowledgeAlarmsCommand = new UiCommand(_ => { _inspection.AcknowledgeAlarms(); SetStatus("문제 내용을 확인했습니다. 원인이 남아 있으면 검사를 다시 준비할 수 없습니다."); });
        CheckStatusCommand = new UiCommand(_ => { _transport.RequestStatus(); SetStatus(_inspection.CheckRecoveryStatus().Message); });
    }

    public async Task<OperationResult> CaptureOnceAsync()
    {
        if (!CanRequestSingle) return new(false, "수동 모드에서 단일 촬영하세요.");
        var pending = _inspection.CaptureOnlyAsync(_lifetime.Token);
        Changed();
        var result = await pending;
        if (!_disposed) SetStatus(result.Message);
        return result;
    }
    private void RefreshInspectionSnapshots()
    {
        var camera = Camera1Connected ? _inspection.Camera : null;
        if (_displayedCamera != camera)
        {
            _displayedCamera = camera;
            CameraWidth = camera?.Width.ToString() ?? "";
            CameraHeight = camera?.Height.ToString() ?? "";
            CameraFps = camera?.Fps.ToString() ?? "";
            CameraExposure = camera?.ExposureMs.ToString(CultureInfo.InvariantCulture) ?? "";
        }
        var results = _inspection.Results.Where(r => !r.IsSimulation).ToArray();
        foreach (var result in results.Reverse()) RecordResult(result);
        if (!_resultRows.SequenceEqual(results)) _resultRows = results;
        var alarms = _inspection.Alarms;
        if (!_alarmRows.SequenceEqual(alarms)) _alarmRows = alarms;
        var messages = _inspection.Messages;
        if (!_messageRows.SequenceEqual(messages)) _messageRows = messages;
        var performance = _inspection.Performance;
        if (!_performanceRows.SequenceEqual(performance)) _performanceRows = performance;
    }
    private void SetStatus(string message) { _requestStatus = message; Changed(); }
    private static bool Number(string value, out double number) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);
    private static string F(object? value) => value is null ? "미측정" : value is bool b ? (b ? "있음" : "없음") : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
}

public sealed record MeasurementComparison(string Item, string Truth, string Prediction, string Unit, string? FailureReason);
