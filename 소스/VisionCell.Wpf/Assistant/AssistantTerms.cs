using System.Text.RegularExpressions;

namespace VisionCell.Wpf.Assistant;

// Plain words for the operator. Records keep their device codes; only text shown in the assistant
// (answers, report, strip, AI sentences, model input) is converted. The order matters: longer phrases first.
internal static class AssistantTerms
{
    private static readonly (Regex Pattern, string Plain)[] Rules =
    [
        (new(@"D22\s*감지\s*유지와\s*해제\s*시점"), "물체 감지 센서의 감지·해제 시점"),
        (new(@"D22\s*감지\s*유지에\s*따른\s*실패"), "집기 실패(센서에 기어 남음)"),
        (new(@"D22\s*물체\s*감지\s*유지\s*·\s*집기\s*확인\s*실패"), "집기 실패(센서에 기어 남음)"),
        (new(@"D22\s*감지\s*해제\s*·\s*집기\s*추정\s*\(직접\s*파지\s*측정\s*아님\)"), "집기 성공(센서로 추정)"),
        (new(@"집기\s*추정"), "집기 성공(센서로 추정)"),
        (new(@"D22\s*(?:적외선\s*)?(?:센서|감지)?\s*감지\s*유지"), "센서에 기어 남음"),
        (new(@"D22\s*(?:적외선\s*)?(?:센서\s*)?감지\s*해제"), "센서 비어 있음"),
        (new(@"D22\s*(?:적외선\s*)?(?:센서|물체\s*감지)"), "물체 감지 센서"),
        (new(@"D22"), "물체 감지 센서"),
        (new(@"라즈베리\s*파이\s*중계|라파\s*중계"), "중계기"),
        (new(@"라즈베리\s*파이|라파"), "중계기"),
        (new(@"아두이노\s*시리얼"), "제어보드"),
        (new(@"아두이노"), "제어보드"),
        (new(@"시리얼(?:\s*통신)?"), "제어보드 통신"),
        (new(@"영상\s*확인\s*적재"), "적재 확인(카메라)"),
        (new(@"PC\s*검사\s*(?:SQLite|이력)|검사\s*SQLite"), "검사 기록(PC)"),
        (new(@"중앙\s*서버\s*V5|V5\s*데이터베이스"), "중앙 서버"),
        (new(@"(?<![A-Za-z0-9])V5(?![0-9])"), "중앙 서버"),
        (new(@"카메라\s*영상\s*수신\s*끊김|영상\s*수신\s*끊김"), "카메라 화면 끊김"),
        (new(@"카메라\s*영상\s*수신"), "카메라 화면 수신"),
        (new(@"오래된\s*수신"), "최근 신호 없음"),
        (new(@"응답\s*확인\s*불가"), "연결 확인 안 됨"),
        (new(@"수신\s*확인\s*불가"), "수신 안 됨"),
        (new(@"메인\s*라인"), "라인 전체"),
        (new(@"AGV\s*2"), "운반 AGV"),
        (new(@"CAM\s*1"), "공급부"),
        (new(@"CAM\s*2"), "검사부"),
        (new(@"CAM\s*3"), "적재부"),
    ];
    private static readonly Regex Repeated = new(@"(공급부|검사부|적재부)\s*(?:·\s*)?\1");

    internal static string Plain(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        foreach (var (pattern, plain) in Rules) text = pattern.Replace(text, plain);
        // "CAM1 · 공급부 상태" would read "공급부 · 공급부 상태"; keep one.
        return Repeated.Replace(text, "$1");
    }

    // Evidence keeps the original device code so it can be matched against equipment and logs.
    internal static string DeviceWithCode(string device)
    {
        string plain = Plain(device);
        return plain == device ? device : $"{plain}({device})";
    }

    internal static AssistantFact Fact(AssistantFact row) => row with { Label = Plain(row.Label), Value = Plain(row.Value) };

    internal static AssistantEvidence Evidence(AssistantEvidence row) => row with
    {
        Device = DeviceWithCode(row.Device), Detail = Plain(row.Detail), Source = Plain(row.Source)
    };

    internal static AssistantReport Report(AssistantReport report) => report with
    {
        Kpis = report.Kpis.Select(item => item with { Label = Plain(item.Label) }).ToArray(),
        Processes = report.Processes.Select(row => new AssistantProcessRow(Plain(row.Name), Plain(row.Done),
            Plain(row.Failures), Plain(row.Issues))).ToArray(),
        Timeline = report.Timeline.Select(row => row with { Device = Plain(row.Device), Text = Plain(row.Text) }).ToArray(),
        Defects = Plain(report.Defects), Badges = report.Badges.Select(Plain).ToArray()
    };
}
