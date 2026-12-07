using System.Globalization;

namespace VisionCell.Wpf.Assistant;

internal static class AssistantFacts
{
    internal const string ProductTraceLimit = "CAM3에는 작업 ID가 있으며 공급·검사·적재를 잇는 공통 제품 ID가 없습니다.";
    private const string ScopeLimit = "표시 건수는 조회 범위 내 기록 기준입니다.";

    internal static bool IsSample(string? key) => key is not null &&
        (key.StartsWith("sim_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("sample_", StringComparison.OrdinalIgnoreCase));

    internal static AssistantSection Status(AssistantSnapshot data, AssistantDevice[]? devices)
    {
        var states = data.Equipment.Where(row => Includes(devices, row.Device)).ToArray();
        var facts = states.Select(row => new AssistantFact(AssistantLabels.Device(row.Device),
            $"{AssistantLabels.State(row.State)} · {row.Detail}")).ToList();
        var receipts = states.SelectMany(row => row.Device == AssistantDevice.Cam1
            ? new[] { (row.Device, Label: "마지막 카메라 프레임", Time: row.LastFrame),
                (row.Device, Label: "마지막 제어부 응답", Time: row.LastControl) }
            : [(row.Device, Label: "마지막 수신", Time: row.LastReceived)]).ToArray();
        facts.AddRange(receipts.Select(item => new AssistantFact($"{AssistantLabels.Device(item.Device)} {item.Label}",
            AssistantLabels.Time(item.Time), ForModel: false, Minor: true)));
        if (data.ServerRead && Includes(devices, AssistantDevice.Server))
        {
            facts.Add(new("서버 조회", "V5 응답 확인"));
            facts.Add(new("서버 마지막 응답", AssistantLabels.Time(data.ServerReceived), ForModel: false, Minor: true));
        }
        if (devices?.Contains(AssistantDevice.Server) == true && !data.ServerRead)
            facts.Add(new("중앙 서버", AssistantLabels.Unavailable));
        if (data.ServerDeviceNotes is { } notes && Includes(devices, AssistantDevice.Server))
            facts.AddRange(notes.Select(note => new AssistantFact("서버 장비 기록", note, ForModel: false, Minor: true)));

        var evidence = receipts.Where(item => item.Time is not null).Select(item => new AssistantEvidence(
            AssistantLabels.Device(item.Device), $"수신 {AssistantLabels.Time(item.Time)}", "작업 번호 미확인", "PC 관측", item.Label));
        var alarms = data.Records.Where(row => row.Kind == "ALARM_OPENED" && row.Active &&
            Includes(devices, row.Device)).ToArray();
        facts.AddRange(alarms.Select(row => new AssistantFact("CAM1 활성 알람", AssistantRecordText.Describe(row))));
        // One line per device, e.g. "CAM1 오류 · CAM2 운전 중 · CAM3 연결 확인 불가".
        string headline = string.Join(" · ", states.Select(row => $"{AssistantLabels.Device(row.Device)} {AssistantLabels.State(row.State)}"));
        return new("현재 PC 상태 및 마지막 수신", states.Any(row => row.HasCurrentReading) || alarms.Length > 0 ||
            devices?.Contains(AssistantDevice.Server) == true && data.ServerRead,
            facts.ToArray(), evidence.Concat(alarms.Select(AssistantEvidence.From)).ToArray(),
            states.Any(row => !row.HasCurrentReading)
                ? ["수신 시각이 없거나 갱신이 끊긴 장비는 현재 운전 상태를 판단할 수 없습니다."] : [], [],
            headline.Length > 0 ? headline : null);
    }

    internal static AssistantSection Totals(AssistantSnapshot data, AssistantDevice[]? devices)
    {
        var facts = new List<AssistantFact>();
        var evidence = new List<AssistantEvidence>();
        var limits = new List<string> { ScopeLimit };
        bool hasData = false;
        var today = InRange(data, data.Today, devices);
        if (Includes(devices, AssistantDevice.Cam1))
        {
            var supply = today.Where(row => row.Kind == "SUPPLY_FINISHED").ToArray();
            hasData |= supply.Length > 0;
            facts.Add(new("CAM1 공급 기록", supply.Length == 0 ? Availability(data.JournalRead(AssistantDevice.Cam1) || data.ServerSupplyRead) :
                $"완료 {supply.Count(row => row.Result == "COMPLETED")}건 · 중단 {supply.Count(row => row.Result is "FAILED" or "CANCELLED" or "ABORTED")}건"));
            if (data.ServerRead && !data.ServerSupplyRead)
            {
                facts.Add(new("V5 CAM1 공급 수량", AssistantLabels.Unavailable));
                limits.Add("V5 CAM1 공급 수량은 공급 유형·결과·시각과 중복 식별에 필요한 상세를 확인한 범위만 집계합니다.");
            }
            evidence.AddRange(Recent(supply, 3));
        }
        if (Includes(devices, AssistantDevice.Cam2))
        {
            var final = today.Where(row => row.Kind == "CAM2_FINAL").ToArray();
            hasData |= final.Length != 0;
            var uncertain = UncertainFinals(data);
            facts.Add(new("CAM2 최종 검사", final.Length == 0 ? Availability(uncertain.Length == 0 && data.JournalRead(AssistantDevice.Cam2)) :
                Counts(final.Select(row => AssistantRecordText.Verdict(row.Result)))));
            evidence.AddRange(Recent(final, 4));
            AddUncertainFinals(uncertain, limits, evidence);
            var saved = data.Archive.Where(row => row.Time >= data.Today).ToArray();
            var real = saved.Where(row => !IsSample(row.Key)).ToArray();
            hasData |= real.Length != 0;
            facts.Add(new("PC 검사 이력", real.Length > 0 ? Counts(real.Select(row => row.Result)) :
                data.ArchiveRead ? AssistantLabels.Empty : AssistantLabels.Unavailable));
            int samples = saved.Length - real.Length;
            if (samples != 0) limits.Add($"PC 검사 SQLite의 모의 기록 {samples}건 제외");
            evidence.AddRange(real.OrderByDescending(row => row.Time).Take(3).Select(ArchiveEvidence));
        }
        // Without a server read the badge already says "서버 미연결"; a separate "조회 불가" row is only shown when asked for.
        if (Includes(devices, AssistantDevice.Server) && (data.ServerRead || devices is not null))
        {
            var inspections = data.ServerInspections.Where(row => row.StartedAt >= data.Today && row.StartedAt <= data.Now).ToArray();
            hasData |= inspections.Length > 0;
            facts.Add(new("V5 검사 시작 목록", inspections.Length > 0 ? Counts(inspections.Select(row => row.Result)) :
                data.ServerRead ? AssistantLabels.Empty : AssistantLabels.Unavailable));
            evidence.AddRange(inspections.OrderByDescending(row => row.StartedAt).Take(3).Select(row => new AssistantEvidence(
                "V5 검사 · 장비 미확인", $"시작 {AssistantLabels.Time(row.StartedAt)}",
                row.Work is { } id ? $"검사 {id}" : "검사 번호 미확인", "서버", row.Result)));
            if (inspections.Length > 0) limits.Add("V5 검사 시작 목록과 CAM2 최종 기록, PC 검사 SQLite 사이의 중복 여부를 확인할 수 없어 각각 집계했습니다.");
        }
        if (Includes(devices, AssistantDevice.Cam3))
        {
            var verified = today.Where(row => row.Kind == "PLACEMENT_VERIFIED" && row.Result == "SUCCESS").ToArray();
            hasData |= verified.Length > 0;
            facts.Add(new("CAM3 적재 확인", verified.Length == 0 ? Availability(data.JournalRead(AssistantDevice.Cam3)) : $"{verified.Length}건"));
            evidence.AddRange(Recent(verified, 3));
        }
        if (devices?.Contains(AssistantDevice.Agv2) == true)
        {
            var completed = today.Where(row => row.Kind == "completed").ToArray();
            hasData |= completed.Length > 0;
            facts.Add(new("AGV2 복귀 완료 기록", completed.Length == 0 ? Availability(data.JournalRead(AssistantDevice.Agv2)) : $"{completed.Length}건"));
            evidence.AddRange(Recent(completed, 4));
            limits.Add("AGV2는 PC에서 이번 연결 중 받은 기록 및 서버 조회분을 사용합니다.");
        }
        return new(AssistantLabels.Range(data.Today, data.Now), hasData, facts.ToArray(), evidence.ToArray(), limits.ToArray(), []);
    }

    internal static AssistantSection WorkRecords(AssistantSnapshot data, AssistantDevice[]? devices, bool today)
    {
        var from = today ? data.Today : data.Now.AddHours(-2);
        var range = AssistantLabels.Range(from, data.Now);
        var rows = InRange(data, from, devices).Where(row => !IsSample(row.Work) && (row.Device switch
        {
            AssistantDevice.Cam1 => row.Kind == "SUPPLY_FINISHED",
            AssistantDevice.Cam2 => AssistantRecords.Cam2Kinds.Contains(row.Kind),
            AssistantDevice.Cam3 => row.Kind is "PICKUP_VERIFIED" or "PLACEMENT_INSPECTED" or "PLACEMENT_VERIFIED" or "OPERATION_COMPLETED",
            _ => false
        })).OrderByDescending(row => row.OccurredAt).Take(6).ToArray();
        var facts = rows.Select(row => new AssistantFact(
            $"{row.OccurredAt!.Value.ToLocalTime():HH:mm:ss} {AssistantLabels.Device(row.Device)}", AssistantRecordText.Describe(row))).ToArray();
        var evidence = rows.Select(AssistantEvidence.From).ToArray();
        if (facts.Length == 0 && Includes(devices, AssistantDevice.Cam2))
        {
            var archive = data.Archive.Where(row => row.Time >= from && row.Time <= data.Now && !IsSample(row.Key))
                .OrderByDescending(row => row.Time).Take(6).ToArray();
            facts = archive.Select(row => new AssistantFact($"{row.Time.ToLocalTime():HH:mm:ss} 검사 기록(PC)", row.Result)).ToArray();
            evidence = archive.Select(ArchiveEvidence).ToArray();
        }
        if (facts.Length == 0)
            return Missing(range, "작업 기록", IncidentRead(data, devices) || devices is [AssistantDevice.Cam2] && data.ArchiveRead);
        return new(range, true, facts, evidence, [], [], string.Join("\n", facts.Select(row => $"{row.Label} · {row.Value}")));
    }

    internal static AssistantSection Stop(AssistantSnapshot data, AssistantDevice[]? devices, AssistantRecord? focus = null,
        bool today = false)
    {
        var from = today ? data.Today : data.Now.AddHours(-2);
        var incidents = data.Records.Where(row => row.IsIncident && Includes(devices, row.Device))
            .Where(row => row.OccurredAt is null ? !today && row.Kind == "ALARM_OPENED" : row.OccurredAt >= from && row.OccurredAt <= data.Now)
            .OrderByDescending(row => row.OccurredAt).ToArray();
        var alarm = focus is null ? incidents.FirstOrDefault() :
            data.Records.FirstOrDefault(row => row.Identity == focus.Identity && row.OccurredAt is not null) ?? focus;
        if (alarm is null)
            return Missing(AssistantLabels.Range(from, data.Now), "정지·오류", IncidentRead(data, devices),
                "조회한 범위에 시간순으로 연결할 수 있는 정지·오류 기록이 없습니다.");

        if (focus is null && alarm is { Device: not AssistantDevice.Line, OccurredAt: { } latest })
            alarm = incidents.FirstOrDefault(row => row.Device == AssistantDevice.Line &&
                row.OccurredAt is { } at && latest - at <= TimeSpan.FromSeconds(8)) ?? alarm;
        if (alarm is { Device: AssistantDevice.Cam3, Kind: "AUTOMATION_STOPPED", Work: { } operation, OccurredAt: { } stoppedAt })
            alarm = data.Records.Where(row => row.Device == AssistantDevice.Cam3 && row.Work == operation && row.IsIncident &&
                    row.Kind is "PICKUP_VERIFIED" or "PLACEMENT_INSPECTED" or "OPERATION_COMPLETED" &&
                    row.OccurredAt >= stoppedAt.AddMinutes(-5) && row.OccurredAt <= stoppedAt)
                .OrderBy(AssistantIncident.DetailPriority).ThenByDescending(row => row.OccurredAt).FirstOrDefault() ?? alarm;
        var facts = new List<AssistantFact>
        {
            new("중단·오류 기록", $"{AssistantLabels.Device(alarm.Device)} · {AssistantRecordText.Describe(alarm)}"),
        };
        var limits = new List<string>();
        var evidence = new List<AssistantEvidence>();
        var scope = AssistantLabels.Range(from, data.Now);
        if (alarm.OccurredAt is { } time)
        {
            var start = today && time.AddMinutes(-5) < from ? from : time.AddMinutes(-5);
            var end = time.AddMinutes(5) < data.Now ? time.AddMinutes(5) : data.Now;
            var rows = InRange(data, start, null).Concat([alarm]).ToArray();
            var milestones = rows.Where(row => row.Kind == "SUPPLY_FINISHED").SelectMany(row => new[]
            {
                row with { Kind = "SUPPLY_STARTED", OccurredAt = row.StartedAt, Key = row.Key + "/start" },
                row with { Kind = "CYLINDER_STARTED", OccurredAt = row.CylinderAt, Key = row.Key + "/cylinder" }
            }).Where(row => row.OccurredAt >= start && row.OccurredAt <= end);
            var window = rows.Concat(milestones).Where(row => row.OccurredAt <= end &&
                (alarm.Device == row.Device || row.Device == AssistantDevice.Line && Includes(devices, row.Device)))
                .DistinctBy(row => row.Identity).OrderBy(row => row.OccurredAt).ToArray();
            var sameWork = window.Where(row => row.Device == alarm.Device &&
                (alarm.Work is null || row.Work == alarm.Work)).ToArray();
            var last = sameWork.LastOrDefault(row => row.OccurredAt < time && IsNormal(row) &&
                (alarm.Kind is not ("CONNECTION_CHANGED" or "AGV_LINK_LOST") || row.IsConnection));
            facts.Add(new("마지막 정상 기록", last is null ? "판단 불가 · 같은 범위의 정상 단계 근거 부족" : AssistantRecordText.Describe(last)));
            var precedingFailure = alarm.Work is null ? null : sameWork.LastOrDefault(row => row.OccurredAt < time && row.IsIncident);
            if (precedingFailure is not null) facts.Add(new("직전 이상 단계", AssistantRecordText.Describe(precedingFailure)));
            var after = sameWork.Where(row => row.OccurredAt > time && (row.Kind is "PICKUP_RETRY" or "PICKUP_VERIFIED" or
                "PLACEMENT_INSPECTED" or "PLACEMENT_VERIFIED" or "CAMERA_RECOVERED" or "OPERATION_COMPLETED" ||
                row.Kind == "ALARM_RESOLVED" && row.Incident == alarm.Incident))
                .Take(4).ToArray();
            if (alarm is { Device: AssistantDevice.Cam3, Work: not null, Kind: not "AUTOMATION_STOPPED" } &&
                sameWork.FirstOrDefault(row => row.Kind == "AUTOMATION_STOPPED" && row.OccurredAt >= time) is { } followup)
                after = after.Append(followup).ToArray();
            if (after.Length > 0) facts.AddRange(after.Select(row => new AssistantFact("이후 기록", AssistantRecordText.Describe(row))));
            if (after.Length == 0 && alarm.ResolvedAt is null) limits.Add("이후 복구·진행 여부를 확인할 후속 기록이 없습니다.");

            var related = window.Where(row => row.OccurredAt < time && row.Kind != "DEVICE_STATE" &&
                (alarm.Work is null || row.Work == alarm.Work || row.Device == AssistantDevice.Line)).TakeLast(5)
                .Concat(last is null ? [] : [last]).Concat([alarm]).Concat(after)
                .Concat(window.Where(row => row.OccurredAt > time && row.Device == AssistantDevice.Line).Take(1))
                .DistinctBy(row => row.Identity).OrderBy(row => row.OccurredAt);
            evidence.AddRange(related.Select(AssistantEvidence.From));
            if (alarm.Device == AssistantDevice.Line)
            {
                var separate = incidents.Where(row => row.Device != AssistantDevice.Line && row.OccurredAt is { } at &&
                    (at - time).Duration() <= TimeSpan.FromSeconds(8)).OrderBy(row => row.OccurredAt).Take(5).ToArray();
                facts.AddRange(separate.Select(row => new AssistantFact("같은 시간대 별도 기록",
                    $"{AssistantLabels.Device(row.Device)} · {AssistantRecordText.Describe(row)}", ForModel: false)));
                evidence.AddRange(separate.Select(AssistantEvidence.From));
            }
            scope = $"정지·오류 전후 조회 · {AssistantLabels.Range(start > data.Since ? start : data.Since, end)}";
        }
        else
        {
            facts.Add(new("마지막 정상 기록", "판단 불가 · 활성 알람 발생 시각 미확인"));
            limits.Add("활성 알람 ID를 확인했지만 알람이 열린 시각과 전후 단계 기록을 찾을 수 없습니다.");
            evidence.Add(AssistantEvidence.From(alarm));
        }
        limits.Add("기록으로 확인한 중단·알람·응답 범위에서 설명하며 물리적 고장 원인은 현장 확인이 필요합니다.");
        string stopHeadline = (alarm.OccurredAt is { } at2 ? $"{at2.ToLocalTime():HH:mm} " : "") +
            $"{AssistantLabels.Device(alarm.Device)} · {AssistantRecordText.Describe(alarm)}";
        return new(scope, true, facts.ToArray(), evidence.OrderBy(row => row.Time, StringComparer.Ordinal).ToArray(), limits.ToArray(),
            Checks(alarm), stopHeadline);
    }

    internal static AssistantSection Handling(AssistantSnapshot data, AssistantDevice[]? devices)
    {
        var rows = InRange(data, data.Today, devices).Where(row => row.Device == AssistantDevice.Cam3 &&
            (row.Kind is "PICKUP_RETRY" or "PICKUP_VERIFIED" or "PLACEMENT_INSPECTED" or "PLACEMENT_VERIFIED" ||
             row.Kind == "OPERATION_COMPLETED" && row.Result == "FAILED")).ToArray();
        var range = AssistantLabels.Range(data.Today, data.Now);
        if (rows.Length == 0) return Missing(range, "CAM3 집기·적재",
            Includes(devices, AssistantDevice.Cam3) && data.JournalRead(AssistantDevice.Cam3));
        int pickupFailed = rows.Count(row => row.Kind == "PICKUP_VERIFIED" && row.Result == "FAILED");
        int retry = rows.Count(row => row.Kind == "PICKUP_RETRY");
        int inferred = rows.Count(row => row.Kind == "PICKUP_VERIFIED" && row.Result == "INFERRED_SUCCESS");
        int loadingUnverified = rows.Count(row => row.Kind == "PLACEMENT_INSPECTED" && row.Result == "FAILED");
        int placementFailed = rows.Count(row => row.Kind == "OPERATION_COMPLETED" && row.Result == "FAILED" && row.Phase == "적재");
        string loading = loadingUnverified == 0 && placementFailed == 0 ? "조회 범위에 적재 실패 기록 없음 · 0건" :
            $"적재 영상 물체 미확인 {loadingUnverified}회 · 적재 단계 작업 실패 {placementFailed}건";
        return new(range, true,
            [new("CAM3 집기 확인", $"D22 감지 유지에 따른 실패 {pickupFailed}회 · 집기 추정 {inferred}회"),
             new("CAM3 집기 재시도", $"{retry}회"),
             new("CAM3 적재 실패", loading)],
            Recent(rows, 7), ["집기·적재는 단계별 기록 건수입니다. 적재 실패 항목은 같은 작업일 수 있습니다.", ProductTraceLimit],
            ["D22 감지 유지와 해제 시점, 적재 칸의 영상 확인 기록을 대조하세요."],
            $"CAM3 집기 실패 {pickupFailed}회 · 재시도 {retry}회 · 집기 추정 {inferred}회");
    }

    internal static AssistantSection Placement(AssistantSnapshot data, AssistantDevice[]? devices, bool today = false)
    {
        var from = today ? data.Today : data.Now.AddHours(-2);
        var range = AssistantLabels.Range(from, data.Now);
        var row = InRange(data, from, devices).LastOrDefault(item =>
            item.Device == AssistantDevice.Cam3 && item.Kind == "PLACEMENT_VERIFIED" && item.Result == "SUCCESS" && AssistantRecordText.ValidSlot(item.Slot));
        return row is null ? Missing(range, "CAM3 영상으로 확인한 적재 위치",
            Includes(devices, AssistantDevice.Cam3) && data.JournalRead(AssistantDevice.Cam3), ProductTraceLimit) :
            new(range, true, [new("최근 영상 확인", $"CAM3 {row.Slot}번 칸의 물체 감지 기록")],
                [AssistantEvidence.From(row)], ["최근 작업의 영상 확인 기록입니다. 현재 팔레트 상태는 별도 확인이 필요합니다.", ProductTraceLimit], []);
    }

    internal static AssistantSection Defects(AssistantSnapshot data, AssistantDevice[]? devices)
    {
        var rows = InRange(data, data.Today, devices).Where(row => row.Kind == "CAM2_FINAL").ToArray();
        bool cam2 = Includes(devices, AssistantDevice.Cam2);
        var archive = (cam2 ? data.Archive : []).Where(row => row.Time >= data.Today && !IsSample(row.Key)).ToArray();
        var range = AssistantLabels.Range(data.Today, data.Now);
        var server = Includes(devices, AssistantDevice.Server) ? data.ServerDetails ?? [] : [];
        var ng = rows.Where(row => row.Result == "NG").ToArray();
        var facts = new List<AssistantFact>();
        string? headline = null;
        if (rows.Length > 0)
        {
            facts.Add(new("CAM2 최종 불량", $"{ng.Length}건"));
            if (ng.Length > 0)
            {
                int unsure = ng.Count(row => row.Height == "UNSURE");
                RankTypes("CAM2 불량 유형", ng.Length, [
                    ("높이 불량", ng.Count(row => row.Height is "DEFECT" or "FAIL" or "THIN" or "THICK" or "OUT")),
                    ("외관 불량", ng.Count(row => row.Appearance == "DEFECT")),
                    ("QR 이상", ng.Count(row => row.Qr is "NO_QR" or "UNREADABLE" or "UNREGISTERED" or "MIXED"))
                ], unsure > 0 ? $" · 높이 판정 미확인 {unsure}건" : "");
            }
        }
        // The PC inspection history repeats the same inspections; it is used only when no CAM2 result record is available.
        if (archive.Length > 0 && rows.Length == 0)
        {
            var failed = archive.Where(row => row.Result == "불량").ToArray();
            if (failed.Length > 0)
                RankTypes("PC 검사 이력 불량 유형", failed.Length, [
                    ("높이 불량", failed.Count(row => row.HeightFailed)), ("외관 불량", failed.Count(row => row.AppearanceFailed))
                ], "");
            else facts.Add(new("PC 검사 이력", "오늘 불량 기록 0건"));
        }
        if (server.Length > 0)
            facts.Add(new("V5 불량 검사 상세", $"조회된 검사 {server.Length}건 · 실패·불량 코드 측정 항목 {server.Sum(row => row.FailedMeasurements)}건"));
        var limits = new List<string> { "한 검사에 여러 유형이 기록될 수 있습니다. V5 검사 상세와 CAM2 유형 수량은 각각 표시합니다." };
        var uncertain = cam2 ? UncertainFinals(data) : [];
        var uncertainEvidence = new List<AssistantEvidence>();
        AddUncertainFinals(uncertain, limits, uncertainEvidence);
        int samples = cam2 ? data.Archive.Count(row => row.Time >= data.Today && IsSample(row.Key)) : 0;
        if (samples > 0) limits.Add($"PC 검사 SQLite의 모의 기록 {samples}건 제외");
        if (facts.Count == 0)
            return new(range, false, [new("불량 유형", Availability(uncertain.Length == 0 &&
                (cam2 && (data.JournalRead(AssistantDevice.Cam2) || data.ArchiveRead) ||
                    devices?.Contains(AssistantDevice.Server) == true && data.ServerDetails is not null)))],
                uncertainEvidence.ToArray(), limits.Append("외관·높이 분류 결과 또는 서버 측정 항목이 있는 검사 기록을 확인할 수 없습니다.").ToArray(), []);
        var serverEvidence = server.Select(row => new AssistantEvidence("V5 검사 · 장비 미확인",
            $"검사 시작 {AssistantLabels.Time(row.Inspection.StartedAt)}", $"검사 {row.Inspection.Work}", "서버",
            row.ItemCodes.Length > 0 ? "측정 항목 코드 " + string.Join(", ", row.ItemCodes) : "실패·불량 측정 코드 미확인"));
        return new(range, true, facts.ToArray(), Recent(ng.Length > 0 ? ng : rows, 5).Concat(archive.Take(2).Select(ArchiveEvidence))
                .Concat(serverEvidence).Concat(uncertainEvidence).ToArray(),
            limits.ToArray(), [], headline);

        // Each type is counted by the code, so "which defect is most common" is answered without the model.
        void RankTypes(string label, int total, (string Name, int Count)[] types, string extra)
        {
            facts.Add(new(label, string.Join(" · ", types.Select(type => $"{type.Name} {type.Count}건")) + extra));
            int top = types.Max(type => type.Count);
            var leaders = types.Where(type => type.Count == top).Select(type => type.Name).ToArray();
            var others = types.Where(type => type.Count != top).Select(type => $"{type.Name} {type.Count}건").ToArray();
            string leader = leaders.Length > 1 ? $"{string.Join("·", leaders)} 각 {top}건" : $"{leaders[0]} {top}건";
            headline = top == 0 ? $"불량 {total}건 · 유형이 기록되지 않았습니다"
                : leaders.Length > 1 ? $"가장 많은 불량 · {leader}으로 같습니다"
                : $"가장 많은 불량 · {leader}" + (others.Length > 0 ? $" (그다음 {string.Join(", ", others)})" : "");
            if (top > 0) facts.Insert(0, new("가장 많은 불량 유형", leader));
        }
    }

    internal static AssistantSection Connections(AssistantSnapshot data, AssistantDevice[]? devices, bool today = false)
    {
        var from = today ? data.Today : data.Now.AddHours(-2);
        var range = AssistantLabels.Range(from, data.Now);
        var rows = InRange(data, from, devices).Where(row => row.IsConnection).ToArray();
        var facts = rows.Where(row => row.IsIncident).GroupBy(row => row.Device)
            .Select(group => new AssistantFact(AssistantLabels.Device(group.Key) + " 통신 이력", $"영상·통신 이상 기록 {group.Count()}건")).ToList();
        if (devices is not null)
            facts.AddRange(devices.Where(device => !rows.Any(row => row.Device == device && row.IsIncident))
                .Select(device => new AssistantFact(AssistantLabels.Device(device) + " 통신 이력",
                    Availability(rows.Any(row => row.Device == device) || IncidentRead(data, device)))));
        if (facts.Count == 0) facts.Add(new("영상·장비 통신 이상", Availability(rows.Length > 0 || IncidentRead(data, devices))));
        var evidence = rows.Where(row => row.Kind != "DEVICE_STATE").TakeLast(7)
            .Concat(rows.Where(row => row.Kind == "DEVICE_STATE").TakeLast(1)).OrderBy(row => row.OccurredAt)
            .Select(AssistantEvidence.From).ToArray();
        if (rows.LastOrDefault() is { } last)
            facts.Add(new("최근 통신 기록", AssistantRecordText.Describe(last)));
        return new(range, rows.Length > 0, facts.ToArray(), evidence,
            ["중앙 서버의 조회 연결과 PC의 라파 중계·아두이노·카메라 응답은 서로 별도입니다."], []);
    }

    internal static AssistantSection ReportIncidents(AssistantSnapshot data, AssistantDevice[]? devices = null)
    {
        var rows = InRange(data, data.Today, devices).Where(row => row.IsIncident).ToArray();
        var range = AssistantLabels.Range(data.Today, data.Now);
        if (rows.Length == 0 && devices is null) return Missing(range, "오늘 정지·오류", IncidentRead(data, devices));
        var facts = rows.GroupBy(row => row.Device).Select(group => new AssistantFact(AssistantLabels.Device(group.Key) + " 정지·오류",
            $"{group.Count()}건 · 최근 {AssistantRecordText.Describe(group.Last())}")).ToList();
        if (devices is not null)
            facts.AddRange(devices.Where(device => !rows.Any(row => row.Device == device))
                .Select(device => new AssistantFact(AssistantLabels.Device(device) + " 정지·오류", Availability(IncidentRead(data, device)))));
        return new(range, rows.Length > 0, facts.ToArray(), Recent(rows, 8),
            ["정지·오류는 단계별 기록 수입니다. 한 작업에서 여러 건이 남을 수 있습니다."], rows.Length > 0 ? Checks(rows[^1]) : []);
    }

    // One-page daily report. Uses the same records and rules as Totals, Handling and ReportIncidents.
    internal static AssistantReport Report(AssistantSnapshot data, AssistantDevice[]? devices)
    {
        var today = InRange(data, data.Today, devices);
        string Count(int value, bool read, string unit = "개") => value > 0 || read
            ? value.ToString(CultureInfo.InvariantCulture) + unit : "—";
        var kpis = new List<AssistantKpi>();
        var processes = new List<AssistantProcessRow>();

        if (Includes(devices, AssistantDevice.Cam1))
        {
            var supply = today.Where(row => row.Kind == "SUPPLY_FINISHED").ToArray();
            bool read = supply.Length > 0 || data.JournalRead(AssistantDevice.Cam1) || data.ServerSupplyRead;
            int done = supply.Count(row => row.Result == "COMPLETED");
            int aborted = supply.Length - done;
            kpis.Add(new("공급", Count(done, read)));
            processes.Add(new("공급부", read ? $"완료 {done}개" : AssistantLabels.Unavailable,
                aborted > 0 ? $"중단 {aborted}건" : "—", Issues(today, AssistantDevice.Cam1)));
        }
        if (Includes(devices, AssistantDevice.Cam2))
        {
            var final = today.Where(row => row.Kind == "CAM2_FINAL").ToArray();
            var archive = data.Archive.Where(row => row.Time >= data.Today && !IsSample(row.Key)).ToArray();
            var verdicts = final.Length > 0 ? final.Select(row => AssistantRecordText.Verdict(row.Result)).ToArray()
                : archive.Select(row => row.Result).ToArray();
            bool read = verdicts.Length > 0 || data.JournalRead(AssistantDevice.Cam2) || data.ArchiveRead;
            int ok = verdicts.Count(result => result == "정상"), ng = verdicts.Count(result => result == "불량");
            kpis.Add(new("검사", Count(verdicts.Length, read), "", read ? $"정상 {ok} · 불량 {ng}" : ""));
            kpis.Add(new("불량률", ok + ng == 0 ? "—" :
                (ng * 100d / (ok + ng)).ToString("0.#", CultureInfo.InvariantCulture) + "%", ng > 0 ? "bad" : ""));
            processes.Add(new("검사부", read ? $"정상 {ok}개 · 불량 {ng}개" : AssistantLabels.Unavailable, "—",
                Issues(today, AssistantDevice.Cam2)));
        }
        if (Includes(devices, AssistantDevice.Cam3))
        {
            var cam3 = today.Where(row => row.Device == AssistantDevice.Cam3).ToArray();
            bool read = cam3.Length > 0 || data.JournalRead(AssistantDevice.Cam3);
            int verified = cam3.Count(row => row.Kind == "PLACEMENT_VERIFIED" && row.Result == "SUCCESS");
            int pickupFailed = cam3.Count(row => row.Kind == "PICKUP_VERIFIED" && row.Result == "FAILED");
            int retry = cam3.Count(row => row.Kind == "PICKUP_RETRY");
            int placeFailed = cam3.Count(row => row.Kind == "PLACEMENT_INSPECTED" && row.Result == "FAILED");
            kpis.Add(new("적재 확인", Count(verified, read)));
            var failures = new List<string>();
            if (pickupFailed > 0) failures.Add($"집기 실패 {pickupFailed}건");
            if (retry > 0) failures.Add($"재시도 {retry}건");
            if (placeFailed > 0) failures.Add($"적재 미확인 {placeFailed}건");
            processes.Add(new("적재부", read ? $"적재 확인 {verified}개" : AssistantLabels.Unavailable,
                failures.Count > 0 ? string.Join(" · ", failures) : "—", Issues(today, AssistantDevice.Cam3)));
        }
        if (devices?.Contains(AssistantDevice.Agv2) == true || today.Any(row => row.Device == AssistantDevice.Agv2))
        {
            int completed = today.Count(row => row.Kind == "completed");
            processes.Add(new("AGV2", $"복귀 {completed}회", "—", Issues(today, AssistantDevice.Agv2)));
        }

        var incidents = today.Where(row => row.IsIncident).ToArray();
        bool incidentRead = incidents.Length > 0 || IncidentRead(data, devices);
        kpis.Add(new("정지·오류", Count(incidents.Length, incidentRead, "건"), incidents.Length > 0 ? "warn" : ""));
        var timeline = incidents.TakeLast(12).Select(row => new AssistantTimelineRow(
            row.OccurredAt!.Value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture),
            AssistantLabels.Device(row.Device), AssistantRecordText.Describe(row))).ToArray();

        var ng2 = today.Where(row => row.Kind == "CAM2_FINAL" && row.Result == "NG").ToArray();
        var types = new List<string>();
        int appearance = ng2.Count(row => row.Appearance == "DEFECT");
        int qr = ng2.Count(row => row.Qr is "NO_QR" or "UNREADABLE" or "UNREGISTERED" or "MIXED");
        int height = ng2.Count(row => row.Height is "DEFECT" or "FAIL" or "THIN" or "THICK" or "OUT" or "UNSURE");
        if (appearance > 0) types.Add($"외관 불량 {appearance}개");
        if (qr > 0) types.Add($"QR 불량 {qr}개");
        if (height > 0) types.Add($"높이 불량 {height}개");

        var badges = new List<string> { data.SourceLabel };
        int samples = data.Archive.Count(row => row.Time >= data.Today && IsSample(row.Key));
        if (samples > 0) badges.Add($"모의 기록 {samples}건 제외");
        string range = $"{data.Today.ToLocalTime():yyyy-MM-dd} 00:00 ~ {data.Now.ToLocalTime():HH:mm}";
        return new(range, kpis.ToArray(), processes.ToArray(), timeline, string.Join(" · ", types), badges.ToArray());

        static string Issues(AssistantRecord[] rows, AssistantDevice device)
        {
            var mine = rows.Where(row => row.Device == device && row.IsIncident).ToArray();
            if (mine.Length == 0) return "—";
            int links = mine.Count(row => row.IsConnection);
            int other = mine.Length - links;
            return string.Join(" · ", new[] { links > 0 ? $"연결 문제 {links}건" : "", other > 0 ? $"오류 {other}건" : "" }.Where(text => text.Length > 0));
        }
    }

    internal static string ReportHeadline(AssistantReport report)
    {
        var known = report.Kpis.Where(item => item.Value != "—" && item.Label != "불량률").ToArray();
        return known.Length == 0 ? "오늘 조회할 수 있는 작업 기록이 없습니다"
            : string.Join(" · ", known.Select(item => $"{item.Label} {item.Value}"));
    }

    internal static AssistantSection Missing(string range, string label, bool queried, string? detail = null) =>
        new(range, false, [new(label, Availability(queried))], [],
            detail is null ? [] : [detail], []);

    private static string Availability(bool queried) => queried ? AssistantLabels.Empty : AssistantLabels.Unavailable;

    private static bool IncidentRead(AssistantSnapshot data, AssistantDevice[]? devices) => devices is null
        ? data.PcRead != AssistantPcRead.None || data.ServerRead
        : devices.All(device => IncidentRead(data, device));

    private static bool IncidentRead(AssistantSnapshot data, AssistantDevice device) =>
        device == AssistantDevice.Server ? data.ServerRead : data.JournalRead(device);

    internal static bool Includes(AssistantDevice[]? devices, AssistantDevice device) => devices is null || devices.Contains(device);

    private static AssistantRecord[] InRange(AssistantSnapshot data, DateTimeOffset from, AssistantDevice[]? devices) => data.Records
        .Where(row => row.OccurredAt >= from && row.OccurredAt <= data.Now && Includes(devices, row.Device))
        .OrderBy(row => row.OccurredAt).ToArray();

    private static AssistantRecord[] UncertainFinals(AssistantSnapshot data) => data.Records
        .Where(row => row is { Kind: "CAM2_FINAL", OccurredAt: null } && row.ReceivedAt >= data.Today && row.ReceivedAt <= data.Now).ToArray();

    private static void AddUncertainFinals(AssistantRecord[] rows, List<string> limits, List<AssistantEvidence> evidence)
    {
        if (rows.Length == 0) return;
        limits.Add($"CAM2 최종 검사 {rows.Length}건은 측면 촬영일 미확인으로 오늘 수량과 불량률 집계에서 제외했습니다.");
        evidence.AddRange(Recent(rows, 3));
    }

    private static AssistantEvidence[] Recent(IEnumerable<AssistantRecord> rows, int max) => rows.OrderByDescending(row => row.OrderTime)
        .Take(max).Select(AssistantEvidence.From).ToArray();

    private static AssistantEvidence ArchiveEvidence(ArchivedInspection row) => new("검사 SQLite · 장비 미확인",
        $"발생 {AssistantLabels.Time(row.Time)}", AssistantParsing.WorkId(row.Key) is { } key ? $"이력 키 {key}" : "작업 번호 미확인",
        "PC 검사 SQLite", row.Result);

    private static string Counts(IEnumerable<string> results)
    {
        var rows = results.ToArray();
        int ok = rows.Count(result => result == "정상");
        int ng = rows.Count(result => result == "불량");
        int other = rows.Length - ok - ng;
        string remainder = other == 0 ? "" : $" · 미확인 {other}";
        string rate = ok + ng == 0 ? "" :
            $" · 불량률 {(ng * 100d / (ok + ng)).ToString("0.#", CultureInfo.InvariantCulture)}%";
        return $"총 {rows.Length}건 · 정상 {ok} · 불량 {ng}{remainder}{rate}";
    }

    private static bool IsNormal(AssistantRecord row) => row.Kind switch
    {
        "DEVICE_STATE" => row.Relay == true && row.Arduino == true && row.Camera == true,
        "CONNECTION_CHANGED" => row.Result == "CONNECTED",
        "CAMERA_RECOVERED" or "AGV_LINK_RECOVERED" or "PALLET_INSPECTED" or "PLACEMENT_VERIFIED" => true,
        "CAM2_FINAL" => row.Result == "OK",
        "PICKUP_VERIFIED" => row.Result == "INFERRED_SUCCESS",
        "SUPPLY_FINISHED" => row.Result == "COMPLETED",
        _ => false
    };

    private static string[] Checks(AssistantRecord row) => row.Kind switch
    {
        "PICKUP_VERIFIED" or "PICKUP_RETRY" => ["D22 감지 기록과 해당 작업의 재시도·적재 기록을 대조하세요."],
        "PLACEMENT_INSPECTED" => ["해당 작업의 후퇴 후 적재 칸 영상 판정과 물체 배치를 확인하세요."],
        "CONNECTION_CHANGED" => ["라파 중계 응답과 아두이노 응답 여부를 각각 확인하세요."],
        "CAMERA_LOST" or "ALARM_OPENED" when row.Kind == "CAMERA_LOST" || row.Error == "CAMERA" =>
            ["카메라의 마지막 프레임 수신과 영상 연결 이력을 확인하세요."],
        "ALARM_OPENED" when row.IsConnection => ["장비 중계와 아두이노 통신의 최근 응답 상태를 각각 확인하세요."],
        "SERVER_ERROR" => ["중앙 서버 오류 이력과 PC 장비 연결 상태를 각각 확인하세요."],
        _ => ["현장에서 해당 시각의 PC 상태와 작업 전후 기록의 누락 여부를 확인하세요."]
    };
}
