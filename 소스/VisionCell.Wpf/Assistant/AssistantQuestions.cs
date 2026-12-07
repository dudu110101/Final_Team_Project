using System.Text;
using System.Text.RegularExpressions;

namespace VisionCell.Wpf.Assistant;

internal enum AssistantMode { Free, Current, Stop, Report }

internal sealed record AssistantTool(string Name, string Label, string Description,
    Func<AssistantSnapshot, AssistantQuestion, AssistantSection> Read)
{
    internal object Definition => new
    {
        type = "function",
        function = new { name = Name, description = Description,
            parameters = new { type = "object", properties = new { }, additionalProperties = false } }
    };
}

internal sealed record AssistantQuestion(AssistantMode Mode, string[] Topics, AssistantDevice[]? Devices = null,
    bool Today = false, string? Unsupported = null, bool ExplainCause = false, AssistantTopic? Shortcut = null,
    bool Detailed = false, AssistantAnswer? BasisOf = null)
{
    internal bool ReadsWorkRecords => Topics.Contains("work_records");
    internal bool ReadArchive => AssistantFacts.Includes(Devices, AssistantDevice.Cam2) &&
        (Mode is AssistantMode.Current or AssistantMode.Report || Topics.Contains("today_counts") || Topics.Contains("defect_types") || ReadsWorkRecords);

    internal string PromptLabel => Mode switch
    {
        AssistantMode.Current => "현재 공정 현황과 오늘 수량",
        AssistantMode.Stop => "최근 정지·오류의 전후 기록과 가능한 원인",
        AssistantMode.Report => "오늘 작업 보고서",
        _ => string.Join(" · ", AssistantTools.All.Where(tool => Topics.Contains(tool.Name)).Select(tool => tool.Label)) +
            (Devices is { } selected ? " · 대상 " + string.Join(", ", selected.Select(AssistantLabels.Device)) : "") +
            (Today ? " · 오늘" : "")
    };

    internal static AssistantQuestion Preset(AssistantMode mode) => new(mode, []);

    internal static AssistantQuestion Parse(string input, AssistantQuestion? previous = null, AssistantAnswer? previousAnswer = null)
    {
        string question = Regex.Replace(input.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), @"\s+", "");
        bool Has(params string[] terms) => terms.Any(term => question.Contains(term, StringComparison.Ordinal));
        if (Has("어제", "그제", "며칠전", "이전날", "지난", "작년", "전일", "저번", "전주", "비교", "전월", "내일", "주간", "월간", "누적") ||
            Regex.IsMatch(question, @"\d{1,2}(?:월\d{1,2}일|일전)|(?<!\d)\d{4}[-./]\d{1,2}(?!\d)|(?<!\d)\d{1,2}[-/]\d{1,2}(?!\d)"))
            return new(AssistantMode.Free, [], Unsupported: "오늘, 현재 상태, 최근 두 시간 조회를 지원합니다. 이전 기간의 비교 기준이 없습니다.");
        if (Has("추적", "제품별", "제품id", "제품아이디", "제품번호", "qr별", "qr번호"))
            return new(AssistantMode.Free, [], Unsupported: AssistantFacts.ProductTraceLimit);
        if (Has("켜줘", "꺼줘", "멈춰줘", "시작해", "정지해줘", "운전해", "실행해", "바꿔줘", "가동해", "움직여", "강제해제", "제어해"))
            return new(AssistantMode.Free, [], Unsupported: "AI 도우미에서 가능한 작업은 공정 기록과 상태 조회입니다.");
        if (Regex.IsMatch(question, @"cam[0-9]+|agv[0-9]+") && Regex.Matches(question, @"cam[0-9]+|agv[0-9]+")
            .Any(match => match.Value is not ("cam1" or "cam2" or "cam3" or "agv2")))
            return new(AssistantMode.Free, [], Unsupported: "이 장비의 실제 조회 기록을 제공할 수 없습니다.");

        if (Has("몇시기준", "언제기준", "기준시각", "집계기준", "조회범위", "집계범위", "언제조회", "기준시간"))
            return previousAnswer is null ? new(AssistantMode.Free, [], Unsupported: "기준 시각을 확인할 조회 답변이 아직 없습니다.") :
                new(AssistantMode.Free, [], BasisOf: previousAnswer);
        bool detailed = Has("자세히", "상세히", "상세수량", "수치", "숫자");
        if (AssistantShortcuts.Match(question) is { } topic)
            return new(AssistantMode.Free, [], Shortcut: topic, Detailed: detailed &&
                (topic is AssistantTopic.Overview or AssistantTopic.Supply or AssistantTopic.Inspection or AssistantTopic.Devices));

        var devices = new List<AssistantDevice>();
        if (Has("cam1", "공급부", "공급장비", "공급기록")) devices.Add(AssistantDevice.Cam1);
        if (Has("cam2", "검사부", "상단카메라", "측면카메라", "검사기록")) devices.Add(AssistantDevice.Cam2);
        if (Has("cam3", "적재부", "적재기록")) devices.Add(AssistantDevice.Cam3);
        if (Has("agv2", "실차")) devices.Add(AssistantDevice.Agv2);
        if (Has("중앙서버", "v5", "서버")) devices.Add(AssistantDevice.Server);
        AssistantDevice[]? selected = devices.Count > 0 ? devices.ToArray() : null;

        var topics = new List<string>();
        bool today = Has("오늘", "금일");
        bool connection = Has("연결", "라파", "라즈베리", "아두이노", "통신", "수신", "끊", "접속", "응답");
        bool history = Has("기록", "이력", "내역", "로그");
        var contextDevice = previous?.Devices ?? (previous?.Shortcut switch
        {
            AssistantTopic.Supply => [AssistantDevice.Cam1], AssistantTopic.Inspection => [AssistantDevice.Cam2],
            AssistantTopic.Loading => [AssistantDevice.Cam3], _ => null
        });
        var workDevices = devices.Where(d => d is AssistantDevice.Cam1 or AssistantDevice.Cam2 or AssistantDevice.Cam3).ToArray();
        if (Has("마지막수신", "최근수신", "마지막응답", "서버수신", "서버기록시각") &&
            !devices.Contains(AssistantDevice.Agv2) && (workDevices.Length > 0 || previous?.Shortcut == AssistantTopic.Devices))
            return new(AssistantMode.Free, [], workDevices.Length > 0 ? workDevices : contextDevice,
                Shortcut: AssistantTopic.Devices, Detailed: true);
        if (connection && !history && !Has("최근", "오늘", "정지", "왜", "원인", "오류", "서버") &&
            workDevices.Length > 0 && workDevices.Length == devices.Count)
            return new(AssistantMode.Free, [], workDevices, Shortcut: AssistantTopic.Devices, Detailed: detailed);
        if (detailed && !history &&
            !Has("왜", "원인", "재시도", "집기", "비율", "불량률", "정상률", "보고서") &&
            devices.All(d => workDevices.Contains(d)))
        {
            var numberTopic = selected is null && previous?.Shortcut == AssistantTopic.Devices ? AssistantTopic.Devices :
                ((selected ?? contextDevice) is [var target] ? (AssistantDevice?)target : null) switch
            {
                AssistantDevice.Cam1 => AssistantTopic.Supply,
                AssistantDevice.Cam2 => AssistantTopic.Inspection,
                AssistantDevice.Cam3 => AssistantTopic.Loading,
                _ => AssistantTopic.Overview
            };
            return new(AssistantMode.Free, [], numberTopic == AssistantTopic.Devices ? contextDevice : null, Shortcut: numberTopic, Detailed: true);
        }
        if (Has("공급") && Has("검사") && Has("적재"))
            return new(AssistantMode.Free, [], Unsupported: AssistantFacts.ProductTraceLimit);
        if (Has("보고서", "작업보고")) return new(AssistantMode.Report, [], selected, Today: true);
        if (Has("현황", "상황", "운전중", "가동중", "대기중", "어때", "정상인가", "정상이야", "상태", "연결됐", "연결되", "연결중",
                "괜찮", "잘돌아", "돌아가"))
            topics.Add("current_state");
        if (Has("왜", "원인", "정지", "멈췄", "멈춘", "오류", "경보", "알람", "고장", "중단", "에러", "장애", "문제", "이상있", "이상없", "이상한"))
            topics.Add("recent_errors");
        bool defects = Has("불량유형", "불량종류", "어떤불량", "무슨불량", "불량원인", "불량항목", "높이불량", "외관불량", "qr불량");
        if (Has("수량", "실적", "몇개", "몇건", "얼마나", "불량률", "판정비율", "정상률", "갯수", "개수", "검사결과", "공급량", "검사량") &&
            !(Has("집기", "재시도", "적재실패") || topics.Contains("recent_errors") || defects)) topics.Add("today_counts");
        if (Has("집기", "파지", "재시도", "적재실패", "적재성공", "d22", "적재횟수")) topics.Add("pickup_retries");
        if (defects || Has("불량") && !topics.Contains("today_counts")) topics.Add("defect_types");
        if (Has("적재위치", "몇번칸", "어느칸", "마지막적재", "최근적재", "어디에적재", "어디에쌓"))
            topics.Add("last_placement");
        if (connection) topics.Add("connection_history");
        if (history && !Has("보고서") && topics.All(t => t is "current_state" or "today_counts") &&
            (selected is null || workDevices.Length > 0 && workDevices.Length == devices.Count))
        {
            string[] historyTopics = previous?.Shortcut switch
            {
                AssistantTopic.Devices when selected is null => ["connection_history"],
                AssistantTopic.Stop or AssistantTopic.Error when selected is null => ["recent_errors"],
                _ => ["work_records"]
            };
            bool previouslyToday = previous?.Today == true || previous?.Shortcut is AssistantTopic.Today or AssistantTopic.Overview or
                AssistantTopic.Supply or AssistantTopic.Inspection;
            return new(AssistantMode.Free, historyTopics, selected ?? contextDevice, Today: today || !Has("최근") && previouslyToday);
        }
        if (topics.Count == 0 && devices.Count > 0 && Has("지금", "현재")) topics.Add("current_state");
        if (topics.Count == 0 && today && Has("검사", "생산", "공급", "적재")) topics.Add("today_counts");
        if (topics.Count == 0) return new(AssistantMode.Free, [], Unsupported:
            "현재 상태, 정지·오류, 오늘 수량, 집기·재시도, 불량 유형, 최근 적재 위치, 연결 이력을 조회할 수 있습니다.");
        if (topics.All(topic => topic is "current_state" or "connection_history") && !Has("이력", "기록", "최근", "오늘"))
        {
            topics.Remove("connection_history");
            if (!topics.Contains("current_state")) topics.Add("current_state");
        }
        return new(AssistantMode.Free, topics.ToArray(), selected, today, ExplainCause: Has("왜", "원인"));
    }
}

internal static class AssistantTools
{
    // Tools have no arguments. Their entire data scope is supplied by the caller from its read-only snapshot.
    internal static readonly AssistantTool[] All =
    [
        new("current_state", "현재 상태", "현재 장비와 공정 상태 및 마지막 수신 시각을 조회합니다.",
            (data, q) => AssistantFacts.Status(data, q.Devices)),
        new("recent_errors", "정지·오류", "정지·오류 및 그 전후 단계 또는 오늘의 오류 기록을 조회합니다.",
            (data, q) => q.Today && !q.ExplainCause ? AssistantFacts.ReportIncidents(data, q.Devices) :
                AssistantFacts.Stop(data, q.Devices, today: q.Today)),
        new("today_counts", "오늘 수량", "오늘의 공급, 검사 결과 수량과 불량 비율, 영상 확인 적재 수량을 조회합니다.",
            (data, q) => AssistantFacts.Totals(data, q.Devices)),
        new("pickup_retries", "집기·적재 실패와 재시도", "오늘 CAM3 집기 실패, 감지 해제, 재시도 및 적재 실패 기록을 조회합니다.",
            (data, q) => AssistantFacts.Handling(data, q.Devices)),
        new("defect_types", "불량 유형", "오늘 CAM2 외관, QR 및 높이 불량 분류를 조회합니다.",
            (data, q) => AssistantFacts.Defects(data, q.Devices)),
        new("last_placement", "최근 적재 위치", "카메라 영상으로 확인한 CAM3 적재 칸 번호의 최근 기록을 조회합니다.",
            (data, q) => AssistantFacts.Placement(data, q.Devices, q.Today)),
        new("connection_history", "장비 연결 이력", "카메라 수신과 라파 중계·아두이노 장비 통신의 최근 또는 오늘 기록을 조회합니다.",
            (data, q) => AssistantFacts.Connections(data, q.Devices, q.Today)),
        new("work_records", "작업 기록", "공급 완료, 검사 단계와 판정, 적재 작업의 기록을 시간순으로 조회합니다.",
            (data, q) => AssistantFacts.WorkRecords(data, q.Devices, q.Today)),
    ];
}
