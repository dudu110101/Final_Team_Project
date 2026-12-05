namespace VisionCell.InspectionAdmin.Models;

public enum InspectionPanel { DeviceStatus, CameraSettings, Results, Performance, AdministratorTest, Developer = AdministratorTest }
public sealed record InspectionNavigationRequest(InspectionPanel Panel, InspectionResult? Result = null, InspectionAlarm? Alarm = null);
public sealed record DisplayOption<T>(T Value, string Label);
public sealed record InspectionFaultNotice(long AlarmId, string Title, string Cause, string Resolution, string Code);

/// <summary>검사 실행 규칙은 그대로 두고 화면에 표시할 용어와 조치 안내를 제공합니다.</summary>
public static class InspectionPresentation
{
    public static string StateLabel(InspectionState state) => state switch
    {
        InspectionState.IDLE => "검사 요청 대기",
        InspectionState.READY => "검사 준비 완료",
        InspectionState.CAPTURING => "사진 촬영 중",
        InspectionState.INSPECTING => "영상 분석 중",
        InspectionState.REPORTING => "결과 정리 중",
        InspectionState.COMPLETE => "검사 완료",
        InspectionState.ERROR => "장비 오류 · 원인 확인 필요",
        _ => "상태 확인 필요"
    };

    public static string JudgementLabel(VisionJudgement judgement) => judgement switch
    {
        VisionJudgement.OK => "정상",
        VisionJudgement.NG => "불량",
        _ => "검사 실패 · 판정 불가"
    };

    public static InspectionFaultNotice Describe(InspectionAlarm alarm)
    {
        var notice = alarm.Code switch
        {
        "CAMERA_VIDEO_LOST" => Notice("카메라 영상 수신 끊김", alarm.Description,
                "카메라와 라즈베리파이의 전원 및 네트워크를 확인하세요. 메인 화면의 ‘영상 연결’에서 카메라 주소를 확인한 뒤 영상 수신이 복구되는지 확인하세요."),
        "CAMERA_DISCONNECTED" => Notice("카메라 연결이 끊겼습니다", "카메라 연결을 확인할 수 없어 새 검사를 차단했습니다.",
            "연결되지 않은 카메라를 다시 연결하세요. 이후 ‘내용 확인 → 복구 상태 확인 → 검사 다시 준비’를 진행하세요."),
        "FRAME_TIMEOUT" => Notice("사진을 제한시간 안에 가져오지 못했습니다", "촬영 시간이 제한을 넘어서 이번 검사를 실패로 처리했습니다.",
            "카메라 연결·영상 수신과 촬영 설정을 확인하세요. 원인을 해결한 뒤 복구 상태를 확인하세요."),
        "INSPECTION_TIMEOUT" => Notice("영상 분석 시간이 초과되었습니다", "분석이 제한시간 안에 끝나지 않아 결과를 확정하지 못했습니다.",
            "검사 프로그램의 동작과 분석 설정을 확인하세요. 원인을 해결한 뒤 복구 절차를 진행하세요."),
        "QR_READ_FAIL" => Notice("제품의 QR을 읽지 못했습니다", "적재 위치를 확인할 수 없어 이번 결과를 유효한 검사로 처리하지 않았습니다.",
            "QR의 상태·위치·조명을 확인하세요. 원인을 해결한 뒤 새 검사 요청으로 다시 확인하세요."),
        "COMM_LOST" => Notice("연결 확인 응답이 끊겼습니다", "검사 장치에서 응답이 오지 않아 새 검사를 차단했습니다.",
            "검사 장치 전원·네트워크·프로그램을 확인하세요. 정상 응답을 수신한 뒤 복구 절차를 진행하세요."),
        "ESTOP_ACTIVE" => Notice("정지 신호가 활성화되었습니다", "장치에서 받은 정지 신호로 검사를 차단했습니다.",
            "현장 정지 원인을 확인하고 장치 담당 절차에 따라 해제하세요. 정상 상태 수신 후 검사 복구를 진행하세요."),
        "PROCESS_UNRESPONSIVE" => Notice("검사 작업이 진행되지 않습니다", "연결 응답과 별도로 검사 작업이 멈춘 상태를 감지했습니다.",
            "검사 프로그램의 진행 상태를 확인하세요. 원인 해소 후 내용 확인·복구 상태 확인·검사 다시 준비를 진행하세요."),
        "EQUIPMENT_NOT_READY" => Notice("검사 장비 준비가 해제되었습니다", "검사 도중 준비 신호가 꺼져 이번 작업을 중단했습니다.",
            "검사 장치의 준비 조건을 확인하세요. 정상 준비 신호를 받은 뒤 복구 상태를 확인하세요."),
        "COMMAND_TIMEOUT" => Notice("검사 전체 제한시간이 초과되었습니다", "요청에 지정한 시간 안에 검사 전체 과정을 끝내지 못했습니다.",
            "요청 제한시간과 촬영·분석 처리 기록을 확인하세요. 원인을 해결하고 복구한 뒤 새 요청으로 검사하세요."),
        _ => Notice("검사 작업에 문제가 발생했습니다", alarm.Description,
            "진단 코드와 검사 기록을 확인하세요. 원인을 해소하고 내용 확인·복구 상태 확인·검사 다시 준비를 진행하세요.")
        };
        return notice with { AlarmId = alarm.Id, Code = alarm.Code };
    }

    public static string ResultCause(InspectionResult result)
    {
        if (result.ErrorCode != null)
        {
            var alarm = new InspectionAlarm(0, result.ErrorCode, result.ErrorCode, result.FinishedAt, true);
            return Describe(alarm).Cause;
        }
        if (result.PredictedJudgement == VisionJudgement.OK) return "측정한 비전 항목이 적용된 검사 기준을 만족합니다.";
        var reasons = new List<string>();
        var value = result.Prediction;
        var recipe = result.Recipe;
        if (value.HolePresent != recipe.HoleRequired) reasons.Add(recipe.HoleRequired ? "필요한 구멍이 없습니다" : "구멍이 없어야 하는 제품에 구멍이 있습니다");
        if (recipe.HoleRequired && (value.HoleDiameterMm < recipe.HoleMinMm || value.HoleDiameterMm > recipe.HoleMaxMm))
            reasons.Add($"구멍 직경 {value.HoleDiameterMm:F2} mm (허용 {recipe.HoleMinMm:F2}~{recipe.HoleMaxMm:F2} mm)");
        if (value.ToothCount != recipe.ExpectedToothCount) reasons.Add($"톱니 {value.ToothCount}개 (기준 {recipe.ExpectedToothCount}개)");
        if (value.ForeignObjectCount > recipe.ForeignObjectMaxCount) reasons.Add($"이물질 {value.ForeignObjectCount}개 (허용 {recipe.ForeignObjectMaxCount}개)");
        return reasons.Count == 0 ? "항목별 측정값과 검사 기준을 확인하세요." : string.Join(" / ", reasons);
    }

    private static InspectionFaultNotice Notice(string title, string cause, string resolution) => new(0, title, cause, resolution, "");
}
