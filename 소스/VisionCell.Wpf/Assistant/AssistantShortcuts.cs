namespace VisionCell.Wpf.Assistant;

internal enum AssistantTopic { Overview, Supply, Inspection, Loading, Devices, Stop, Error, Today }

internal sealed record AssistantShortcut(AssistantTopic Topic, string Label, string Question);

internal static class AssistantShortcuts
{
    internal static readonly IReadOnlyList<AssistantShortcut> All = Array.AsReadOnly<AssistantShortcut>(
    [
        new(AssistantTopic.Overview, "전체 현황", "지금 전체 공정 현황이 어떻게 돼?"),
        new(AssistantTopic.Supply, "공급 현황", "공급부 상태와 공급 완료 수량을 알려줘."),
        new(AssistantTopic.Inspection, "검사 결과", "오늘 최종 검사의 정상·불량·미판정·측정 실패 수량을 알려줘."),
        new(AssistantTopic.Loading, "적재 현황", "현재 정상 팔레트 번호와 적재 완료 칸, 진행 중인 작업을 알려줘."),
        new(AssistantTopic.Devices, "장비 연결", "공급부·검사부·적재부의 장비 연결 상태를 알려줘."),
        new(AssistantTopic.Stop, "정지 이유", "최근 공정이 정지한 이유를 간단히 알려줘."),
        new(AssistantTopic.Error, "최근 오류", "가장 최근 오류와 발생한 공정을 알려줘."),
        new(AssistantTopic.Today, "오늘 작업 요약", "오늘 공정별 작업 결과를 간단히 요약해줘.")
    ]);

    // Input has already been normalized and screened for unsupported dates, commands and tracing.
    internal static AssistantTopic? Match(string q)
    {
        bool Has(params string[] words) => words.Any(q.Contains);
        foreach (var item in All)
            if (q == item.Label.Replace(" ", "") || q == item.Question.Replace(" ", "")) return item.Topic;
        // There is one daily report. Any report request opens it, whatever station or topic is named with it.
        if (Has("보고서", "작업보고", "작업일보", "일일보고")) return AssistantTopic.Today;
        if (Has("보고서", "작업보고", "이력", "기록", "불량률", "정상률", "비율", "재시도", "유형", "종류", "집기", "추적"))
            return null;
        bool supply = Has("공급", "cam1"), inspection = Has("검사", "cam2"), loading = Has("적재", "팔레트", "cam3");
        if (Has("오늘", "금일") && Has("요약", "정리", "공정별") && Has("공정", "작업", "실적", "생산")) return AssistantTopic.Today;
        if (Has("연결", "접속", "통신") && (Has("장비", "설비") && !supply && !inspection && !loading ||
            supply && inspection && loading)) return AssistantTopic.Devices;
        bool general = !supply && !inspection && !loading &&
            !Has("agv", "서버", "카메라", "장비", "설비", "연결", "오늘", "금일", "정지", "멈", "오류", "에러", "경보", "고장", "원인", "이유", "왜");
        if (general && Has("전체", "전반", "공정", "라인", "지금", "현재") &&
            Has("현황", "상황", "상태", "어때", "어떻게돌아", "괜찮", "잘돌아", "돌아가", "이상없", "별일", "별문제"))
            return AssistantTopic.Overview;
        if (!supply && !inspection && !loading && !Has("agv", "서버", "오늘", "금일"))
        {
            if (Has("정지", "멈", "중단") && Has("왜", "이유", "원인", "사유")) return AssistantTopic.Stop;
            if (Has("오류", "에러", "경보", "알람", "장애") && Has("최근", "마지막", "최신", "직전", "방금")) return AssistantTopic.Error;
        }
        if (supply && !inspection && !loading && !Has("오류", "연결", "원인", "왜", "고장", "실패", "중단", "정지") &&
            Has("상태", "현황", "상황", "완료", "몇개", "수량", "공급량", "얼마", "어때")) return AssistantTopic.Supply;
        if (loading && !supply && !inspection && !Has("최근", "마지막", "어느칸", "재시도", "실패", "연결", "오류") &&
            Has("현황", "팔레트", "진행", "완료칸", "적재된칸", "상태", "어디까지", "몇칸", "상황")) return AssistantTopic.Loading;
        if (!supply && !loading && !Has("왜", "원인", "항목", "측정값", "연결", "오류", "정지", "카메라") &&
            (inspection && Has("결과", "몇개", "수량", "집계", "건수", "현황", "상태") ||
             Has("정상", "양품", "미판정", "판정대기") && Has("불량", "수량", "몇개", "건수"))) return AssistantTopic.Inspection;
        return null;
    }
}
