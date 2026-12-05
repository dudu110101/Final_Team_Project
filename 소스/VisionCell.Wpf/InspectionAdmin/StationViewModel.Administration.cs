using System.Windows.Input;
using VisionCell.InspectionAdmin.Models;
using VisionCell.InspectionAdmin.Services;

namespace VisionCell.InspectionAdmin;

public sealed partial class StationViewModel
{
    public bool HasSelectedProblem => SelectedAlarm != null;
    public string ConnectionBadge => _inspection.DeviceConnected ? "장치 연결됨" : "장치 미연결";
    public string DeviceStatus => _inspection.DeviceConnected ? "응답 정상" : "미연결";
    public string Camera1Status => CameraStatus(0);
    public string Camera2Status => CameraStatus(1);
    public string Camera3Status => CameraStatus(2);
    private string CameraStatus(int channel) => _inspection is RealInspectionService service
        ? service.CameraStatus(channel) : _inspection.IsCameraConnected(channel) ? "연결됨" : "미연결";
    public string ReadyStatus => EquipmentReady ? "준비됨" : "준비 안 됨";
    public string SafetyStatus => _inspection.SafetyStopActive switch
        { true => "정지 신호 활성", false => "정지 신호 없음", null => "미수신" };
    public string RecipeStatus => RecipeIsApplied ? "적용됨" : "미수신";
    public bool CanCheckDevice => LoggedIn && !Inspecting;
    public bool CanStopInspection => LoggedIn && (Running || Paused || Inspecting);
    public bool CanApplyCameraSettings => CanConfigure && Camera1Connected;
    public string AdministratorTestHint => !_inspection.DeviceConnected
        ? "장치를 연결한 뒤 상태 확인 → 단일 촬영 → 단일 검사 순서로 점검하세요."
        : "카메라 연결과 검사 준비를 확인한 뒤 촬영·검사 결과를 확인하세요.";
    public string ServerResultLabel => SelectedResult?.ServerFinalJudgement ?? "미수신";
    public string SelectedProductLabel => SelectedResult?.ProductId ?? "—";
    public string SelectedVisionLabel => SelectedResult?.ResultLabel ?? "미수집";
    public string SelectedRecipeLabel => SelectedResult?.Recipe.Label ?? "미수신";
    public string SelectedRecipePart => SelectedResult?.Recipe.PartNo ?? "미수신";
    public string AppliedRuleSummary => !RecipeIsApplied || _inspection.Recipe is not { } recipe ? "검사 기준을 아직 받지 않았습니다." :
        $"품번  {recipe.PartNo}\n구멍  {(recipe.HoleRequired ? "필요" : "불필요")}\n직경  {recipe.HoleMinMm:F2}~{recipe.HoleMaxMm:F2} mm\n톱니  {recipe.ExpectedToothCount}개\n이물질 허용  {recipe.ForeignObjectMaxCount}개";
    public string ServerResultHint => "중앙 서버에서 수신한 최종 판정을 표시합니다.";
    public string InspectionCountLabel => "현재 세션 검사 수량";
    public string StateHistoryDisplay => _inspection.History.Count == 0 ? "운영 기록이 없습니다." : string.Join(Environment.NewLine,
        _inspection.History.Reverse().Select(t => $"{t.OccurredAt:HH:mm:ss}  {InspectionPresentation.StateLabel(t.From)} → {InspectionPresentation.StateLabel(t.To)}"));
    public ICommand DeviceStatusCommand { get; private set; } = null!;
    public string ProductIdForTest { get; set; } = "";
    public IReadOnlyList<MeasurementComparison> AdministratorMeasurements => MeasurementComparisons;

    private void InitializeAdministration()
    {
        DeviceStatusCommand = new UiCommand(_ =>
        {
            if (!CanCheckDevice) return;
            _transport.RequestStatus();
            SetStatus(_inspection.DeviceConnected ? "상태를 요청했습니다. 장치에서 수신한 정보를 확인하세요." : "장치 미연결 · 연결 담당 프로그램과 통신 설정을 확인하세요.");
        });
    }
}
