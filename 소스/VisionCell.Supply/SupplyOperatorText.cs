using System.Text.RegularExpressions;

namespace VisionCell.Supply;

/// <summary>Formats controller diagnostics and previously saved supply records for the operator.</summary>
public static partial class SupplyOperatorText
{
    public static string Describe(string text)
    {
        if (!MotorLabel().IsMatch(text)) return text;

        text = text
            .Replace("M2~M6 복귀 완료 · 투입구 감지 5초 초과 · 실린더 시작 전 정지",
                "투입구에서 5초 동안 기어가 감지되지 않아 실린더 작동 전에 멈췄습니다.")
            .Replace("M2~M6 복귀 완료 · 기어 감지 대기", "투입구에서 기어를 기다리는 중")
            .Replace("초기 자세 · M2~M6 출력 중 · M1 대기", "팔을 초기 자세로 맞추는 중")
            .Replace("M2~M6 출력 유지 · 초기 자세를 눌러 M1까지 초기화하세요.",
                "팔 자세를 유지하고 있습니다. 초기 자세를 눌러 받침대도 복귀시키세요.")
            .Replace("경유 중 M6 명령값이 변경됐습니다. 현재 출력을 확인하세요.",
                "이동 중 집게 설정이 바뀌었습니다. 집게 상태를 확인하세요.")
            .Replace("경유에서 M6은 집기 완료값을 유지합니다. M6을 실행 그룹에서 빼세요.",
                "이동 중에는 집게가 닫힌 자세를 유지해야 합니다. 티칭 파일의 이동 순서를 확인하세요.");

        return MotorLabel().Replace(text, match => match.Value switch
        {
            "M1" => "받침 회전축",
            "M6은" => "집게는",
            "M6을" => "집게를",
            "M6이" or "M6이(가)" => "집게가",
            "M6" => "집게",
            "M2~M6" => "팔과 집게",
            "M1~M6" => "로봇팔과 집게",
            "M1~M5" => "로봇팔",
            _ => "팔 관절"
        });
    }

    // Keep identifiers such as CAM1 and filenames such as M1.json intact.
    [GeneratedRegex(@"(?<![A-Za-z0-9_/\\])(?:M6(?:이\(가\)|[은을이])|M[1-6](?:~M[1-6])?)(?![A-Za-z0-9_./\\])")]
    private static partial Regex MotorLabel();
}
