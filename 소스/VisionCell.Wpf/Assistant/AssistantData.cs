using System.Globalization;

namespace VisionCell.Wpf.Assistant;

internal enum AssistantDevice { Line, Cam1, Cam2, Cam3, Agv2, Server }
internal enum ObservationState { Running, Waiting, Stopped, Fault, Unavailable }
internal enum EquipmentLinkState { Unknown, Connected, Disconnected }
internal enum RecordSource { PcPending, PcSent, PcState, PcSqlite, Server, PcAndServer }

internal static class AssistantLabels
{
    internal const string PcOnly = "서버 미연결 · PC 기록 기준";
    internal const string ModelOff = "AI 꺼짐 · 숫자만 표시";
    internal const string ModelReady = "AI · 로컬 모델 준비됨";
    internal const string ModelBusy = "AI 분석 중";
    internal const string ModelPreparing = "AI 준비 중 · 모델 불러오는 중";
    internal const string Empty = "기록 없음";
    internal const string Unavailable = "조회 불가";

    internal static string Device(AssistantDevice device) => device switch
    {
        AssistantDevice.Cam1 => "CAM1",
        AssistantDevice.Cam2 => "CAM2",
        AssistantDevice.Cam3 => "CAM3",
        AssistantDevice.Agv2 => "AGV2",
        AssistantDevice.Server => "중앙 서버",
        _ => "메인 라인"
    };

    internal static string State(ObservationState state) => state switch
    {
        ObservationState.Running => "운전 중",
        ObservationState.Waiting => "대기",
        ObservationState.Stopped => "정지",
        ObservationState.Fault => "오류",
        _ => "연결 확인 불가"
    };

    internal static string Source(RecordSource source) => source switch
    {
        RecordSource.PcPending => "PC 미전송",
        RecordSource.PcSent => "PC 전송 완료 사본",
        RecordSource.PcSqlite => "PC 검사 SQLite",
        RecordSource.PcAndServer => "PC·서버",
        RecordSource.Server => "서버",
        _ => "PC 관측"
    };

    internal static string Time(DateTimeOffset? time) => time?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "미확인";
    internal static string Range(DateTimeOffset from, DateTimeOffset until) =>
        $"{Time(from)} ~ {Time(until)} (PC 현지 시각)";
}

internal sealed record EquipmentLink(string Name, EquipmentLinkState State, DateTimeOffset? LastReceived);

internal sealed record EquipmentObservation(AssistantDevice Device, ObservationState State, string Detail,
    DateTimeOffset? LastReceived, bool HasCurrentReading, DateTimeOffset? LastFrame = null, DateTimeOffset? LastControl = null,
    string? Process = null, EquipmentLink[]? Links = null);

internal sealed record AssistantRecord(AssistantDevice Device, string Kind, string Result, RecordSource Source,
    DateTimeOffset? OccurredAt, string Key, string? Work = null, DateTimeOffset? ReceivedAt = null,
    string? Phase = null, string? Error = null, string? Incident = null, int? Slot = null, int? Attempt = null,
    int? Gear = null, string? Appearance = null, string? Height = null, string? Qr = null,
    bool? Relay = null, bool? Arduino = null, bool? Camera = null, bool? SessionOpen = null, DateTimeOffset? StartedAt = null,
    DateTimeOffset? CylinderAt = null, bool Active = false, DateTimeOffset? ResolvedAt = null,
    string? Pallet = null, string? Cycle = null, string? Method = null, string? RecordedMessage = null,
    string[]? Occupancy = null, AssistantDailyQuality? InspectionDetail = null)
{
    internal DateTimeOffset? OrderTime => OccurredAt ?? ReceivedAt;

    // Supply session and gear number, or the CAM1 alarm GUID, identify the same PC and V5 records.
    internal string Identity => Kind switch
    {
        "ALARM_OPENED" or "ALARM_RESOLVED" when Incident is not null => $"{Device}/{Kind}/{Incident}",
        "SUPPLY_FINISHED" when Work is not null && Gear is not null => $"{Device}/{Kind}/{Work}/{Gear}",
        _ when OccurredAt is { } time && (Device is AssistantDevice.Cam2 or AssistantDevice.Cam3 or AssistantDevice.Agv2 ||
            Kind == "DEVICE_STATE") => $"{Device}/{Kind}/{time.UtcTicks}/{Work}/{Result}/{Slot}/{Attempt}",
        _ => $"{Device}/{Key}"
    };

    internal bool IsIncident => Kind switch
    {
        "LINE_STOPPED" or "EMERGENCY_REQUESTED" or "ALARM_OPENED" or "CAMERA_LOST" or "SERVER_ERROR" or
        "AUTOMATION_STOPPED" or "AGV_LINK_LOST" or "fault" or "stopped" => true,
        "CONNECTION_CHANGED" => Result == "UNKNOWN",
        "OPERATION_COMPLETED" or "SUPPLY_FINISHED" or "PICKUP_VERIFIED" or "PLACEMENT_INSPECTED" =>
            Result is "FAILED" or "CANCELLED" or "ABORTED",
        _ => false
    };

    internal bool IsConnection => Kind is "DEVICE_STATE" or "CONNECTION_CHANGED" or "CAMERA_LOST" or
        "CAMERA_RECOVERED" or "AGV_LINK_LOST" or "AGV_LINK_RECOVERED" || (Kind is "ALARM_OPENED" or "ALARM_RESOLVED" or "SERVER_ERROR" &&
            Error is "CAMERA" or "SERIAL" or "LINK" or "STALE" or "AUTH" or "VERSION" or "REMOTE_BUSY" or "WATCHDOG");

    internal bool IsCameraLoss => Kind == "CAMERA_LOST" ||
        Device is AssistantDevice.Cam1 or AssistantDevice.Cam2 or AssistantDevice.Cam3 && Error == "CAMERA";
}

internal sealed record AssistantInspection(DateTimeOffset StartedAt, string? Work, string Result);
internal sealed record AssistantInspectionDetail(AssistantInspection Inspection, int FailedMeasurements, string[] ItemCodes);
internal sealed record ArchivedInspection(DateTimeOffset Time, string Key, string Result, bool AppearanceFailed, bool HeightFailed);

[Flags]
internal enum AssistantPcRead { None = 0, Cam1 = 1, Cam2 = 2, Cam3 = 4, Agv2 = 8, Line = 16 }

internal sealed record AssistantSnapshot(DateTimeOffset Now, DateTimeOffset Since, EquipmentObservation[] Equipment,
    AssistantRecord[] Records, ArchivedInspection[] Archive, AssistantInspection[] ServerInspections,
    string[] Limits, AssistantPcRead PcRead, bool ArchiveRead, bool ServerRead, DateTimeOffset? ServerReceived = null,
    IReadOnlyList<string>? ServerDeviceNotes = null, AssistantInspectionDetail[]? ServerDetails = null,
    bool ServerSupplyRead = false)
{
    internal DateTimeOffset Today => new(Now.LocalDateTime.Date, TimeZoneInfo.Local.GetUtcOffset(Now.LocalDateTime.Date));
    internal string SourceLabel => ServerRead ? "PC · 중앙 서버 V5" : AssistantLabels.PcOnly;

    internal bool JournalRead(AssistantDevice device) => (PcRead & (device switch
    {
        AssistantDevice.Cam1 => AssistantPcRead.Cam1,
        AssistantDevice.Cam2 => AssistantPcRead.Cam2,
        AssistantDevice.Cam3 => AssistantPcRead.Cam3,
        AssistantDevice.Agv2 => AssistantPcRead.Agv2,
        AssistantDevice.Line => AssistantPcRead.Line,
        _ => AssistantPcRead.None
    })) != 0;

    internal static readonly TimeSpan Cam3StopLink = TimeSpan.FromSeconds(3);

    // CAM3 writes its failed OPERATION_COMPLETED and then AUTOMATION_STOPPED without a work ID.
    // The stop is attached to that failure here, so the CAM3 code and its server events stay unchanged.
    internal static AssistantRecord[] LinkCam3Stops(IEnumerable<AssistantRecord> records)
    {
        var rows = records.ToArray();
        var cam3 = rows.Where(row => row.Device == AssistantDevice.Cam3 && row.OccurredAt is not null).ToArray();
        return rows.Select(row =>
        {
            if (row is not { Device: AssistantDevice.Cam3, Kind: "AUTOMATION_STOPPED", Work: null, OccurredAt: { } stoppedAt })
                return row;
            var failure = cam3.Where(item => item is { Kind: "OPERATION_COMPLETED", Result: "FAILED", Work: not null } &&
                    item.OccurredAt <= stoppedAt && stoppedAt - item.OccurredAt <= Cam3StopLink)
                .OrderByDescending(item => item.OccurredAt).FirstOrDefault();
            bool restarted = failure is not null && cam3.Any(item => item.Kind == "OPERATION_STARTED" &&
                item.OccurredAt > failure.OccurredAt && item.OccurredAt <= stoppedAt);
            return failure is null || restarted ? row : row with { Work = failure.Work };
        }).ToArray();
    }

    internal static AssistantRecord[] Merge(IEnumerable<AssistantRecord> records) => LinkCam3Stops(records)
        .GroupBy(row => row.Identity, StringComparer.Ordinal).Select(group =>
        {
            var local = group.FirstOrDefault(row => row.Source == RecordSource.PcSent) ??
                group.FirstOrDefault(row => row.Source is RecordSource.PcPending or RecordSource.PcState);
            var server = group.FirstOrDefault(row => row.Source == RecordSource.Server);
            return local is not null && server is not null
                ? local with { Source = RecordSource.PcAndServer, ReceivedAt = server.ReceivedAt ?? local.ReceivedAt,
                    ResolvedAt = local.ResolvedAt ?? server.ResolvedAt, Active = local.Active || server.Active }
                : local ?? group.First();
        })
        .OrderBy(row => row.OrderTime).ToArray();
}

// Minor facts (receipt times, server notes) are folded under "세부 시각·기록" so the main rows stay short.
internal sealed record AssistantFact(string Label, string Value, bool ForModel = true, bool Minor = false);

internal sealed record AssistantEvidence(string Device, string Time, string Work, string Source, string Detail)
{
    public string Caption => $"{Time} · {Device}\n{Detail} · {Source} · {Work}";

    internal static AssistantEvidence From(AssistantRecord row) => new(AssistantLabels.Device(row.Device),
        row.OccurredAt is { } at ? $"발생 {AssistantLabels.Time(at)}" : row.ReceivedAt is { } received
            ? $"수신 {AssistantLabels.Time(received)} · 발생 미확인" : "발생 시각 미확인",
        row.Work is not null ? $"{(row.Device == AssistantDevice.Cam2 ? "검사 키" : "작업")} {row.Work}" +
            (row.Gear is > 0 ? $" · 공급 순번 {row.Gear}" : "") : row.Incident is not null ? $"알람 {row.Incident}" : "작업 번호 미확인",
        AssistantLabels.Source(row.Source), AssistantRecordText.Describe(row));
}

internal sealed record AssistantSection(string Scope, bool HasData, AssistantFact[] Facts, AssistantEvidence[] Evidence,
    string[] Limits, string[] Checks, string? Headline = null);

// Structured one-page report. Every value is computed by code; the model only adds the short summary.
public sealed record AssistantKpi(string Label, string Value, string Tone = "", string Note = "")
{
    public bool IsBad => Tone == "bad";
    public bool IsWarn => Tone == "warn";
    public bool HasNote => Note.Length > 0;
    public string Text => HasNote ? $"{Label} {Value} ({Note})" : $"{Label} {Value}";
}
public sealed record AssistantProcessRow(string Name, string Done, string Failures, string Issues);
public sealed record AssistantTimelineRow(string Time, string Device, string Text);
public sealed record AssistantDefectGroup(string Reason, string[] Readings)
{
    public string Heading => $"{Reason} · {Readings.Length}개";
}
public sealed record AssistantHandover(string Quality, string Pallet, AssistantDefectGroup[] Groups, string Pending);
public sealed record AssistantReport(string Range, AssistantKpi[] Kpis, AssistantProcessRow[] Processes,
    AssistantTimelineRow[] Timeline, string Defects, string[] Badges, string EmptyTimeline = "조회 범위에 정지·오류 기록이 없습니다.",
    AssistantHandover? Handover = null)
{
    internal const int TimelineVisible = 8;
    public bool HasTimeline => Timeline.Length > 0;
    public bool HasDefects => Defects.Length > 0;
    public bool IsHandover => Handover is not null;
    public string TimelineHeading => HasTimeline ? $"정지·오류 · {Timeline.Length}건" : "정지·오류";
    // The window shows the latest rows; the full list stays in the copy text.
    public AssistantTimelineRow[] TimelineShown => Timeline.TakeLast(TimelineVisible).ToArray();
    public bool HasTimelineMore => Timeline.Length > TimelineVisible;
    public string TimelineMore => $"이전 {Timeline.Length - TimelineVisible}건은 텍스트 복사에 포함";
    // Defect reasons as short chips: server reasons with counts, or the PC defect types.
    public string[] DefectChips => Handover is { Groups.Length: > 0 } handover ? handover.Groups.Select(group => group.Heading).ToArray()
        : Defects.Split(" · ", StringSplitOptions.RemoveEmptyEntries);
    public bool HasDefectChips => DefectChips.Length > 0;
    public string DefectNote => Handover is { } handover
        ? string.Join(" · ", new[] { handover.Groups.Length == 0 ? handover.Quality : "", handover.Pending }.Where(text => text.Length > 0))
        : "";
    public bool HasDefectNote => DefectNote.Length > 0;
    public bool ShowDefects => HasDefectChips || HasDefectNote;
}

internal sealed record AssistantAnswer(string Title, string Scope, DateTimeOffset AsOf, string Source,
    AssistantFact[] Facts, AssistantEvidence[] Evidence, string[] Limits, string[] Checks, bool IsReport,
    string Headline = "", string[]? Badges = null, AssistantReport? Report = null, bool IsServerSummary = false,
    bool QueryFailed = false, bool ServerOffline = false)
{
    public string Basis => $"{Scope}\n기준 {AssistantLabels.Time(AsOf)} · {Source}";
    public bool HasArchiveEvidence => Evidence.Any(item => item.Source == AssistantLabels.Source(RecordSource.PcSqlite));
    public string Lead => Headline.Length > 0 ? Headline : Title;
    public string[] BadgeList => Badges ?? [Source, $"기준 {AsOf.ToLocalTime():HH:mm}"];
    // A row that only repeats the headline is hidden on screen (it stays in Facts for the model and the copy text).
    public AssistantFact[] MainFacts => Facts.Where(row => !row.Minor &&
        !(row.Value.Length >= 12 && Headline.Contains(row.Value, StringComparison.Ordinal))).ToArray();
    public AssistantFact[] MinorFacts => Facts.Where(row => row.Minor).ToArray();
    public bool HasMinorFacts => Facts.Any(row => row.Minor);
    public bool HasReport => Report is not null;
    public bool ShowFactsFold => !IsServerSummary || Facts.Length > 0;
    public bool ShowPanelBasis => IsReport && !IsServerSummary;
    public string ChecksHeading => IsServerSummary && IsReport ? "교대 인계 사항" : "확인할 점";
    public bool ShowFactRows => Report is null && MainFacts.Length > 0;
    public string EvidenceHeader => $"근거 기록 {Evidence.Length}건";

    internal string ToReportText(string narration, string aiCheck, string notice)
    {
        string summary = string.Join(" ", new[] { narration, notice }.Where(line => line.Length > 0));
        var checks = Checks.Concat(aiCheck.Length == 0 ? [] : [aiCheck]).Select(line => "- " + line);
        if (Report is { } report)
        {
            // The handover list holds only recorded items; an AI check stays with the AI summary.
            if (report.IsHandover)
            {
                checks = Checks.Select(line => "- " + line);
                if (aiCheck.Length > 0) summary = string.Join(" ", new[] { summary, "확인할 점 · " + aiCheck }.Where(line => line.Length > 0));
            }
            var lines = new List<string>
            {
                $"[{Title}] {report.Range}", "기준: " + string.Join(" / ", report.Badges), "",
                "■ 요약", string.Join(" · ", report.Kpis.Select(item => item.Text))
            };
            if (report.Handover is { } handover)
            {
                if (handover.Pending.Length > 0) lines.Add(handover.Pending);
                lines.AddRange(["", "■ 품질", handover.Quality]);
                foreach (var group in handover.Groups)
                {
                    lines.Add(group.Heading);
                    lines.AddRange(group.Readings.Select(reading => "  " + reading));
                }
                lines.AddRange(["", "■ 빈 팔레트 교체", handover.Pallet, "", "■ " + ChecksHeading]);
                lines.AddRange(checks);
            }
            lines.AddRange(["", "■ 공정별"]);
            lines.AddRange(report.Processes.Select(row => $"- {row.Name}: {row.Done}" +
                (row.Failures == "—" ? "" : $", {row.Failures}") + (row.Issues == "—" ? "" : $", {row.Issues}")));
            if (report.HasDefects) lines.Add("- 불량 유형: " + report.Defects);
            lines.AddRange(["", "■ 정지·오류"]);
            lines.AddRange(report.HasTimeline ? report.Timeline.Select(row => $"- {row.Time} {row.Device} {row.Text}") : ["- " + report.EmptyTimeline]);
            if (summary.Length > 0) lines.AddRange(["", "■ AI 요약 (추정 포함)", summary]);
            if (!report.IsHandover && checks.Any()) { lines.AddRange(["", "■ " + ChecksHeading]); lines.AddRange(checks); }
            if (Limits.Length > 0) { lines.AddRange(["", "■ 조회 범위와 누락된 기록"]); lines.AddRange(Limits.Select(line => "- " + line)); }
            return string.Join(Environment.NewLine, lines);
        }
        var plain = new List<string> { $"[{Title}]", "기준: " + string.Join(" / ", BadgeList), "" };
        plain.AddRange(["■ 답변", summary.Length > 0 ? summary : Lead]);
        if (checks.Any()) { plain.AddRange(["", "■ 확인할 점"]); plain.AddRange(checks); }
        plain.AddRange(["", "■ 확인된 사실", Lead]);
        plain.AddRange(Facts.Select(row => $"- {row.Label}: {row.Value}"));
        return string.Join(Environment.NewLine, plain);
    }
}

internal sealed record AssistantIncident(string Key, AssistantRecord Record, DateTimeOffset? DetectedAt = null)
{
    internal static string Cam1AlarmKey(string id) => "CAM1/alarm/" + id;
    internal static int DetailPriority(AssistantRecord row) => row.Kind switch
    {
        "PLACEMENT_INSPECTED" or "PICKUP_VERIFIED" => 0,
        "AUTOMATION_STOPPED" => 2,
        _ => 1
    };
    internal static AssistantIncident? From(AssistantRecord row)
    {
        if (!row.IsIncident || row.OccurredAt is null && !row.Active) return null;
        var key = row.Kind switch
        {
            "ALARM_OPENED" when row.Device == AssistantDevice.Cam1 && row.Incident is not null => Cam1AlarmKey(row.Incident),
            "PICKUP_VERIFIED" or "PLACEMENT_INSPECTED" or "OPERATION_COMPLETED" or "AUTOMATION_STOPPED"
                when row.Device == AssistantDevice.Cam3 && row.Work is not null => "CAM3/operation/" + row.Work,
            _ => row.Identity
        };
        return new(key, row);
    }

    internal static AssistantIncident? SelectFocus(AssistantIncident? current, IEnumerable<AssistantIncident> active,
        DateTimeOffset now)
    {
        var currentCandidates = active.Where(item => !item.Record.IsCameraLoss ||
                item.Record is { Kind: "CAMERA_LOST", Source: RecordSource.PcState })
            .OrderByDescending(item => item.Record.OccurredAt).ToArray();
        var activeFocus = currentCandidates.FirstOrDefault(item => item.Key == current?.Key) ?? currentCandidates.FirstOrDefault();
        if (activeFocus is not null) return activeFocus;
        return current is { Record.IsCameraLoss: false, DetectedAt: { } found } && now - found <= TimeSpan.FromMinutes(2)
            ? current : null;
    }
}

internal sealed class AssistantIncidentQueue
{
    internal const int SeenCapacity = 4096;
    internal const int PendingCapacity = 64;
    internal static readonly TimeSpan Retention = TimeSpan.FromHours(26);
    private readonly Dictionary<string, AssistantIncident> seen = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, DateTimeOffset Time)> order = new();
    private readonly Queue<AssistantIncident> pending = new();

    internal bool Offer(AssistantIncident incident, DateTimeOffset now)
    {
        Trim(now);
        if (seen.TryGetValue(incident.Key, out var previous))
        {
            if (AssistantIncident.DetailPriority(incident.Record) < AssistantIncident.DetailPriority(previous.Record))
                seen[incident.Key] = incident with { DetectedAt = previous.DetectedAt };
            return false;
        }

        incident = incident with { DetectedAt = now };
        seen.Add(incident.Key, incident);
        order.Enqueue((incident.Key, now));
        Trim(now);
        EnsurePending(incident);
        return true;
    }

    internal void EnsurePending(AssistantIncident incident)
    {
        if (pending.Any(item => item.Key == incident.Key)) return;
        if (pending.Count == PendingCapacity) pending.Dequeue();
        pending.Enqueue(incident);
    }

    internal bool TryNext(out AssistantIncident? incident)
    {
        if (!pending.TryDequeue(out incident)) return false;
        incident = Find(incident.Key) ?? incident;
        return true;
    }

    internal AssistantIncident? Find(string key) => seen.GetValueOrDefault(key);

    internal void Trim(DateTimeOffset now)
    {
        while (order.TryPeek(out var oldest) && (order.Count > SeenCapacity || oldest.Time < now - Retention))
        {
            order.Dequeue();
            seen.Remove(oldest.Key);
        }
    }

    internal void Clear()
    {
        seen.Clear();
        order.Clear();
        pending.Clear();
    }
}

internal static class AssistantParsing
{
    internal static DateTimeOffset? Time(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    // Evidence may show a structured work ID. Raw notes and arbitrary metadata never reach the prompt.
    internal static string? WorkId(string? value) => value is { Length: > 0 and <= 90 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? value : null;
}
