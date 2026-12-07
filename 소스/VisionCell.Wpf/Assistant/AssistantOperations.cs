using System.Net.Http;
using System.Text.Json;

namespace VisionCell.Wpf.Assistant;

internal sealed record AssistantOperationData(DateTimeOffset Now, bool Connected, ServerDevice[]? Devices = null,
    ProcessEvent[]? Events = null, ServerError[]? Errors = null, string? Agv2 = null, EquipmentObservation[]? Equipment = null);

internal static class AssistantOperations
{
    internal static async Task<AssistantAnswer> ReadAsync(AssistantTopic topic, CentralServerClient? client, string? agv2,
        CancellationToken token, EquipmentObservation[]? equipment = null, AssistantDevice[]? selected = null,
        bool detailed = false, DateTimeOffset? observedAt = null)
    {
        var now = observedAt ?? DateTimeOffset.Now;
        if (client is null) return Answer(topic, new(now, false, Equipment: equipment), detailed, selected);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var health = await TryRead(client.ReadHealthAsync).ConfigureAwait(false);
        if (health is not { IsConnected: true, SchemaVersion: 5 })
            return Answer(topic, new(now, false, Equipment: equipment), detailed, selected);
        var since = AssistantSources.Since(now);
        var devices = TryRead(client.ReadDevicesAsync);
        var events = topic != AssistantTopic.Devices
            ? TryRead(t => client.ReadAssistantEventsAsync(since, t)) : Task.FromResult<ProcessEvent[]?>(null);
        var errors = topic is AssistantTopic.Error or AssistantTopic.Stop or AssistantTopic.Today
            ? TryRead(client.ReadAssistantErrorsAsync) : Task.FromResult<ServerError[]?>(null);
        await Task.WhenAll(devices, events, errors).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Answer(topic, new(now, true, await devices, await events, await errors, agv2, equipment), detailed, selected);

        async Task<T?> TryRead<T>(Func<CancellationToken, Task<T>> read) where T : class
        {
            try { return await read(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or JsonException or InvalidOperationException or OperationCanceledException)
            { return null; }
        }
    }

    internal static AssistantAnswer Answer(AssistantTopic topic, AssistantOperationData data, bool detailed = false,
        AssistantDevice[]? selected = null)
    {
        var title = AssistantShortcuts.All.Single(p => p.Topic == topic).Label;
        var devices = (data.Devices ?? []).OfType<ServerDevice>().ToArray();
        string? cam2 = StationViewModel.ResolveCam2Device(devices)?.DeviceId;
        var raw = data.Events ?? [];
        var parsed = raw.Where(e => e is not null && e.Source == "LIVE" && !AssistantFacts.IsSample(e.ProductId))
            .Select(e => (Event: e, Record: AssistantRecords.FromServer(e, cam2, data.Agv2))).ToArray();
        var records = parsed.Select(p => p.Record).OfType<AssistantRecord>()
            .Where(r => r.OccurredAt <= data.Now).DistinctBy(r => topic == AssistantTopic.Today && r.Kind == "CAM2_FINAL" &&
                r.Key.StartsWith("C2F-", StringComparison.Ordinal) ? r.Key : r.Identity).OrderBy(r => r.OccurredAt).ToArray();
        var midnight = new DateTimeOffset(data.Now.LocalDateTime.Date);
        var today = records.Where(r => r.OccurredAt >= midnight && !AssistantFacts.IsSample(r.Work)).ToArray();
        var errors = (data.Errors ?? []).OfType<ServerError>()
            .Select(e => AssistantRecords.FromServerError(e, cam2, data.Agv2)).OfType<AssistantRecord>().ToArray();
        var incidents = records.Where(r => IsStop(r) || IsError(r)).Concat(errors)
            .Where(r => r.OccurredAt <= data.Now).DistinctBy(r => (r.Device, r.Key)).OrderBy(r => r.OccurredAt).ToArray();
        bool needsErrors = topic is AssistantTopic.Error or AssistantTopic.Stop or AssistantTopic.Today;
        bool queryFailed = !data.Connected || data.Devices is null || topic != AssistantTopic.Devices && data.Events is null ||
            needsErrors && data.Errors is null;
        // An unreadable payload can only invalidate today's total if its occurrence date cannot rule it out.
        var dayCandidates = parsed.Where(p => !AssistantFacts.IsSample(p.Record?.Work) &&
            ((p.Record is null ? AssistantParsing.Time(p.Event.OccurredAt) : p.Record.OccurredAt) is not { } at ||
             at >= midnight && at <= data.Now)).ToArray();
        var supplied = today.Where(r => r.Device == AssistantDevice.Cam1 && r.Kind == "SUPPLY_FINISHED").ToArray();
        bool supplyRead = data.Connected && data.Events is not null && supplied.Length > 0 &&
            !dayCandidates.Any(p => p.Event.DeviceId == Cam1EventOutbox.SupplyDeviceId &&
                (!AssistantRecords.Cam1SupplyReadable(p.Event) ||
                 p.Record is { Kind: "SUPPLY_FINISHED" } supplyRecord && (supplyRecord.OccurredAt is null ||
                    supplyRecord.Work is null || supplyRecord.Gear is not > 0 ||
                    supplyRecord.Result is not ("COMPLETED" or "FAILED" or "ABORTED" or "CANCELLED"))));
        var finals = today.Where(r => r.Device == AssistantDevice.Cam2 && r.Kind == "CAM2_FINAL").ToArray();
        var verdicts = finals.Select(r => AssistantRecordText.Verdict(r.Result)).ToArray();
        bool inspectionsRead = data.Connected && data.Events is not null && cam2 is not null && finals.Length > 0 &&
            !verdicts.Contains("판정 코드 확인 불가") && !dayCandidates.Any(p => p.Event.DeviceId == cam2 &&
                (p.Record is null || p.Record is { Kind: "CAM2_FINAL", OccurredAt: null }));
        var loadingRows = today.Where(r => r.Device == AssistantDevice.Cam3).ToArray();
        bool loadingRead = data.Connected && data.Events is not null && loadingRows.Any(r => r.Work != null) &&
            !dayCandidates.Any(p => p.Event.DeviceId == "CAM3-ARM" && (p.Record is null || p.Record.OccurredAt is null));
        int placed = loadingRows.Where(AssistantPallet.Verified).Select(r => (r.Work, r.Cycle, r.Slot)).Distinct().Count();
        string supply = supplyRead ? $"공급 완료 {supplied.Count(r => r.Result == "COMPLETED")}개" : "공급 완료 수량 확인 불가";
        var inspection = Inspection(omitAncillaryZeroes: false);
        string loading = loadingRead ? $"영상 확인 적재 {placed}개" : "적재 완료 수량 확인 불가";
        string range = $"{midnight:yyyy-MM-dd} 00:00 ~ {data.Now.ToLocalTime():HH:mm:ss}";
        bool usesLocal = data.Equipment is not null && (topic is AssistantTopic.Overview or AssistantTopic.Devices or AssistantTopic.Supply);
        var serverSource = !data.Connected ? "서버 조회 실패" : queryFailed ? "중앙 서버 · 일부 조회 실패" : "중앙 서버 V5";
        var source = usesLocal ? $"PC 현재 상태 · {serverSource}" : serverSource;
        if (topic == AssistantTopic.Today) return DailyReport();
        string headline;
        if (!data.Connected && (topic is AssistantTopic.Stop or AssistantTopic.Error ||
            topic == AssistantTopic.Loading && !detailed))
            headline = "서버 조회 실패로 확인 불가합니다. 서버 연결 후 같은 질문을 다시 보내세요.";
        else headline = topic switch
        {
            AssistantTopic.Supply => Supply(),
            AssistantTopic.Inspection => "검사부 · 오늘 " + inspection,
            AssistantTopic.Loading => detailed ? $"적재부 · 오늘 {loading}" : "적재부 · " + Loading(),
            AssistantTopic.Devices => string.Join("\n", new[] { AssistantDevice.Cam1, AssistantDevice.Cam2, AssistantDevice.Cam3 }
                .Where(d => AssistantFacts.Includes(selected, d)).Select(DeviceLine)),
            AssistantTopic.Stop or AssistantTopic.Error => Incident(topic == AssistantTopic.Stop),
            _ => string.Join("\n", Supply(),
                $"검사부 · {Local(AssistantDevice.Cam2)?.Process ?? "검사 상태 확인 불가"} · 오늘 {Inspection(!detailed)}",
                $"적재부 · {Local(AssistantDevice.Cam3)?.Process ?? "적재 상태 확인 불가"} · 오늘 {loading}")
        };
        bool dailyCounts = topic is AssistantTopic.Overview or AssistantTopic.Inspection or AssistantTopic.Supply || topic == AssistantTopic.Loading && detailed;
        var scope = dailyCounts ? $"오늘 실적 {range} (PC 현지 시각)"
            : topic is AssistantTopic.Stop or AssistantTopic.Error ? "서버에 기록된 최근 2시간" : title;
        if (detailed && dailyCounts) headline += $"\n집계 범위 · {range}";
        return new(title, scope, data.Now, source, [], [], [], [], false, headline,
            [source, dailyCounts ? range : $"조회 {data.Now.ToLocalTime():HH:mm:ss}"], IsServerSummary: true, QueryFailed: queryFailed);

        string Inspection(bool omitAncillaryZeroes)
        {
            if (!inspectionsRead) return "최종 검사 수량 확인 불가";
            int pending = verdicts.Count(v => v == "판정 대기"), failed = verdicts.Count(v => v == "측정 실패");
            var counts = new List<string> { $"정상 {verdicts.Count(v => v == "정상")}개", $"불량 {verdicts.Count(v => v == "불량")}개" };
            if (!omitAncillaryZeroes || pending != 0) counts.Add($"미판정 {pending}개");
            if (!omitAncillaryZeroes || failed != 0) counts.Add($"측정 실패 {failed}개");
            return string.Join(", ", counts);
        }

        ServerDevice? Device(AssistantDevice d)
        {
            if (d == AssistantDevice.Cam2 && cam2 is null) return null;
            var rows = devices.Where(s => AssistantRecords.Device(s.DeviceId, cam2, data.Agv2) == d).Take(2).ToArray();
            return rows.Length == 1 ? rows[0] : null;
        }

        EquipmentObservation? Local(AssistantDevice d) => data.Equipment?.FirstOrDefault(row => row.Device == d);

        string DeviceLine(AssistantDevice d)
        {
            var server = Device(d);
            var links = Local(d)?.Links;
            bool usePc = links?.Any(link => link.State != EquipmentLinkState.Unknown) == true;
            string state = usePc ? string.Join(", ", links!.Select(LinkText)) : ConnectionStatus(server, data.Now);
            if (!detailed) return $"{Name(d)} · {state}";
            string receipt = AssistantParsing.Time(server?.LastSeenAt) is { } at
                ? $"서버 마지막 수신 {at.ToLocalTime():MM-dd HH:mm:ss}" : "서버 마지막 수신 확인 불가";
            return $"{Name(d)} · {state} · {receipt}";

            string LinkText(EquipmentLink link)
            {
                string status = link.State switch
                {
                    EquipmentLinkState.Connected => "연결됨", EquipmentLinkState.Disconnected => "연결 끊김", _ => "연결 확인 불가"
                };
                return detailed && link.LastReceived is { } latest
                    ? $"{link.Name} {status} (PC {latest.ToLocalTime():HH:mm:ss})" : $"{link.Name} {status}";
            }
        }

        string Loading()
        {
            bool missing = parsed.Any(p => p.Event.DeviceId == "CAM3-ARM" && (p.Record is null || p.Record.OccurredAt is null) &&
                (AssistantParsing.Time(p.Event.ReceivedAt) is not { } at || StationViewModel.IsFresh(at, data.Now, TimeSpan.FromSeconds(15))));
            return missing ? "팔레트 번호·완료 칸·진행 작업 확인 불가" : AssistantPallet.Summary(records, data.Now);
        }

        string Supply() => $"공급부 · {Local(AssistantDevice.Cam1)?.Process ?? Operating(Device(AssistantDevice.Cam1), data.Now)} · 오늘 {supply}";

        AssistantAnswer DailyReport()
        {
            var limits = new List<string>();
            if (!data.Connected) limits.Add("중앙 서버에 연결할 수 없습니다. 연결 후 다시 조회하세요.");
            else
            {
                if (data.Events is null) limits.Add("공정 작업 기록 조회 실패. 오늘 수량을 확인하려면 다시 조회하세요.");
                if (data.Errors is null) limits.Add("서버 오류 목록 조회 실패. 확인한 공정 기록만 표시합니다.");
                if (data.Devices is null) limits.Add("장비 목록 조회 실패. 장비 연결 상태와 검사 장비 등록을 확인할 수 없습니다.");
            }
            if (data.Errors is { Length: >= 200 }) limits.Add("서버 오류 목록은 최신 200건까지 제공되어 앞선 오류가 빠질 수 있습니다.");
            if (data.Errors is { } errorRows && errors.Length < errorRows.Length ||
                dayCandidates.Any(p => p.Record is { OccurredAt: null }))
                limits.Add("발생 시각을 확인하지 못한 기록은 오늘 수량과 시간순 기록에서 제외했습니다.");
            if (dayCandidates.Any(p => p.Record is null && AssistantRecords.Device(p.Event.DeviceId, cam2, data.Agv2) is not null))
                limits.Add("일부 공정 기록의 내용을 읽을 수 없어 해당 공정의 실적을 확정할 수 없습니다.");
            if (data.Connected && (!supplyRead || !inspectionsRead || !loadingRead))
                limits.Add("확인 불가로 표시한 공정은 수량을 확정할 기록이 부족합니다.");
            var stations = new[] { AssistantDevice.Cam1, AssistantDevice.Cam2, AssistantDevice.Cam3 };
            var links = stations.ToDictionary(d => d, d => Connection(Device(d), data.Now));
            if (data.Connected && links.Values.Any(link => link.StartsWith("연결 확인 불가", StringComparison.Ordinal)))
                limits.Add("최근 장비 응답이 없는 공정은 현재 연결 상태를 확인할 수 없습니다. 수량은 서버에 도착한 작업 기록 기준입니다.");
            var dayIncidents = incidents.Where(r => r.OccurredAt >= midnight).ToArray();
            var timeline = dayIncidents.Select(row => new AssistantTimelineRow(row.OccurredAt!.Value.ToLocalTime().ToString("HH:mm:ss"),
                Name(row.Device), (IsStop(row) ? "정지 · " : "오류 · ") + IncidentDetail(row))).ToArray();
            bool partialTimeline = !data.Connected || data.Events is null || data.Errors is null || errors.Length != data.Errors.Length ||
                data.Errors.Length >= 200 || dayCandidates.Any(p => (p.Record is null || p.Record.OccurredAt is null) &&
                    AssistantRecords.Device(p.Event.DeviceId, cam2, data.Agv2) is not null);
            string emptyTimeline = partialTimeline ? "일부 기록을 확인할 수 없어 정지·오류 유무를 확정할 수 없습니다."
                : "조회 범위에서 발생 시각이 확인된 정지·오류 기록이 없습니다.";
            int interrupted = supplied.Count(r => r.Result != "COMPLETED");
            int retries = loadingRows.Count(r => r.Kind == "PICKUP_RETRY");
            int pickupFailures = loadingRows.Count(r => r.Kind == "PICKUP_VERIFIED" && r.Result == "FAILED");
            int placeFailures = loadingRows.Count(r => r.Kind == "PLACEMENT_INSPECTED" && r.Result == "FAILED");
            var handoff = new List<string>();
            foreach (var group in errors.Where(r => r.Active && r.OccurredAt <= data.Now).DistinctBy(r => (r.Device, r.Key))
                         .GroupBy(r => r.Device).OrderBy(g => g.Key))
            {
                var last = group.MaxBy(r => r.OccurredAt)!;
                handoff.Add($"{Name(group.Key)} 미해결 오류 {group.Count()}건 확인 · 최근 {last.OccurredAt!.Value.ToLocalTime():MM-dd HH:mm:ss} {IncidentDetail(last)}");
            }
            // A later success on a different operation, pallet or slot cannot clear the failed placement.
            var verified = loadingRows.Where(AssistantPallet.Verified).Where(r => r.Cycle != null)
                .ToLookup(r => (r.Work, r.Cycle, r.Slot));
            foreach (var failure in loadingRows.Where(r => r.Kind == "PLACEMENT_INSPECTED" && r.Result == "FAILED")
                         .GroupBy(r => (r.Work, r.Cycle, r.Slot, Unlinked: r.Work == null || r.Cycle == null ? r.Key : null))
                         .Select(g => g.Last()).OrderByDescending(r => r.OccurredAt))
            {
                if (verified[(failure.Work, failure.Cycle, failure.Slot)].Any(r => r.OccurredAt > failure.OccurredAt)) continue;
                string slot = AssistantRecordText.ValidSlot(failure.Slot) ? $"{failure.Slot}번 칸" : "칸 번호 미기록";
                handoff.Add($"{failure.OccurredAt!.Value.ToLocalTime():HH:mm:ss} 적재부 {slot} · 적재 확인 실패. 같은 작업의 재확인 기록이 없습니다.");
            }
            foreach (var operation in loadingRows.Where(r => r.Work != null).GroupBy(r => (r.Work, r.Cycle)))
            {
                var pickup = operation.LastOrDefault(r => r.Kind == "PICKUP_VERIFIED" || AssistantPallet.Verified(r));
                if (pickup is { Kind: "PICKUP_VERIFIED", Result: "FAILED" })
                    handoff.Add($"{pickup.OccurredAt!.Value.ToLocalTime():HH:mm:ss} 적재부 · 집기 확인 실패. 같은 작업의 후속 집기·적재 확인 기록이 없습니다.");
            }
            foreach (var stop in dayIncidents.Where(r => IsStop(r) && r.Kind is "SUPPLY_FINISHED" or "AUTOMATION_STOPPED" or "stopped")
                         .GroupBy(r => r.Device).Select(g => g.Last()))
            {
                bool subsequentWork = today.Any(r => r.Device == stop.Device && r.OccurredAt > stop.OccurredAt &&
                    (r.Kind is "OPERATION_STARTED" or "moving" or "completed" || r.Kind == "SUPPLY_FINISHED" && r.Result == "COMPLETED"));
                if (!subsequentWork)
                    handoff.Add($"{stop.OccurredAt!.Value.ToLocalTime():HH:mm:ss} {Name(stop.Device)} · {IncidentDetail(stop)}. 정지 후 후속 작업 기록이 없습니다.");
            }
            if (partialTimeline || !loadingRead)
                handoff.Add("일부 기록을 확인할 수 없어 인계 사항이 더 있는지 확인할 수 없습니다.");
            if (handoff.Count == 0) handoff.Add("조회된 기록에 교대자가 추가로 확인할 항목이 없습니다.");

            int ok = verdicts.Count(v => v == "정상"), ng = verdicts.Count(v => v == "불량");
            int pending = verdicts.Count(v => v == "판정 대기"), failed = verdicts.Count(v => v == "측정 실패");
            string Count(int count) => inspectionsRead ? $"{count}개" : "확인 불가";
            string rate = !inspectionsRead ? "확인 불가" : ok + ng == 0 ? "판정 없음" :
                FormattableString.Invariant($"{100d * ng / (ok + ng):0.#}%");
            var groups = AssistantDailyQuality.Group(finals);
            string quality = !inspectionsRead ? "검사 기록 부족 · 오늘 불량 수량 확인 불가" :
                ng == 0 ? (ok == 0 ? "정상·불량 판정이 완료된 제품이 없습니다." : "판정이 완료된 제품에서 불량이 없었습니다.") :
                $"불량 {ng}개에서 확인된 사유입니다.";
            if (groups.Sum(g => g.Readings.Length) > ng) quality += " 한 제품에 여러 사유가 기록될 수 있습니다.";
            string waiting = inspectionsRead && (pending > 0 || failed > 0) ? $"미판정 {pending}개, 측정 실패 {failed}개" : "";
            var exchanges = loadingRows.Where(r => r.Kind == "PALLET_REPLACED" && r.Result == "CONFIRMED" && r.Method == "CAMERA")
                .DistinctBy(r => r.Cycle ?? r.Key).ToArray();
            bool palletRead = data.Connected && data.Events != null && loadingRows.Length > 0 &&
                !dayCandidates.Any(p => p.Event.DeviceId == "CAM3-ARM" && p.Record?.OccurredAt == null);
            string pallet = !palletRead ? "교체 횟수 확인 불가" : exchanges.Length == 0 ? "교체 확인 기록 0회" :
                $"교체 확인 {exchanges.Length}회 · 마지막 {exchanges[^1].OccurredAt!.Value.ToLocalTime():HH:mm:ss}";
            string preview = !inspectionsRead ? "검사 실적 확인 불가" :
                $"검사 기록 {finals.Length}개 · 정상 {ok}개 · 불량 {ng}개 · 불량률 {rate}";
            if (waiting.Length > 0) preview += $"\n{waiting}";
            if (groups.FirstOrDefault() is { } first) preview += $"\n품질 · {first.Heading}";
            preview += $"\n빈 팔레트 · {pallet}\n인계 · {handoff[0]}";
            if (handoff.Count > 1) preview += $" (외 {handoff.Count - 1}개 항목)";
            if (!data.Connected) preview = "중앙 서버에 연결할 수 없어 오늘 작업일보를 조회하지 못했습니다.";
            // Five numbers in process order. A count that could not be confirmed reads "확인 불가", never zero.
            string incidentsCount = timeline.Length == 0 && partialTimeline ? "확인 불가" : $"{timeline.Length}건";
            var report = new AssistantReport(range, [
                new("공급", supplyRead ? $"{supplied.Count(r => r.Result == "COMPLETED")}개" : "확인 불가"),
                new("검사", Count(finals.Length), "", inspectionsRead ? $"정상 {ok} · 불량 {ng}" : ""),
                new("불량률", rate, inspectionsRead && ng > 0 ? "bad" : ""),
                new("적재 확인", loadingRead ? $"{placed}개" : "확인 불가"),
                new("정지·오류", incidentsCount, timeline.Length > 0 ? "warn" : "")
            ], [
                new("공급부", supplyRead ? $"완료 {supplied.Count(r => r.Result == "COMPLETED")}개" : "확인 불가",
                    !supplyRead ? "확인 불가" : interrupted > 0 ? $"공급 중단 {interrupted}건" : "—",
                    ConnectionStatus(Device(AssistantDevice.Cam1), data.Now)),
                new("검사부", inspectionsRead ? $"정상 {ok}개 · 불량 {ng}개" : "확인 불가", "—",
                    ConnectionStatus(Device(AssistantDevice.Cam2), data.Now)),
                new("적재부", !loadingRead ? "확인 불가" : palletRead && exchanges.Length > 0
                        ? $"적재 확인 {placed}개 · 팔레트 교체 {exchanges.Length}회" : $"적재 확인 {placed}개",
                    !loadingRead ? "확인 불가" : HandlingFailures(), ConnectionStatus(Device(AssistantDevice.Cam3), data.Now))
            ], timeline, "", [source], emptyTimeline, new(quality, pallet, groups, waiting));
            return new("오늘 작업일보", $"공정 기록 발생 시각 · {range} (PC 현지 시각)", data.Now, source, [], [],
                limits.ToArray(), handoff.ToArray(), true, preview, [source, range], report, IsServerSummary: true, QueryFailed: queryFailed,
                ServerOffline: !data.Connected);

            string HandlingFailures()
            {
                var parts = new[] { (pickupFailures, "집기 실패"), (retries, "재시도"), (placeFailures, "적재 미확인") }
                    .Where(item => item.Item1 > 0).Select(item => $"{item.Item2} {item.Item1}건").ToArray();
                return parts.Length > 0 ? string.Join(" · ", parts) : "—";
            }
        }

        string Incident(bool stop)
        {
            var row = incidents.LastOrDefault(r => r.OccurredAt >= data.Now.AddHours(-2) && (stop ? IsStop(r) : IsError(r)));
            var label = stop ? "정지" : "오류";
            bool partial = data.Events is null || data.Errors is null || errors.Length != data.Errors.Length;
            if (row is null && partial)
                return $"최근 {label} 확인 불가 · 서버 기록 일부를 조회하지 못했습니다. 다시 조회하세요.";
            if (row is null) return $"최근 2시간 동안 서버에 기록된 {label}가 없습니다.";
            var time = row.OccurredAt!.Value.ToLocalTime();
            return $"{time:MM-dd HH:mm:ss} {Name(row.Device)} · {label} 기록\n" +
                IncidentDetail(row) + (partial ? "\n일부 기록을 읽지 못해 가장 최근 발생 여부는 확인 불가합니다." : "");
        }
    }

    private static bool IsStop(AssistantRecord r) => r.Kind is "AUTOMATION_STOPPED" or "stopped" ||
        r.Kind == "SUPPLY_FINISHED" && r.Result is "ABORTED" or "CANCELLED" ||
        r.Kind is "SERVER_ERROR" or "ALARM_OPENED" && r.Error is "ESTOP" or "STOPPED" or "WATCHDOG";

    private static bool IsError(AssistantRecord r) => r.Kind is "ALARM_OPENED" or "SERVER_ERROR" or "fault" ||
        r.IsIncident && (r.Result == "FAILED" || r.Kind == "SUPPLY_FINISHED" && r.Result == "ABORTED" && r.Error is not (null or "STOPPED"));

    private static string IncidentDetail(AssistantRecord row)
    {
        string? message = row.RecordedMessage;
        if (row.Error is { Length: > 0 } code)
        {
            string fault = AssistantRecordText.Fault(code);
            if (fault == "상세 원인 분류 불가") fault = $"오류 코드 {AssistantRecords.DisplayField(code, 60)} · 상세 원인 확인 불가";
            if (message is null || message == code) return AssistantTerms.Plain(fault);
            if (!message.Contains(fault, StringComparison.Ordinal)) message += " · " + fault;
        }
        if (message is null && row.Kind is "PICKUP_VERIFIED" or "PLACEMENT_INSPECTED")
            message = AssistantRecordText.Describe(row);
        return message is null ? "기록된 상세 원인 확인 불가" : AssistantTerms.Plain(message);
    }

    private static string Name(AssistantDevice device) => device switch
    {
        AssistantDevice.Cam1 => "공급부", AssistantDevice.Cam2 => "검사부", AssistantDevice.Cam3 => "적재부",
        AssistantDevice.Agv2 => "운반 AGV", _ => "발생 공정 확인 불가"
    };

    private static bool Fresh(ServerDevice? device, DateTimeOffset now) =>
        StationViewModel.IsFresh(AssistantParsing.Time(device?.LastSeenAt), now, TimeSpan.FromSeconds(15));

    private static string Connection(ServerDevice? device, DateTimeOffset now)
    {
        if (AssistantParsing.Time(device?.LastSeenAt) is not { } seen) return "연결 확인 불가";
        bool fresh = Fresh(device, now);
        string status = (fresh, device!.ConnectionStatus) switch
        {
            (true, "ONLINE") => "연결됨",
            (true, "OFFLINE") => "연결 끊김",
            (false, "OFFLINE") => "연결 확인 불가 · 마지막 상태 끊김",
            _ => "연결 확인 불가"
        };
        return $"{status} · 마지막 수신 {seen.ToLocalTime():MM-dd HH:mm:ss}";
    }

    private static string ConnectionStatus(ServerDevice? device, DateTimeOffset now) =>
        !Fresh(device, now) ? "연결 확인 불가" : device!.ConnectionStatus switch
        {
            "ONLINE" => "연결됨", "OFFLINE" => "연결 끊김", _ => "연결 확인 불가"
        };

    private static string Operating(ServerDevice? device, DateTimeOffset now) =>
        !Fresh(device, now) || device!.ConnectionStatus != "ONLINE" ? "상태 확인 불가" : device.OperatingStatus switch
        {
            "RUNNING" or "LINE_RUNNING" => "운전 중", "READY" => "공급 준비", "IDLE" or "WAITING" => "대기",
            "STOPPED" => "정지", "ERROR" or "FAULT" => "오류", _ => "상태 확인 불가"
        };
}
