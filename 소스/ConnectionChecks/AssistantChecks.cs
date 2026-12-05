using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using VisionCell.Wpf;
using VisionCell.Wpf.Assistant;
using VisionCell.Wpf.Models;
using VisionCell.Wpf.PalletArm;

internal static class AssistantChecks
{
    internal static async Task RunAsync(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Contains("--assistant-ui")) { CheckLayout(); return; }
        if (args.Contains("--assistant-render")) { await AssistantRender.RunAsync(args); return; }
        if (args.Contains("--assistant-ollama")) { await CheckOllamaAsync(args.Contains("--exaone")); return; }

        var data = Sample();
        await CheckShortcutsAsync();
        await CheckReviewRegressionsAsync(data);
        var totals = AssistantFacts.Totals(data, null);
        Expect(totals.Facts.Any(item => item.Label == "CAM2 최종 검사" && item.Value.Contains("불량률 50%")), "code defect ratio");
        Expect(totals.Limits.Any(item => item.Contains("모의 기록 1건 제외")), "sample exclusion");
        Expect(totals.Facts.Single(item => item.Label == "PC 검사 이력").Value.Contains("총 1건"), "actual SQLite count");
        var handling = AssistantFacts.Handling(data, null);
        Expect(handling.Facts.Any(item => item.Value.Contains("실패 1회 · 집기 추정 1회")), "sensor failure/inference count");
        Expect(handling.Facts.Single(item => item.Label == "CAM3 집기 재시도").Value == "1회", "retry count");
        var placement = AssistantFacts.Placement(data, null);
        Expect(placement.Facts.Single().Value.Contains("3번 칸"), "only camera-verified slot");

        var pick = data.Records.Single(row => row.Kind == "PICKUP_VERIFIED" && row.Result == "FAILED");
        var stop = AssistantFacts.Stop(data, null, pick);
        Expect(stop.Facts.Any(item => item.Value.Contains("팔레트 칸 확인")) &&
            stop.Facts.Any(item => item.Value.Contains("집기 재시도")), "same-operation before/after chronology");
        Expect(stop.Evidence.Select(item => item.Time).SequenceEqual(stop.Evidence.Select(item => item.Time).Order()), "time-sorted evidence");
        Expect(!stop.Evidence.Any(item => item.Work.Contains("OTHER_WORK")), "unrelated operation excluded");
        var cam1 = data.Records.Single(row => row.Kind == "ALARM_OPENED" && row.Device == AssistantDevice.Cam1);
        Expect(cam1.Source == RecordSource.PcAndServer, "pending/server dedupe and provenance");
        var pending = new PendingPcEvent<Cam1WorkEvent>(new("event", "공급", "FAILED", JsonSerializer.Serialize(new
        { eventType = "ALARM_OPENED", occurredAt = data.Now, incidentId = Guid.NewGuid(), errorCode = "SERIAL", message = "RAW_UNTRUSTED_TEXT" })), null);
        using (var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(pending, new JsonSerializerOptions(JsonSerializerDefaults.Web))))
        {
            var record = AssistantRecords.ReadPc(AssistantDevice.Cam1, stream, RecordSource.PcPending);
            Expect(record is { Source: RecordSource.PcPending, Incident: not null } &&
                !AssistantRecordText.Describe(record).Contains("RAW_UNTRUSTED_TEXT"), "existing pending format and untrusted note isolation");
        }
        var queue = new AssistantIncidentQueue();
        var first = AssistantIncident.From(cam1)!;
        Expect(first.Key == AssistantIncident.Cam1AlarmKey(cam1.Incident!) && queue.Offer(first, data.Now) &&
            !queue.Offer(AssistantIncident.From(cam1 with { Source = RecordSource.PcSent })!, data.Now), "CAM1 incident ID dedupe");
        Expect(queue.Offer(AssistantIncident.From(pick)!, data.Now) && !queue.Offer(AssistantIncident.From(pick with
        { Kind = "OPERATION_COMPLETED", Result = "FAILED", Key = "another" })!, data.Now), "CAM3 operation dedupe");
        Expect(queue.TryNext(out var dequeued) && dequeued == first with { DetectedAt = data.Now }, "single consumer FIFO");
        Expect(!StationViewModel.IsFresh(data.Now.AddSeconds(-10), data.Now, TimeSpan.FromSeconds(9)), "stale response rejected");

        var guard = new AssistantNumbers(["CAM3 정상 7건 · 불량률 20% · D22"]);
        var (guarded, changed) = guard.Filter("CAM3 D22 정상 7건, ９９건, 20%, 7%, 두 개");
        Expect(changed && guarded.Contains("정상 7건") && guarded.Contains("20%") && !guarded.Contains("99") &&
            !guarded.Contains("7%") && !guarded.Contains("두 개"), "numeric validation");
        var (spelled, spelledChanged) = guard.Filter("세 시간 동안 멈췄습니다. 이십 분 걸렸습니다. 다섯 대가 대기했습니다.");
        Expect(spelledChanged && !spelled.Contains("세 시간") && !spelled.Contains("이십 분") && !spelled.Contains("다섯 대"),
            "review 11 · spelled Korean durations and counts are flagged");
        var (plain, plainChanged) = guard.Filter("이 단계에서 진행한 건을 확인하세요. 이 시간대 기록을 대조하세요.");
        Expect(!plainChanged && plain.Contains("이 단계") && plain.Contains("진행한 건") && plain.Contains("이 시간대"),
            "review 11 · demonstratives and verb endings are not treated as numbers");
        Console.WriteLine("PASS · 리뷰 11 · 한글 수사 시간·분·대 검출과 지시어 오탐 방지");

        string[] paraphrased =
        [
            "그리퍼가 기어를 쥐었습니다.", "팔이 지시한 좌표에 이르렀습니다.", "지정된 칸에 기어가 놓였습니다.",
            "기어를 들어 올렸습니다.", "3번 칸 적재를 마쳤습니다."
        ];
        string[] allowedText =
        [
            "D22 감지 해제로 집기를 추정했습니다.", "적재 여부는 카메라 기록으로 확인이 필요합니다.",
            "집기에 실패했을 가능성이 있습니다.", "작업 기록을 대조하세요.", "CAM3 영상 수신이 끊겼습니다."
        ];
        Expect(paraphrased.All(AssistantEvidenceClaims.IsUnsupported) && !allowedText.Any(AssistantEvidenceClaims.IsUnsupported),
            "review 12 · paraphrased grip, position, and placement claims are hidden; hedged sentences stay");
        Console.WriteLine("PASS · 리뷰 12 · 바꿔 쓴 파지·위치·적재 단정 차단과 추정 문장 유지");

        string echoed = "중단·오류 기록: CAM2의 카메라 영상 수신 끊김 마지막 정상 기록: 판단 불가 가능한 원인(추정): CAM2 영상 연결 문제일 수 있습니다.";
        string cleaned = AssistantEngine.Tidy(AssistantEngine.DropFactEcho(echoed, ["중단·오류 기록", "마지막 정상 기록"]));
        string tidied = AssistantEngine.Tidy("오늘 작업 보고서:\n- **CAM1** 영상이 끊겼습니다.\n- 원인을 확인하세요. 세 번째 문장. 네 번째 문장.");
        Expect(cleaned.StartsWith("가능한 원인(추정)") && !cleaned.Contains("중단·오류 기록") && !cleaned.Contains("마지막 정상") &&
            tidied == "CAM1 영상이 끊겼습니다. 원인을 확인하세요. 세 번째 문장." &&
            !AssistantEvidenceClaims.IsUnsupported("CAM3 적재 확인 1건이 기록되었습니다."),
            "readability · fact echoes, headers, bullets removed; record statements kept");
        Console.WriteLine("PASS · 가독성 · 사실 항목 되풀이·머리말·목록 기호 정리");

        var sentences = AnswerSentence.Split("오늘 집기 실패는 1회입니다. 재시도 뒤 집기 추정 기록이 있습니다. 가능한 원인(추정)은 통신 문제입니다.");
        Expect(sentences.Length == 3 && !sentences[0].IsEstimate && !sentences[1].IsEstimate && sentences[2].IsEstimate,
            "answer sentences · only guessing sentences are tagged");
        Console.WriteLine("PASS · 답변 먼저 · 추정 문장에만 추정 표시");

        string plainTerms = AssistantTerms.Plain("CAM1 · 공급부 상태 기록 · 라파 중계 응답 확인 불가 · 아두이노 응답 확인 · CAM3 D22 감지 유지에 따른 실패 1회 · 집기 추정 1회 · V5 검사 목록 · AGV2 복귀");
        Expect(plainTerms == "공급부 상태 기록 · 중계기 연결 확인 안 됨 · 제어보드 응답 확인 · 적재부 집기 실패(센서에 기어 남음) 1회 · 집기 성공(센서로 추정) 1회 · 중앙 서버 검사 목록 · 운반 AGV 복귀" &&
            AssistantTerms.Plain(plainTerms) == plainTerms && AssistantTerms.DeviceWithCode("CAM2") == "검사부(CAM2)" &&
            !AnswerSentence.Split("적재부 집기 성공(센서로 추정)은 1회입니다.")[0].IsEstimate,
            "plain terms · section names, devices, sensor words; idempotent; codes kept in evidence");
        Console.WriteLine("PASS · 쉬운 용어 · 공급부·검사부·적재부, 중계기·제어보드·물체 감지 센서");
        var (grounded, removed) = new AssistantIncidentTerms(["카메라 영상 수신 중단"])
            .Filter("카메라 수신이 끊겼습니다. 라파 중계 문제일 수 있습니다. 모터 고장을 확인하세요.");
        Expect(removed && grounded == "카메라 수신이 끊겼습니다.", "unrelated device and physical fault omitted");
        Expect(OllamaChat.CompleteText("검사를 확인했습니다.\n불량률 1.2") == "검사를 확인했습니다.", "drop truncated model sentence");
        Expect(AssistantSettings.Parse("{") == AssistantSettings.Default &&
            AssistantSettings.Parse("""{"baseUrl":"http://192.0.2.1:11434"}""") == AssistantSettings.Default, "invalid setting fallback");
        Expect(AssistantSettings.Parse("""{"model":"exaone3.5:2.4b","enabled":false,"timeoutSeconds":12}""") is
            { Model: "exaone3.5:2.4b", Enabled: false, TimeoutSeconds: 12 }, "configurable local model");
        using (var inventory = JsonDocument.Parse("""{"models":[{"model":"alias","size":10,"remote_host":"http://example.invalid"}]}"""))
            Expect(!OllamaChat.HasLocalModel(inventory.RootElement, "alias"), "remote alias refused");
        using (var bad = JsonDocument.Parse("""{"message":{"tool_calls":[{"function":{"name":"stop_motor","arguments":{}}},{"function":{"name":"current_state","arguments":{"url":"test"}}},{"function":{"name":"today_counts","arguments":{}}}]}}"""))
            Expect(OllamaChat.ValidCalls(bad.RootElement).SequenceEqual(["today_counts"]), "strict allowlist and empty arguments");

        using var fake = new FakeOllama();
        using var engine = new AssistantEngine(AssistantSettings.Default, fake);
        var empty = data with { Records = [], Archive = [], Equipment = [], ServerInspections = [] };
        var result = await engine.RunAsync(empty, AssistantQuestion.Parse("최근 적재 위치 알려줘"), null, null, null, default);
        Expect(result.Model == ModelUse.Skipped && result.Answer.Facts.Any(row => row.Value == AssistantLabels.Empty), "no data skips LLM");
        foreach (string question in new[] { "어제와 오늘 검사 수량 비교", "제품별 공급부터 검사와 적재 추적", "CAM1 가동해" })
        {
            result = await engine.RunAsync(data, AssistantQuestion.Parse(question), null, null, null, default);
            Expect(result.Model == ModelUse.Skipped && result.Narration.Notice == "현재 기록으로는 알 수 없습니다.", "unsupported query");
        }
        Expect(fake.Requests == 0, "unsupported and empty requests never contact Ollama");
        result = await engine.RunAsync(data, AssistantQuestion.Parse("CAM3 집기·재시도 SECRET_PERSON 192.0.2.211"), null, null, null, default);
        Expect(result.Model == ModelUse.Succeeded && fake.Requests == 3 && result.Answer.Facts.Any(item => item.Label == "적재부 집기 재시도"), "Ollama tool roundtrip");
        Expect(fake.Packets.All(packet => !packet.Contains("SECRET_PERSON") && !packet.Contains("192.0.2.211") &&
            !packet.Contains("JOB_PRIVACY_SENTINEL")), "prompt has no raw question or work ID");
        Expect(result.Narration.Notice.Contains("수치는 가렸습니다") && !result.Narration.Explanation.Contains("99"), "numeric guard on output");
        Console.WriteLine("PASS · 수량과 불량률, 모의 기록 제외, 시간순 근거, 조회 도구, 입력 보호, 숫자 검증, 중복 분석 방지, 오래된 수신 및 기록 없음");
        await CheckServerAsync(data);
    }

    private static async Task CheckShortcutsAsync()
    {
        string[] equivalents = ["전체 공정 상태 어때?", "공급 완료 몇 개야?", "불량과 미판정 몇 개야?", "팔레트 진행 상황",
            "장비들 연결 상태 어때?", "왜 멈췄어?", "마지막 에러 알려줘", "금일 작업 결과 요약해 줘"];
        for (int i = 0; i < AssistantShortcuts.All.Count; i++)
        {
            var p = AssistantShortcuts.All[i];
            Expect(AssistantQuestion.Parse(p.Question).Shortcut == p.Topic && AssistantQuestion.Parse(p.Label).Shortcut == p.Topic &&
                AssistantQuestion.Parse(equivalents[i]).Shortcut == p.Topic, "catalog and free text mapping " + p.Label);
        }
        var now = new DateTimeOffset(DateTime.Today.AddHours(14));
        var empty = new AssistantOperationData(now, true, [], [], []);
        Expect(AssistantQuestion.Parse("지금 현황이 어떻게 돼?").Shortcut == AssistantTopic.Overview &&
            AssistantQuestion.Parse("현재 상태 알려줘").Shortcut == AssistantTopic.Overview &&
            AssistantQuestion.Parse("검사부 상태").Shortcut == AssistantTopic.Inspection &&
            AssistantQuestion.Parse("적재부 상태").Shortcut == AssistantTopic.Loading &&
            AssistantQuestion.Parse("현재 AGV2 상태 알려줘").Shortcut is null &&
            AssistantQuestion.Parse("오늘 검사부의 오류 상태").Shortcut is null,
            "generic examples and station states preserve device, date, and diagnostic scoping");
        string Answer(AssistantTopic t, AssistantOperationData d) => AssistantOperations.Answer(t, d).Headline;
        Expect(AssistantQuestion.Parse("오늘 작업 보고서 보여줘").Shortcut == AssistantTopic.Today &&
            AssistantQuestion.Parse("오늘 검사 결과 몇 개야?").Shortcut == AssistantTopic.Inspection &&
            AssistantQuestion.Parse("어제 작업 보고서").Unsupported != null, "daily direct questions use the same dated records");
        Expect(Answer(AssistantTopic.Overview, empty).Split('\n') is [var supplyLine, var inspectionLine, var loadingLine] &&
            supplyLine.StartsWith("공급부") && inspectionLine.Contains("오늘 최종 검사 수량 확인 불가") &&
            loadingLine.StartsWith("적재부"), "three stations and same-day scope");
        Expect(Answer(AssistantTopic.Today, empty).Split('\n').Length == 3 &&
            !Answer(AssistantTopic.Today, empty).Contains("0개"), "missing day is not a confirmed zero");
        var deviceData = empty with { Devices = [
            new("CAM1-SUPPLY", "", "ONLINE", "RUNNING", now.AddSeconds(-1).ToString("O")),
            new("CAM2-INSPECTION", "", "ONLINE", "RUNNING", now.AddMinutes(-2).ToString("O"), "INSPECTION_CAMERA")] };
        var links = Answer(AssistantTopic.Devices, deviceData).Split('\n');
        Expect(links is ["공급부 · 연결됨", "검사부 · 연결 확인 불가", "적재부 · 연결 확인 불가"],
            "default connection answer uses fresh responses and omits receipt timestamps");
        var disconnected = deviceData with { Devices = [deviceData.Devices![0] with { ConnectionStatus = "OFFLINE" },
            deviceData.Devices[1] with { ConnectionStatus = "OFFLINE" }] };
        var disconnectLines = Answer(AssistantTopic.Devices, disconnected).Split('\n');
        Expect(disconnectLines[0] == "공급부 · 연결 끊김" && disconnectLines[1] == "검사부 · 연결 확인 불가",
            "explicit fresh disconnect differs from an old offline report");
        EquipmentObservation[] local = [
            new(AssistantDevice.Cam2, ObservationState.Waiting, "", now, true, Links: [
                new("상단 카메라", EquipmentLinkState.Connected, now), new("측면 카메라", EquipmentLinkState.Connected, now)]),
            new(AssistantDevice.Cam3, ObservationState.Waiting, "", now, true, Process: "자동 적재 대기", Links: [
                new("카메라", EquipmentLinkState.Connected, now), new("로봇팔", EquipmentLinkState.Disconnected, now)])];
        var localDeviceData = disconnected with { Equipment = local };
        var pcLinks = Answer(AssistantTopic.Devices, localDeviceData).Split('\n');
        var offlineLinks = Answer(AssistantTopic.Devices, localDeviceData with { Connected = false, Devices = null });
        Expect(pcLinks[1].Contains("상단 카메라 연결됨") && pcLinks[1].Contains("측면 카메라 연결됨") &&
            pcLinks[2].Contains("로봇팔 연결 끊김") && offlineLinks.Contains(pcLinks[1]) && offlineLinks.Contains(pcLinks[2]),
            "current component evidence takes precedence over stale server data and survives server outage");
        var linkDetail = AssistantOperations.Answer(AssistantTopic.Devices, localDeviceData, detailed: true);
        Expect(linkDetail.Headline.Contains("서버 마지막 수신") && linkDetail.Headline.Contains(now.AddMinutes(-2).ToString("HH:mm:ss")),
            "explicit detail includes actual server receipt time");
        var partialLinks = Answer(AssistantTopic.Devices, deviceData with { Devices = [deviceData.Devices![1] with { LastSeenAt = now.ToString("O") }],
            Equipment = [local[0] with { Links = [local[0].Links![0], new("측면 카메라", EquipmentLinkState.Unknown, null)] }] });
        Expect(partialLinks.Contains("상단 카메라 연결됨, 측면 카메라 연결 확인 불가") &&
            AssistantQuestion.Parse("검사부 연결 상태 자세히") is { Shortcut: AssistantTopic.Devices, Detailed: true, Devices: [AssistantDevice.Cam2] },
            "fresh server status does not fill a missing PC component and a detailed question keeps its station");
        AssistantRecord Place(string kind, int sec, int? slot = null, string result = "SUCCESS", string pallet = "P-27",
            string cycle = "c1", string work = "w") =>
            new(AssistantDevice.Cam3, kind, result, RecordSource.Server, now.AddSeconds(sec), "e" + sec.ToString(),
                work, Slot: slot, Pallet: pallet, Cycle: cycle, Method: "CAMERA");
        var a = Place("PLACEMENT_VERIFIED", -8, 1);
        var b = Place("PLACEMENT_VERIFIED", -7, 2);
        var c = Place("PLACEMENT_VERIFIED", -6, 4);
        var started = Place("PLACEMENT_STARTED", -2, 6, "STARTED", work: "second");
        var pallet = AssistantPallet.Summary([a, b, c, started], now);
        Expect(pallet.Contains("팔레트 설정 ID P-27") && pallet.StartsWith("1~2·4번 칸 적재 완료") && pallet.Contains("6번 칸 적재 중"),
            "real pallet, compact ranges, holes and actual in-progress slot");
        Expect(!AssistantPallet.Summary([a, b, c, started with { Kind = "OPERATION_COMPLETED", Result = "CANCELLED" }], now)
            .Contains("적재 중"), "completion/cancellation supersedes placement start");
        var replaced = Place("PALLET_REPLACED", -1, null, "CONFIRMED", cycle: "c2") with { Pallet = null };
        var changed = AssistantPallet.Summary([a, b, c, replaced], now);
        Expect(changed.Contains("번호 미확인") && changed.Contains("교체 완료") && !changed.Contains("P-27") &&
            !changed.Contains("번 칸"), "confirmed replacement resets evidence and does not invent next pallet ID");
        Expect(AssistantPallet.Summary([a with { OccurredAt = now.AddHours(-1) }], now).Contains("확인 불가"),
            "stale placement is not current");
        var full = Place("PALLET_INSPECTED", -4, null, "CONFIRMED") with { Occupancy = Enumerable.Repeat("Occupied", 6).ToArray() };
        var finish = Place("OPERATION_COMPLETED", -1, null, "COMPLETED");
        var marker = Place("STAGE_UPDATE", -3, null, "INFO") with { RecordedMessage = "팔레트 가득 참 · 자동 집기 종료" };
        Expect(!AssistantPallet.Summary([full, finish], now).Contains("교체 대기") &&
            AssistantPallet.Summary([full, marker, finish], now).Contains("교체 대기"), "exchange wait requires recorded full-pallet stop");
        var sentCam3 = Cam3EventOutbox.ToPayload(new(new("e-42", now.AddSeconds(-3), "operation-42", "PLACEMENT_VERIFIED",
            "적재", "SUCCESS", "4번 칸 영상 확인", 4, 1, null, "CAMERA", null, "cycle-12", null),
            new("test", "CAM3-ARM", "P-70")));
        var loadEvent = new ProcessEvent(40, "CAM3-ARM", null, null, sentCam3.Stage, sentCam3.Result, sentCam3.Message, "LIVE", now.ToString("O"));
        var finalEvent = new ProcessEvent(41, "CAM2-INSPECTION", null, null, "검사", "PENDING",
            JsonSerializer.Serialize(new { kind = "CAM2_FINAL", localProductId = "gear-12", occurredAt = now.AddSeconds(-4) }),
            "LIVE", now.ToString("O"));
        var supplyEvent = new ProcessEvent(42, "CAM1-SUPPLY", null, null, "공급", "COMPLETED", "공급 완료", "LIVE",
            now.ToString("O"), now.AddSeconds(-5).ToString("O"), "SUPPLY_GEAR_DONE", "supply-43",
            JsonSerializer.SerializeToElement(new { session_id = Guid.NewGuid(), gear_no = 1 }));
        ProcessEvent Final(long sequence, string work, string verdict, DateTimeOffset at) => finalEvent with
        {
            Sequence = sequence, Result = verdict, Message = JsonSerializer.Serialize(new { kind = "CAM2_FINAL", localProductId = work, occurredAt = at })
        };
        var midnight = new DateTimeOffset(now.LocalDateTime.Date);
        var workData = deviceData with { Events = [loadEvent, finalEvent, supplyEvent, supplyEvent with { Sequence = 43 },
            finalEvent with { Sequence = 44, Source = "MOCK", Result = "NG" },
            Final(45, "gear-old", "NG", midnight.AddTicks(-1)), Final(46, "gear-midnight", "OK", midnight),
            Final(47, "gear-failed", "FAILED", now.AddHours(-6)), Final(48, "gear-ng", "NG", now),
            Final(49, "sample_gear", "OK", now), Final(50, "gear-future", "NG", now.AddTicks(1)),
            finalEvent with { Sequence = 51 }, Final(52, "gear-early", "OK", midnight.AddHours(2))] };
        string inspection = Answer(AssistantTopic.Inspection, workData);
        var daily = AssistantOperations.Answer(AssistantTopic.Today, workData);
        Expect(Answer(AssistantTopic.Loading, workData).Contains("4번 칸 적재 완료") &&
            Answer(AssistantTopic.Loading, workData).Contains("팔레트 설정 ID P-70") &&
            inspection.Contains("정상 2개, 불량 1개, 미판정 1개, 측정 실패 1개") &&
            Answer(AssistantTopic.Overview, workData).Split('\n')[1].EndsWith(inspection["검사부 · ".Length..], StringComparison.Ordinal) &&
            daily.Headline.Contains("검사 기록 5개 · 정상 2개 · 불량 1개 · 불량률 33.3%") &&
            daily.Report!.Handover!.Groups.Single().Reason == "사유 미기록" &&
            daily.HasReport && daily.Report!.Range.Contains("00:00") && daily.Report.Range.Contains("14:00") &&
            daily.ToReportText("", "", "").Contains("미판정 1개, 측정 실패 1개"),
            "same day and same actual finals in overview, inspections, short report and copy");
        var sentStop = Cam3EventOutbox.ToPayload(new(new("e-stop", now.AddSeconds(-1), null, "AUTOMATION_STOPPED",
            "적재", "STOPPED", "운전 정지", null, 0, null, null, null, "cycle-12", null),
            new("test", "CAM3-ARM", "P-70")));
        var oldStop = loadEvent with { Sequence = 55, Stage = sentStop.Stage, Result = sentStop.Result, Message = sentStop.Message };
        var onlyNormal = finalEvent with { Result = "OK" };
        var loadingStateData = workData with { Events = [loadEvent, onlyNormal, supplyEvent, oldStop],
            Equipment = [local[0], local[1] with { Links = [new("카메라", EquipmentLinkState.Connected, now),
                new("로봇팔", EquipmentLinkState.Connected, now)] }] };
        var overview = AssistantOperations.Answer(AssistantTopic.Overview, loadingStateData);
        Expect(overview.Headline.Split('\n') is [_, var currentInspection, var currentLoading] &&
            currentInspection.Contains("정상 1개") && !currentInspection.Contains("측정 실패") &&
            currentLoading.Contains("자동 적재 대기") && currentLoading.Contains("오늘 영상 확인 적재 1개") &&
            !currentLoading.Contains("중단") && !overview.ShowPanelBasis,
            $"compact overview combines current PC loading and verified calendar-day event totals · {overview.Headline}");
        var expanded = AssistantOperations.Answer(AssistantTopic.Overview, loadingStateData, detailed: true);
        Expect(expanded.Headline.Contains("측정 실패 0개") && expanded.Headline.Contains("집계 범위") &&
            expanded.Headline.Contains("00:00") && !daily.ShowPanelBasis && daily.HasReport,
            "explicit numbers expose their full counts and time period while the daily report stays available");
        var previous = AssistantQuestion.Parse("전체 현황");
        var inspectionQuestion = AssistantQuestion.Parse("검사부 기록 보여줘", previous);
        var inspectionCounts = AssistantQuestion.Parse("수치 보여줘", AssistantQuestion.Parse("검사 결과"));
        Expect(AssistantQuestion.Parse("몇 시 기준이야?", previous, overview).BasisOf == overview &&
            inspectionQuestion.Devices is [AssistantDevice.Cam2] && inspectionQuestion.Topics.Contains("work_records") &&
            inspectionCounts.Shortcut == AssistantTopic.Inspection && inspectionCounts.Detailed &&
            AssistantQuestion.Parse("기록 보여줘", AssistantQuestion.Parse("적재 현황")).Devices is [AssistantDevice.Cam3],
            "basis, counts and natural follow-ups use focus, with an explicit station taking precedence");
        using var recordsEngine = new AssistantEngine(AssistantSettings.Default with { Enabled = false });
        var displayed = await recordsEngine.RunAsync(Sample(), inspectionQuestion, null, null, null, default);
        Expect(displayed.Model == ModelUse.Skipped && displayed.Answer.Headline.Contains("최종 판정") &&
            !displayed.Answer.Headline.Contains("적재"), "inspection records show the actual selected work records without a model");
        var broken = workData with { Events = null };
        var brokenReport = AssistantOperations.Answer(AssistantTopic.Today, broken);
        Expect(brokenReport.QueryFailed && !brokenReport.Headline.Contains("0개") &&
            Answer(AssistantTopic.Inspection, broken).Contains("확인 불가"), "failed event query never yields a confirmed zero");
        var uncertain = workData with { Events = [.. workData.Events!, finalEvent with { Sequence = 53,
            Message = """{"kind":"CAM2_FINAL","localProductId":"gear-undated"}""" }] };
        Expect(Answer(AssistantTopic.Inspection, uncertain).Contains("최종 검사 수량 확인 불가") &&
            AssistantOperations.Answer(AssistantTopic.Today, uncertain).Limits.Any(s => s.Contains("발생 시각")),
            "receiving an undated final today does not turn it into today's result");
        var badSupply = workData with { Events = [supplyEvent, supplyEvent with { Sequence = 54, OccurredAt = null, EventId = "other",
            EventType = "legacy", Message = """{"eventType":"SUPPLY_FINISHED","gear":2,"operationId":"op2"}""" }] };
        Expect(AssistantOperations.Answer(AssistantTopic.Today, badSupply).Report!.Processes.Single(p => p.Name == "공급부").Done.Contains("확인 불가"),
            "undated CAM1 completion and dated CAM1 completion cannot produce a definite total");
        var alarm = new ServerError("CAM2-INSPECTION", "CAMERA", "ERROR", "상단 카메라 응답 중단",
            now.AddSeconds(-2).ToString("O"), null, "cam2-error");
        var incidents = empty with { Errors = [alarm] };
        Expect(Answer(AssistantTopic.Error, incidents).Contains("검사부 · 오류 기록") &&
            Answer(AssistantTopic.Error, incidents).Contains(alarm.Description) && !Answer(AssistantTopic.Stop, incidents).Contains(alarm.Description),
            "an unrelated error does not become a stop reason");
        var logged = AssistantOperations.Answer(AssistantTopic.Today, workData with { Errors = [
            alarm, alarm with { OccurredAt = midnight.AddDays(-1).ToString("O") },
            alarm with { OccurredAt = "unknown" }] });
        Expect(logged.Report?.Timeline is [{ Device: "검사부" }] &&
            logged.ToReportText("", "", "").Contains(alarm.Description) &&
            logged.ToReportText("", "", "").Contains("발생 시각") && logged.Checks.Any(s => s.Contains("미해결") && s.Contains("검사부")) &&
            logged.ToReportText("", "", "").Contains("교대 인계"), "daily report and copy retain dated incidents, open alarm and missing-time limits");
        var stopData = workData with { Events = [supplyEvent with { Result = "ABORTED", Message = "공급 중단",
            Detail = JsonSerializer.SerializeToElement(new { session_id = Guid.NewGuid(), gear_no = 1, abort_cause = "WATCHDOG" }) }] };
        Expect(Answer(AssistantTopic.Stop, stopData).Contains("통신 감시 정지") &&
            !Answer(AssistantTopic.Stop, stopData).Contains(alarm.Description), "recent stop uses its own recorded cause");
        var handoverData = HandoverSample();
        var handoverAnswer = AssistantOperations.Answer(AssistantTopic.Today, handoverData);
        var handover = handoverAnswer.Report!.Handover!;
        Expect(handover.Groups.Length == 2 && handover.Groups.All(g => g.Readings.Length == 1 &&
            g.Readings[0].Contains("9.81 mm") && g.Readings[0].Contains("3.471 mm")) &&
            handoverAnswer.Report.Kpis.Last().Value == "50%" && handover.Pallet.StartsWith("교체 확인 1회") &&
            handoverAnswer.Checks is [var unverified] && unverified.Contains("4번 칸"),
            "deduplicated final with multiple causes and actual measurements, confirmed replacement and unresolved slot");
        var unrelated = handoverData.Events!.Last();
        var sameSlot = unrelated with { Sequence = 20, Message = unrelated.Message.Replace("\"slot\":2", "\"slot\":4") };
        var afterSuccess = AssistantOperations.Answer(AssistantTopic.Today, handoverData with { Events = [.. handoverData.Events!, sameSlot] });
        Expect(afterSuccess.Checks.All(s => !s.Contains("4번 칸")) && afterSuccess.Report!.Timeline.Any(t => t.Text.Contains("실패")),
            "matching work, cycle and slot resolves the handover while preserving original failure");
        var pendingOnly = AssistantOperations.Answer(AssistantTopic.Today, workData with { Events = [finalEvent] });
        Expect(pendingOnly.Report!.Kpis.Last().Value == "판정 없음" && pendingOnly.Report.Handover!.Pallet.Contains("확인 불가"),
            "no judged products has no percentage, and missing pallet telemetry has no confirmed zero");
        using var handler = new ShortcutServer();
        using var client = new CentralServerClient(new Uri("http://127.0.0.1/"), handler);
        handler.Fail = true;
        var failed = await AssistantOperations.ReadAsync(AssistantTopic.Overview, client, null, default);
        handler.Fail = false;
        var first = await AssistantOperations.ReadAsync(AssistantTopic.Inspection, client, null, default);
        var next = await AssistantOperations.ReadAsync(AssistantTopic.Inspection, client, null, default);
        Expect(failed.QueryFailed && failed.Source.Contains("서버 조회 실패") && first.Headline.Contains("정상 1개") && next.Headline.Contains("정상 2개") &&
            handler.HealthQueries == 3, "failure, retry and new authenticated client GET for every answer");
        using var restarted = new CentralServerClient(new Uri("http://127.0.0.1/"), handler);
        var restored = await AssistantOperations.ReadAsync(AssistantTopic.Inspection, restarted, null, default);
        Expect(restored.Headline.Contains("정상 2개") && handler.FromBeginning == 2,
            "new session replays today's durable server history across the 200-row boundary");
        Console.WriteLine("PASS · 추천 질문 8종, 서버 재조회, 기간·미판정·측정 실패, 팔레트와 영상 근거, 정지·오류, 연결 실패 후 재질문");
    }

    private sealed class ShortcutServer : HttpMessageHandler
    {
        internal bool Fail;
        internal int HealthQueries, FromBeginning;
        private int available = 201;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Expect(request.Method == HttpMethod.Get, "shortcut routes are GET only");
            string path = request.RequestUri!.PathAndQuery;
            if (path == "/health")
            {
                HealthQueries++;
                return Task.FromResult(Fail ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) :
                    Json("""{"status":"ok","database":"connected","schema_version":5}"""));
            }
            if (path == "/devices") return Task.FromResult(Json("""[{"device_id":"CAM2-INSPECTION","device_type":"INSPECTION_CAMERA"}]"""));
            int cursor = path switch { "/pc-events?after=0&limit=200" => 0, "/pc-events?after=200&limit=200" => 200,
                "/pc-events?after=201&limit=200" => 201, _ => throw new InvalidOperationException("unexpected path " + path) };
            if (cursor == 0) FromBeginning++;
            if (cursor == 201) available = 202;
            var at = new DateTimeOffset(DateTime.Today);
            var items = Enumerable.Range(cursor + 1, Math.Min(200, available - cursor)).Select(seq => new { sequence = seq,
                device_id = "CAM2-INSPECTION", source = "LIVE", stage = "검사", result = "OK",
                message = JsonSerializer.Serialize(new { kind = seq >= 201 ? "CAM2_FINAL" : "CAM2_TOP", occurredAt = at, localProductId = $"gear-{seq}" }),
                received_at = seq == 201 ? at.AddDays(-1) : at }).ToArray();
            return Task.FromResult(Json(JsonSerializer.Serialize(new { items, next_cursor = items[^1].sequence })));
        }
    }

    private static async Task CheckReviewRegressionsAsync(AssistantSnapshot data)
    {
        var failed = new List<string>();
        void Check(int number, bool passed, string check)
        {
            Console.WriteLine($"{(passed ? "PASS" : "FAIL")} · 리뷰 {number} · {check}");
            if (!passed) failed.Add(number.ToString());
        }

        var line = new AssistantRecord(AssistantDevice.Line, "LINE_STOPPED", "STOPPED", RecordSource.PcState,
            data.Now.AddSeconds(-1), "line");
        var agv = new AssistantRecord(AssistantDevice.Agv2, "fault", "fault", RecordSource.PcState,
            line.OccurredAt!.Value.AddSeconds(-5), "agv");
        var stop = AssistantFacts.Stop(data with { Records = [agv, line] }, null);
        Check(1, stop.Facts.First().Value.StartsWith("메인 라인") &&
            stop.Facts.Any(row => row.Label.Contains("같은 시간대") && row.Value.Contains("AGV2") && !row.ForModel) &&
            stop.Facts.Single(row => row.Label == "마지막 정상 기록").Value.Contains("판단 불가"), "라인 정지와 동시간대 AGV 이상");
        var agvAfterStop = agv with { OccurredAt = line.OccurredAt!.Value.AddMilliseconds(500) };
        Expect(AssistantFacts.Stop(data with { Records = [line, agvAfterStop] }, null).Facts[0].Value.StartsWith("메인 라인"),
            "line stop stays anchored when a separate alarm arrives immediately after it");

        var cam1 = AssistantFacts.Status(data, [AssistantDevice.Cam1]);
        Check(5, cam1.Facts.Single(row => row.Label == "CAM1 마지막 카메라 프레임").Value ==
            AssistantLabels.Time(data.Now.AddSeconds(-1)) &&
            cam1.Facts.Single(row => row.Label == "CAM1 마지막 제어부 응답").Value ==
            AssistantLabels.Time(data.Now.AddSeconds(-10)) &&
            cam1.Evidence.Any(row => row.Detail == "마지막 제어부 응답"), "카메라 프레임과 제어부의 서로 다른 실제 수신 시각");

        var earlier = new AssistantRecord(AssistantDevice.Cam2, "CAMERA_LOST", "UNKNOWN", RecordSource.PcState,
            data.Now.AddHours(-4), "morning");
        var scoped = data with { Records = [earlier, agv, line] };
        var errors = AssistantTools.All.Single(tool => tool.Name == "recent_errors");
        var counts = AssistantTools.All.Single(tool => tool.Name == "today_counts");
        Check(9, errors.Read(scoped, AssistantQuestion.Parse("오늘 CAM2 오류 몇 건?")).Facts
            .Any(row => row.Label == "CAM2 정지·오류" && row.Value.StartsWith("1건")) &&
            counts.Read(data, AssistantQuestion.Parse("CAM1과 CAM2 오늘 수량")).Facts.All(row =>
                !row.Label.StartsWith("CAM3") && !row.Label.StartsWith("V5 검사")), "오늘 오전 오류 및 CAM1·CAM2 다중 선택");

        string absent = Path.Combine(Path.GetTempPath(), "vc-assistant-review-" + Guid.NewGuid().ToString("N"));
        using var v5 = new FakeV5(data.Now.AddMinutes(-2));
        using var client = new CentralServerClient(new Uri("http://127.0.0.1/"), v5);
        var session = new AssistantServerSession(client, 9, [], []);
        var live = new AssistantLive(data.Now, [], [], [], false, false, false, null);
        var sources = new AssistantSources(absent, absent, absent, absent);
        var v5Result = await sources.ReadAsync(live, session, false, default);
        Check(2, v5Result.Records.Any(row => row is { Kind: "SUPPLY_FINISHED", Result: "COMPLETED", Gear: 1,
            Work: "ea799611-a536-473b-849a-dcffe3e25a70" }) &&
            v5Result.Records.Any(row => row is { Kind: "SUPPLY_FINISHED", Error: "SERIAL", IsIncident: true }) &&
            AssistantFacts.Totals(v5Result, [AssistantDevice.Cam1]).Facts[0].Value.Contains("완료 1건 · 중단 1건") &&
            v5Result.ServerSupplyRead, "V5 송신 형식의 일반 메시지와 detail");
        var completedSupply = v5Result.Records.Single(row => row is { Kind: "SUPPLY_FINISHED", Result: "COMPLETED" });
        Expect(AssistantSnapshot.Merge([completedSupply, completedSupply with { Source = RecordSource.PcPending, Key = "local-gear" }])
            is [{ Source: RecordSource.PcAndServer }], "V5 and PC supply session and gear number are merged");

        var localAlarm = new AssistantRecord(AssistantDevice.Cam1, "ALARM_OPENED", "FAILED", RecordSource.PcPending,
            data.Now.AddMinutes(-2), "local-alarm", Incident: FakeV5.AlarmId, Error: "SERIAL");
        var paired = AssistantSnapshot.Merge(v5Result.Records.Append(localAlarm));
        Check(3, paired.Count(row => row.Device == AssistantDevice.Cam1 && row.Error == "SERIAL" && row.Kind != "SUPPLY_FINISHED") == 1 &&
            paired.Any(row => row.Kind == "ALARM_OPENED" && row.Source == RecordSource.PcAndServer &&
                AssistantRecordText.Describe(row).Contains("해결")) &&
            AssistantFacts.ReportIncidents(data with { Records = paired.Except(paired.Where(row => row.Kind == "SUPPLY_FINISHED")).ToArray() })
                .Facts.Single().Value.StartsWith("1건"), "동일 error_id의 출처·해결 병합");

        var late = new ServerError("CAM2-INSPECTION", "CAMERA", "ERROR", "카메라 오류",
            data.Now.AddSeconds(-30).ToString("O"), null, ErrorId: "cam2-delayed");
        var monitor = new AssistantServerIncidents(data.Now.AddSeconds(-15));
        monitor.Read(session, null, baseline: true);
        monitor.Read(null, null);
        var lateEvent = new ProcessEvent(10, "CAM3-ARM", null, null, "적재", "STOPPED",
            """{"eventType":"AUTOMATION_STOPPED","operationId":"operation-late"}""", "LIVE",
            data.Now.ToString("O"), data.Now.AddSeconds(-40).ToString("O"));
        var lateSession = session with { Errors = [late], Events = [lateEvent], Cursor = 10 };
        var arrived = monitor.Read(lateSession, null);
        Check(6, arrived.Arrivals.Any(row => row is { Kind: "SERVER_ERROR" } && row.OccurredAt == data.Now.AddSeconds(-30)) &&
            arrived.Arrivals.Any(row => row is { Kind: "AUTOMATION_STOPPED" } && row.OccurredAt == data.Now.AddSeconds(-40)) &&
            arrived.Active.Length == 1 && monitor.Read(lateSession, null).Arrivals.Length == 0,
            "재연결 후 늦게 조회된 서버 오류 ID·작업 시퀀스와 재조회");

        var originalAlarm = AssistantIncident.From(localAlarm)!;
        var transient = AssistantIncident.From(earlier)! with { DetectedAt = data.Now.AddSeconds(-3) };
        Check(8, AssistantIncident.SelectFocus(transient, [originalAlarm], data.Now) == originalAlarm &&
            AssistantIncident.SelectFocus(transient, [transient, originalAlarm], data.Now) == transient &&
            AssistantIncident.SelectFocus(transient, [], data.Now) is null, "최근 CAM2 복구 즉시 메인 경고 해제 및 활성 CAM1 알람 복귀");
        var recentStop = AssistantIncident.From(line)! with { DetectedAt = data.Now.AddSeconds(-3) };
        Expect(AssistantIncident.SelectFocus(recentStop, [], data.Now) == recentStop,
            "recent line stop remains eligible for its existing analysis shortcut");
        var staleCamera = AssistantIncident.From(new AssistantRecord(AssistantDevice.Cam2, "SERVER_ERROR", "ERROR",
            RecordSource.Server, data.Now.AddSeconds(-8), "stale-camera", Error: "CAMERA", Active: true))!
            with { DetectedAt = data.Now.AddSeconds(-2) };
        Check(8, AssistantIncident.SelectFocus(staleCamera, [staleCamera], data.Now) is null &&
            AssistantIncident.SelectFocus(staleCamera, [staleCamera, transient], data.Now) == transient &&
            AssistantIncident.SelectFocus(recentStop, [transient], data.Now) == transient,
            "지연된 서버 카메라 경고를 숨기고 다른 현재 영상 끊김을 표시");

        var failedStage = new AssistantRecord(AssistantDevice.Cam3, "PLACEMENT_INSPECTED", "FAILED", RecordSource.PcSent,
            data.Now.AddSeconds(-20), "placement-failed", "operation-one");
        var failedOperation = failedStage with { Kind = "OPERATION_COMPLETED", Key = "failed-operation", OccurredAt = data.Now.AddSeconds(-19), Phase = "적재" };
        // The production CAM3 stop carries no work ID; the assistant links it to the failure written just before it.
        var unlinkedStop = failedStage with { Kind = "AUTOMATION_STOPPED", Result = "STOPPED", Key = "auto-stop", OccurredAt = data.Now.AddSeconds(-18), Work = null };
        var automaticStop = AssistantSnapshot.Merge([failedOperation, unlinkedStop]).Single(row => row.Kind == "AUTOMATION_STOPPED");
        var lateStop = unlinkedStop with { Key = "late-stop", OccurredAt = data.Now.AddSeconds(-10) };
        var restarted = new AssistantRecord(AssistantDevice.Cam3, "OPERATION_STARTED", "STARTED", RecordSource.PcSent,
            data.Now.AddSeconds(-18.5), "restart", "operation-two");
        Expect(automaticStop.Work == "operation-one" &&
            AssistantSnapshot.Merge([failedOperation, lateStop]).Single(row => row.Key == "late-stop").Work is null &&
            AssistantSnapshot.Merge([failedOperation, restarted, unlinkedStop]).Single(row => row.Key == "auto-stop").Work is null,
            "CAM3 stop links only to a failure within 3 s with no restart in between");
        var grouped = new AssistantIncidentQueue();
        var failureCard = AssistantFacts.Stop(data with { Records = [failedStage, failedOperation, automaticStop] }, null, automaticStop);
        Check(7, grouped.Offer(AssistantIncident.From(automaticStop)!, data.Now) &&
            !grouped.Offer(AssistantIncident.From(failedOperation)!, data.Now) &&
            !grouped.Offer(AssistantIncident.From(failedStage)!, data.Now) &&
            grouped.TryNext(out var detailed) && detailed?.Record == failedStage && !grouped.TryNext(out _) &&
            failureCard.Facts.First().Value.Contains("영상에서 물체 미확인") &&
            failureCard.Facts.Any(row => row.Label == "이후 기록" && row.Value.Contains("자동 운전 중단")),
            "같은 CAM3 작업의 상세 실패와 후속 자동 중단을 분석 한 건에 표시");

        string cam2Folder = Directory.CreateDirectory(Path.Combine(absent, "cam2")).FullName;
        string cam1Folder = Directory.CreateDirectory(Path.Combine(absent, "cam1")).FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(cam2Folder, "broken.event.json"), "{");
            var partialSources = new AssistantSources(absent, cam1Folder, cam2Folder, cam3Folder: cam2Folder);
            var partial = await partialSources.ReadAsync(live, session, false, default);
            var cam1Only = await partialSources.ReadAsync(live, null, false, default);
            Check(14, AssistantFacts.Totals(cam1Only, [AssistantDevice.Cam1]).Facts.Single().Value == AssistantLabels.Empty &&
                AssistantFacts.Handling(partial, null).Facts.Single().Value == AssistantLabels.Unavailable,
                "빈 CAM1·손상 CAM2/CAM3 및 V5 조회 성공");
            var perDevice = AssistantFacts.ReportIncidents(cam1Only, [AssistantDevice.Cam1, AssistantDevice.Cam2]);
            Expect(perDevice.Facts.Single(row => row.Label == "CAM1 정지·오류").Value == AssistantLabels.Empty &&
                perDevice.Facts.Single(row => row.Label == "CAM2 정지·오류").Value == AssistantLabels.Unavailable,
                "requested devices keep independent journal availability");

            var journalAlarm = new PendingPcEvent<Cam1WorkEvent>(new("watched", "공급", "FAILED", JsonSerializer.Serialize(new
                { eventType = "ALARM_OPENED", occurredAt = localAlarm.OccurredAt, incidentId = FakeV5.AlarmId, errorCode = "SERIAL" })), null);
            string watched = Path.Combine(cam1Folder, "watched.event.json");
            await File.WriteAllTextAsync(watched, JsonSerializer.Serialize(journalAlarm));
            var since = data.Now.AddMinutes(-5);
            File.SetLastWriteTimeUtc(watched, data.Now.UtcDateTime.AddSeconds(-1));
            using var journal = partialSources.WatchJournals();
            bool initial = journal.ReadNewIncidents(since, default).Any(row => row.Key == "watched");
            bool idle = journal.ReadNewIncidents(since, default).Length == 0;
            string sent = Directory.CreateDirectory(Path.Combine(cam1Folder, "sent")).FullName;
            File.Move(watched, Path.Combine(sent, Path.GetFileName(watched)));
            string lateFile = Path.Combine(cam1Folder, "late.event.json");
            await File.WriteAllTextAsync(lateFile, JsonSerializer.Serialize(journalAlarm with
            {
                Event = journalAlarm.Event with { EventId = "pc-late", Message = JsonSerializer.Serialize(new
                    { eventType = "ALARM_OPENED", occurredAt = since.AddMinutes(-10), incidentId = Guid.NewGuid(), errorCode = "LINK" }) }
            }));
            string newest = Path.Combine(cam1Folder, "newest.event.json");
            await File.WriteAllTextAsync(newest, JsonSerializer.Serialize(journalAlarm with
            {
                Event = journalAlarm.Event with { EventId = "pc-newest", Message = JsonSerializer.Serialize(new
                    { eventType = "ALARM_OPENED", occurredAt = data.Now.AddMilliseconds(10), incidentId = Guid.NewGuid(), errorCode = "LINK" }) }
            }));
            var changes = new List<AssistantRecord>();
            for (int i = 0; i < 40 && (!changes.Any(row => row.Source == RecordSource.PcSent) ||
                !changes.Any(row => row.Key == "pc-late") || !changes.Any(row => row.Key == "pc-newest")); i++)
            {
                await Task.Delay(25);
                changes.AddRange(journal.ReadNewIncidents(since, default));
            }
            Check(6, changes.Any(row => row.Key == "pc-late" && row.OccurredAt < since) &&
                changes.Any(row => row.Key == "pc-newest" && row.OccurredAt > data.Now), "파일 발견 기준으로 늦은 기록과 감시 시작 직후 기록 수집");
            var bounded = new AssistantIncidentQueue();
            for (int i = 0; i <= AssistantIncidentQueue.SeenCapacity; i++)
                bounded.Offer(originalAlarm with { Key = "bounded-" + i }, data.Now);
            int pending = 0;
            while (bounded.TryNext(out _)) pending++;
            bool limited = bounded.Find("bounded-0") is null && bounded.Find("bounded-1") is not null &&
                pending == AssistantIncidentQueue.PendingCapacity;
            bounded.Trim(data.Now.AddHours(27));
            bool expired = bounded.Find("bounded-1") is null;
            bounded.Clear();
            Check(15, initial && idle && changes.Any(row => row is { Key: "watched", Source: RecordSource.PcSent }) &&
                limited && expired && bounded.Offer(originalAlarm, data.Now), "증분 파일 감시·sent 이동 및 분석 대기·중복 키 제한");
        }
        finally { Directory.Delete(absent, recursive: true); }

        var midnight = data.Today;
        var reading = JsonSerializer.Deserialize<Cam2HeightSession.HeightMessage>(
            """{"type":"result","height_mm":8,"label":"THIN","started_mono":12,"ended_mono":13}""")!
            .ToReading()! with { CapturedAt = midnight.AddSeconds(1) };
        var top = new Cam2Inspection("GEAR-BOUNDARY", midnight.AddSeconds(-1), "PASS");
        var matcher = new Cam2HeightMatcher();
        matcher.Advance(11, null);
        matcher.Observe(reading);
        matcher.Advance(15, null);
        var matched = matcher.Merge([top], [new(top.ProductId, 11, 14)]).Single();
        var final = Cam2WorkEvent.Final(matched);
        using (var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new PendingPcEvent<Cam2WorkEvent>(final, null))))
        {
            var record = AssistantRecords.ReadPc(AssistantDevice.Cam2, stream, RecordSource.PcPending);
            var confirmed = new AssistantRecord(AssistantDevice.Cam2, "CAM2_FINAL", "OK", RecordSource.PcSent, midnight, "confirmed");
            var totals = AssistantFacts.Totals(data with { Records = [confirmed, record!] }, [AssistantDevice.Cam2]);
            // Unchanged CAM2 events carry no capture-time flag, so the record keeps no date and is left out of today entirely.
            Check(10, record is { Kind: "CAM2_FINAL", OccurredAt: null, ReceivedAt: null } &&
                totals.Facts.Any(row => row.Label == "CAM2 최종 검사" && row.Value.Contains("총 1건") && row.Value.Contains("불량률 0%")) &&
                totals.Evidence.All(row => !row.Detail.Contains("불량")), "자정 경계를 넘은 구형 측면 결과를 오늘 불량률에서 제외");
        }
        // CAM2 events are sent unchanged, so they do not say whether the side time was captured or received.
        // A final result whose side time falls on another date than the top capture is therefore left out of today.
        var sameDay = Cam2WorkEvent.Final(matched with { CapturedAt = midnight.AddSeconds(5), HeightCapturedAt = midnight.AddSeconds(9) });
        using (var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new PendingPcEvent<Cam2WorkEvent>(sameDay, null))))
            Expect(AssistantRecords.ReadPc(AssistantDevice.Cam2, stream, RecordSource.PcPending)?.OccurredAt == midnight.AddSeconds(9),
                "same-day CAM2 final keeps its reported time");

        using var handler = new FakeOllama("실제 파지가 확인되었습니다. 목표 위치에 도착했습니다. 적재가 확인되었습니다. 작업 기록을 대조하세요.");
        using var engine = new AssistantEngine(AssistantSettings.Default, handler);
        var progress = new List<AssistantNarration>();
        var reply = await engine.RunAsync(data, AssistantQuestion.Parse("CAM3 집기 재시도"), null, null, progress.Add, default);
        string[] unsupported = ["실제 파지", "도착", "적재가 확인"];
        Check(12, reply.Narration.Explanation.Contains("작업 기록을 대조") &&
            progress.Count > 0 && reply.Narration.Notice.Contains("화면의 확인된 사실") &&
            progress.Append(reply.Narration).All(row => unsupported.All(term => !row.Explanation.Contains(term))),
            "파지·위치·적재 단정 차단과 스트리밍");
        Check(17, HasPickupToolResult(handler.Packets) && !reply.Narration.Notice.Contains("질문 주제로"),
            "두 번째 채팅 요청의 도구 역할·이름·결과 및 대체 경로");
        using var invalidHandler = new FakeOllama(invalidToolArguments: true);
        using var fallbackEngine = new AssistantEngine(AssistantSettings.Default, invalidHandler);
        var fallback = await fallbackEngine.RunAsync(data, AssistantQuestion.Parse("CAM3 집기 재시도"), null, null, null, default);
        Expect(!HasPickupToolResult(invalidHandler.Packets) && fallback.Narration.Notice.Contains("질문 주제로") &&
            fallback.Answer.Facts.SequenceEqual(reply.Answer.Facts), "a matching answer alone does not pass the tool-roundtrip assertion");
        Expect(failed.Count == 0, "review regression " + string.Join(", ", failed));
    }

    private static bool HasPickupToolResult(List<string> packets)
    {
        if (packets.Count != 2) return false;
        using var request = JsonDocument.Parse(packets[1]);
        var messages = request.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        if (messages.Length != 4 || messages[2].GetProperty("role").GetString() != "assistant" ||
            messages[2].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString() != "pickup_retries" ||
            messages[3].GetProperty("role").GetString() != "tool" ||
            messages[3].GetProperty("tool_name").GetString() != "pickup_retries") return false;
        using var result = JsonDocument.Parse(messages[3].GetProperty("content").GetString()!);
        // The model receives plain operator words (CAM3 → 적재부).
        return result.RootElement.EnumerateArray().Any(row => row.GetProperty("label").GetString() == "적재부 집기 재시도" &&
            row.GetProperty("fact").GetString() == "1회");
    }

    private static async Task CheckServerAsync(AssistantSnapshot data)
    {
        var live = new AssistantLive(data.Now, [], [], [], false, false, false, null);
        string absent = Path.Combine(Path.GetTempPath(), "vc-assistant-isolated-" + Guid.NewGuid().ToString("N"));
        var sources = new AssistantSources(absent, absent, absent, absent);
        using var handler = new FakeV5(data.Now.AddMinutes(-2));
        using var client = new CentralServerClient(new Uri("http://127.0.0.1/"), handler);
        var result = await sources.ReadAsync(live, new AssistantServerSession(client, 9, [], []), false, default, readDetails: true);
        Expect(result.ServerRead && result.ServerDetails is [{ FailedMeasurements: 1 }] && handler.Requests.Count == 7,
            "existing V5 GET paths and optional details");
        using var incompleteHandler = new FakeV5(data.Now.AddMinutes(-2)) { OmitSupplyFields = true };
        using var incompleteClient = new CentralServerClient(new Uri("http://127.0.0.1/"), incompleteHandler);
        var incomplete = await sources.ReadAsync(live, new AssistantServerSession(incompleteClient, 9, [], []), false, default);
        Expect(incomplete.ServerRead && !incomplete.ServerSupplyRead &&
            AssistantFacts.Totals(incomplete, [AssistantDevice.Cam1]).Facts.Any(row =>
                row.Label == "V5 CAM1 공급 수량" && row.Value == AssistantLabels.Unavailable) &&
            incomplete.Records.All(row => row.Kind != "SUPPLY_FINISHED"), "V5 omits supply fields and receipt alone cannot prove occurrence");
        var unavailable = await sources.ReadAsync(live, null, false, default);
        Expect(unavailable.SourceLabel == AssistantLabels.PcOnly, "no authenticated server session");
        Console.WriteLine("PASS · 격리된 V5 응답으로 기존 GET 경로, 상세 조회, 수신/발생 분리, 인증 세션 없음 검증");
    }

    private static async Task CheckOllamaAsync(bool exaone)
    {
        var settings = exaone ? AssistantSettings.Default with { Model = "exaone3.5:2.4b" } : AssistantSettings.Default;
        using var engine = new AssistantEngine(settings);
        Expect(await engine.WarmAsync(default), "local Ollama warm-up");
        var data = Sample();
        if (exaone)
        {
            var secondary = await Explain("EXAONE · 자유 질문", AssistantQuestion.Parse("CAM3 집기 재시도 기록"), data);
            Expect(secondary.Narration.Notice.Contains("도구 호출을 지원하지 않아"), "EXAONE without tools fallback");
            return;
        }
        await Explain("현재 현황", AssistantQuestion.Preset(AssistantMode.Current), data);
        var retry = await Explain("자유 질문 · 집기 실패와 재시도", AssistantQuestion.Parse("CAM3 집기 실패와 재시도 알려줘"), data);
        Expect(!retry.Narration.Notice.Contains("질문 주제로"), "Qwen chose the registered pickup tool");
        foreach (var issue in data.Records.Where(row => row.Kind is "ALARM_OPENED" or "CAMERA_LOST" or "CONNECTION_CHANGED"))
            await Explain(AssistantLabels.Device(issue.Device) + " · " + AssistantRecordText.Describe(issue), AssistantQuestion.Preset(AssistantMode.Stop), data, issue);
        await Explain("오늘 작업 보고서", AssistantQuestion.Preset(AssistantMode.Report), data);
        var missing = data with { Records = [], Equipment = [], Archive = [], ServerInspections = [] };
        foreach (string question in new[] { "최근 적재 위치", "어제와 오늘 비교", "제품별 공급부터 적재 추적" })
        {
            var run = await engine.RunAsync(missing, AssistantQuestion.Parse(question), null, null, null, default);
            Expect(run.Model == ModelUse.Skipped, "missing and unsupported code response");
            Console.WriteLine($"PASS · {question} · {run.Narration.Notice}");
        }
        using var offline = new AssistantEngine(AssistantSettings.Default with { BaseUrl = new Uri("http://127.0.0.1:65534"), TimeoutSeconds = 3 });
        var fallback = await offline.RunAsync(data, AssistantQuestion.Preset(AssistantMode.Current), null, null, null, default);
        Expect(fallback.Model == ModelUse.Failed && fallback.Narration.Notice == AssistantLabels.ModelOff && fallback.Answer.Facts.Length > 0,
            "unavailable Ollama keeps facts");
        Console.WriteLine("PASS · 연결 실패 시 숫자와 근거 유지");

        async Task<AssistantRun> Explain(string name, AssistantQuestion question, AssistantSnapshot snapshot, AssistantRecord? issue = null)
        {
            var timer = Stopwatch.StartNew();
            int fragments = 0;
            var run = await engine.RunAsync(snapshot, question, issue, null, _ => fragments++, default);
            Expect(run.Model == ModelUse.Succeeded && fragments > 0 && run.Narration.Explanation.Length > 0,
                $"{name} actual explanation ({timer.Elapsed.TotalSeconds:0.0}s, {fragments} fragments, {run.Model}, {run.Narration.Notice})");
            Console.WriteLine($"PASS · {name} · {timer.Elapsed.TotalSeconds:0.0}s · {fragments}개 스트리밍 조각");
            Console.WriteLine(run.Narration.Explanation);
            if (run.Narration.Notice.Length > 0) Console.WriteLine(run.Narration.Notice);
            return run;
        }
    }

    internal static AssistantOperationData HandoverSample()
    {
        var now = new DateTimeOffset(DateTime.Today.AddHours(14));
        var gear = new Cam2Inspection("gear-12", now.AddMinutes(-12), "DEFECT")
        {
            HeightStatus = "THIN", HeightMm = 9.81m, DiameterStatus = "FAIL", DiameterMm = 3.471,
            AppearanceFailureReason = "구멍 직경 허용 범위 이탈"
        };
        ProcessEvent Inspection(long sequence, Cam2Inspection row)
        {
            var item = Cam2WorkEvent.Final(row);
            return new(sequence, "CAM2-INSPECTION", null, null, "검사", item.Result, item.Message, "LIVE",
                now.ToString("O"), EventId: item.EventId);
        }
        ProcessEvent Pallet(int sequence, string kind, string result, int? slot, string message)
        {
            var item = Cam3EventOutbox.ToPayload(new(new("event-" + sequence, now.AddSeconds(sequence - 60), "work-1",
                kind, "적재", result, message, slot, 1, null, "CAMERA", null, "cycle-2", null), new("test", "CAM3-ARM", null)));
            return new(sequence, "CAM3-ARM", null, null, item.Stage, item.Result, item.Message, "LIVE", now.ToString("O"));
        }
        var ng = Inspection(1, gear);
        return new(now, true, [new("CAM2-INSPECTION", "", "ONLINE", "RUNNING", now.ToString("O"), "INSPECTION_CAMERA")],
            [ng, ng with { Sequence = 2 }, Inspection(3, new("gear-12", now.AddMinutes(-4), "PASS") { HeightStatus = "PASS" }),
             Pallet(4, "PALLET_REPLACED", "CONFIRMED", null, "빈 팔레트 확인"),
             Pallet(5, "PLACEMENT_INSPECTED", "FAILED", 4, "적재 확인 실패"),
             Pallet(6, "PLACEMENT_VERIFIED", "SUCCESS", 2, "영상 확인")], []);
    }

    internal static AssistantSnapshot Sample()
    {
        var now = new DateTimeOffset(DateTime.Today.AddHours(12));
        var failed = new AssistantRecord(AssistantDevice.Cam3, "PICKUP_VERIFIED", "FAILED", RecordSource.PcPending,
            now.AddMinutes(-3), "pick", "JOB_PRIVACY_SENTINEL", Attempt: 1);
        var alarm = new AssistantRecord(AssistantDevice.Cam1, "ALARM_OPENED", "FAILED", RecordSource.PcPending,
            now.AddMinutes(-2), "alarm-a", Error: "SERIAL", Incident: "a123", Active: true);
        var final = new AssistantRecord(AssistantDevice.Cam2, "CAM2_FINAL", "OK", RecordSource.PcSent, now.AddMinutes(-18), "cam2", "test-gear");
        AssistantRecord[] records =
        [
            new(AssistantDevice.Cam1, "SUPPLY_FINISHED", "COMPLETED", RecordSource.PcPending, now.AddMinutes(-4), "gear-a", "supply-session", Gear: 1),
            alarm, alarm with { Source = RecordSource.Server, Key = "server:45", ReceivedAt = now.AddMinutes(-1) },
            final, final with { Key = "cam2-next", Work = "test-ng", Result = "NG", Height = "THIN" },
            failed, failed with { Kind = "PALLET_INSPECTED", Result = "CONFIRMED", Key = "pallet", OccurredAt = now.AddMinutes(-4) },
            failed with { Work = "OTHER_WORK", Kind = "PALLET_INSPECTED", Result = "CONFIRMED", Key = "other", OccurredAt = now.AddMinutes(-4) },
            failed with { Kind = "PICKUP_RETRY", Result = "STARTED", Key = "retry", Attempt = 2, OccurredAt = now.AddMinutes(-2) },
            failed with { Result = "INFERRED_SUCCESS", Key = "success", Attempt = 2, OccurredAt = now.AddMinutes(-1) },
            failed with { Kind = "PLACEMENT_VERIFIED", Result = "SUCCESS", Key = "video", Slot = 3, Attempt = 2, OccurredAt = now.AddSeconds(-50) },
            failed with { Kind = "STAGE_UPDATE", Result = "COMMAND_ACK", Key = "ack", Slot = 5, OccurredAt = now.AddSeconds(-30) },
            new(AssistantDevice.Cam2, "CAMERA_LOST", "UNKNOWN", RecordSource.PcState, now.AddMinutes(-6), "camera"),
            new(AssistantDevice.Cam3, "CONNECTION_CHANGED", "UNKNOWN", RecordSource.PcSent, now.AddSeconds(-10), "relay", Relay: null, Arduino: null)
        ];
        EquipmentObservation[] states =
        [
            new(AssistantDevice.Cam1, ObservationState.Waiting, "영상과 장비 응답 확인", null, true,
                LastFrame: now.AddSeconds(-1), LastControl: now.AddSeconds(-10)),
            new(AssistantDevice.Cam2, ObservationState.Running, "상단·측면 응답 확인", now.AddSeconds(-1), true),
            new(AssistantDevice.Cam3, ObservationState.Unavailable, "오래된 수신 · 현재 연결 확인 불가", now.AddMinutes(-10), false)
        ];
        return new(now, AssistantSources.Since(now), states, AssistantSnapshot.Merge(records),
            [new(now.AddMinutes(-15), "sim_ignore", "불량", true, true), new(now.AddMinutes(-13), "real_fixture", "정상", false, false)],
            [], ["시험 데이터 · CAM1~3 실장비 기록과 분리"],
            AssistantPcRead.Cam1 | AssistantPcRead.Cam2 | AssistantPcRead.Cam3, true, false);
    }

    private static void CheckLayout()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                // Exercise the actual templates without running MainWindow or starting a device session.
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                foreach (string dictionary in new[] { "Theme", "Screens/Equipment", "Themes/ConsoleInputs", "Screens/LiveVideo",
                    "Screens/Agv", "Screens/Login", "Screens/Monitor", "Screens/CameraDetail" })
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        { Source = new Uri($"/VisionCell.Wpf;component/{dictionary}.xaml", UriKind.Relative) });
                var theme = new ResourceDictionary { Source = new Uri("/VisionCell.Wpf;component/Themes/Light.xaml", UriKind.Relative) };
                app.Resources.MergedDictionaries.Add(theme);
                var ui = new AssistantPanelState();
                var fixture = new LayoutFixture(ui);
                var presenter = new ContentPresenter { Content = fixture, ContentTemplate = (DataTemplate)app.Resources["ConsoleOverview"] };
                var window = new Window
                {
                    Content = presenter, ShowActivated = false, ShowInTaskbar = false, Left = -5000, Top = -5000,
                    Width = 1260, Height = 630, WindowStyle = WindowStyle.None
                };
                window.Show();
                Layout(presenter);
                var panel = Find<AssistantPanel>(presenter).Single();
                var overview = Find<Grid>(presenter).First(grid => grid.ColumnDefinitions.Count == 3);
                var totals = Find<TextBlock>(presenter).Single(block => block.Text == "누적 검사 수량");
                bool OriginalLayout() => overview.ColumnDefinitions[0].Width == new GridLength(3.75, GridUnitType.Star) &&
                    overview.ColumnDefinitions[1].ActualWidth == 10 &&
                    overview.ColumnDefinitions[2].Width == new GridLength(1, GridUnitType.Star) &&
                    Math.Abs(overview.ColumnDefinitions[0].ActualWidth - 3.75 * overview.ColumnDefinitions[2].ActualWidth) < 1 &&
                    overview.RowDefinitions[0].Height == new GridLength(1.55, GridUnitType.Star) &&
                    overview.RowDefinitions[1].ActualHeight == 8 &&
                    overview.RowDefinitions[2].Height == new GridLength(1, GridUnitType.Star);
                Expect(panel.Visibility == Visibility.Collapsed && totals.IsVisible && OriginalLayout(),
                    "closed layout");
                var turn = new AssistantTurn("오늘 보고서");
                turn.Complete(new(new("오늘 작업 보고서", "시험 조회 범위", DateTimeOffset.Now, "PC 기록 기준",
                    [new("CAM2 검사", "총 2건")], [], ["시험 제한"], ["기록 확인"], true), new("한국어 설명"), ModelUse.Succeeded));
                ui.Show(turn);
                ui.SetOpen(true);
                ui.SetStrip("CAM1 · 시험 오류");
                Layout(presenter);
                Expect(panel.IsVisible && !totals.IsVisible && Math.Abs(overview.ColumnDefinitions[2].ActualWidth - 380) < 1 &&
                    overview.RowDefinitions[1].ActualHeight > 8, "open layout and strip");
                var shortcuts = Find<Button>(panel).Where(b => b.DataContext is AssistantShortcut).ToArray();
                Expect(shortcuts.Length == 8 && shortcuts.All(b => b.IsVisible && b.IsEnabled) &&
                    shortcuts.Select(b => b.Content).SequenceEqual(AssistantShortcuts.All.Select(p => p.Label)),
                    "eight visible preset buttons in catalog order");
                List<string> sent = [];
                AssistantTurn? activeQuestion = null;
                var incident = new AssistantTurn("자동 오류 분석");
                Expect(ui.TryBeginIncident(incident) && !ui.IsBusy && !ui.IsModelBusy &&
                    ui.CanSend && ui.CanSendShortcut && ui.InputHint == "" && ui.SendLabel == "보내기",
                    "automatic incident preparation must not lock the idle conversation");
                ui.Request = (mode, text) =>
                {
                    Expect(mode == AssistantMode.Free, "preset uses the ordinary chat route");
                    activeQuestion = new(text);
                    Expect(ui.TryBeginQuestion(activeQuestion, true), "accept question during background analysis");
                    sent.Add(text);
                };
                foreach (var button in shortcuts)
                {
                    int before = sent.Count;
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Layout(presenter);
                    Expect(shortcuts.All(b => !b.IsEnabled), "all preset buttons disabled during a query");
                    Expect(ui.ModelStatus == "서버 조회 중" && ui.SendLabel == "조회 중", "server query progress");
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Expect(sent.Count == before + 1 && sent[^1] == ((AssistantShortcut)button.DataContext).Question,
                        "single immediate send, full question, repeated click suppressed");
                    if (before == 1)
                    {
                        ui.Finish(incident);
                        Expect(ui.IsBusy && !ui.CanSendShortcut, "incident completion cannot unlock another question");
                    }
                    var failureAnswer = AssistantOperations.Answer(AssistantTopic.Supply, new(DateTimeOffset.Now, false));
                    activeQuestion!.Complete(new(failureAnswer, new(), ModelUse.Skipped));
                    ui.Finish(activeQuestion);
                    Expect(activeQuestion.IsDone && activeQuestion.Status == "조회 실패" && ui.CanSend &&
                        ui.CanSendShortcut && ui.LastServerQueryFailed && !ui.IsModelBusy && ui.InputHint == "",
                        "failed lookup is finished and immediately retryable even with hidden analysis");
                    Layout(presenter);
                }
                var ownership = new AssistantPanelState();
                var old = new AssistantTurn("이전 세션");
                var current = new AssistantTurn("현재 질문");
                Expect(ownership.TryBeginQuestion(old, false), "foreground question begins");
                ownership.Reset();
                Expect(ownership.TryBeginQuestion(current, false), "new session question begins");
                ownership.Finish(old);
                Expect(ownership.IsBusy && !ownership.CanSend && ownership.ModelStatus == AssistantLabels.ModelBusy,
                    "cancelled session must not clear a new active turn");
                ownership.Finish(current);
                Expect(shortcuts.All(b => b.IsEnabled), "presets re-enabled for another query");
                ui.SetPreparing(true);
                Layout(presenter);
                Expect(shortcuts.All(b => b.IsEnabled) && !ui.CanSend, "server shortcuts available while local model prepares");
                ui.SetPreparing(false);
                // The answer is shown first; the fact table is folded but still in the copy text.
                Expect(Find<TextBlock>(presenter).Any(block => block.Text == "한국어 설명" && block.IsVisible) &&
                    turn.ReportText.Contains("총 2건") && panel.FindResource("ConsolePanelBrush") is SolidColorBrush,
                    "answer first, folded facts, and report copy text");
                var daily = new AssistantTurn("오늘 작업 요약");
                Expect(ui.TryBeginQuestion(daily, true), "daily report retry can start");
                daily.Complete(new(AssistantOperations.Answer(AssistantTopic.Today, new(DateTimeOffset.Now, true, [], [], [])),
                    new(), ModelUse.Skipped));
                ui.Finish(daily);
                ui.Show(daily);
                Layout(presenter);
                Expect(!ui.LastServerQueryFailed && ui.LastServerQuery.Contains("조회 완료") &&
                    daily.CanCopy && !daily.ShowReportTiles && daily.AnswerSentences.Length == 3 &&
                    Find<Button>(panel).Any(b => b.IsVisible && b.DataContext == daily && Equals(b.Content, "보고서 크게 보기")) &&
                    Find<Button>(panel).Any(b => b.IsVisible && b.DataContext == daily && Equals(b.Content, "텍스트 복사")) &&
                    daily.ReportText.Contains(daily.Answer!.Report!.Range), "three daily rows, report controls and same snapshot in copy");

                var handoverTurn = new AssistantTurn("일일보고서");
                handoverTurn.Complete(new(AssistantOperations.Answer(AssistantTopic.Today, HandoverSample()), new(), ModelUse.Skipped));
                var reportWindow = new AssistantReportWindow(handoverTurn) { Owner = window, Width = 640, ShowActivated = false };
                reportWindow.Show();
                reportWindow.UpdateLayout();
                var reason = Find<Expander>(reportWindow).Single(e => Equals(e.Header, "높이 기준 미달 · 1개"));
                Expect(reason.IsVisible && !reason.IsExpanded, "reason is visible and starts collapsed");
                reason.IsExpanded = true;
                reportWindow.UpdateLayout();
                Expect(Find<TextBlock>(reason).Any(t => t.IsVisible && t.Text.Contains("3.471 mm") && t.Text.Contains("9.81 mm")) &&
                    handoverTurn.ReportText.Contains("3.471 mm"), "expanded reason and copy show the same final reading at minimum window width");
                reportWindow.Close();

                var light = ((SolidColorBrush)panel.FindResource("ConsolePanelBrush")).Color;
                app.Resources.MergedDictionaries.Remove(theme);
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    { Source = new Uri("/VisionCell.Wpf;component/Themes/Dark.xaml", UriKind.Relative) });
                Layout(presenter);
                Expect(light != ((SolidColorBrush)panel.FindResource("ConsolePanelBrush")).Color, "light and dark resources");
                ui.SetOpen(false);
                ui.SetStrip("");
                Layout(presenter);
                Expect(!panel.IsVisible && totals.IsVisible && OriginalLayout(), "original layout restored");

                const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
                var station = new StationViewModel();
                // Set only the initial page. Starting the normal login flow would connect live equipment.
                typeof(StationViewModel).GetField("_location", privateInstance)!.SetValue(station, new Location(Screen.Agvs));
                var monitor = new ContentPresenter { Content = station, ContentTemplate = (DataTemplate)app.Resources["MonitorScreen"] };
                window.Content = monitor;
                Layout(monitor);
                Expect(station.AgvOverview && Find<ContentControl>(monitor).Any(host =>
                    ReferenceEquals(host.ContentTemplate, app.Resources["AgvOverviewBody"])) &&
                    !Find<AssistantPanel>(monitor).Any(), "AGV overview initially uses its own template");
                station.ShowAssistantOverview();
                station.AssistantPanel.SetOpen(true);
                Layout(monitor);
                Expect(station.CameraOverview && Find<AssistantPanel>(monitor).Single().IsVisible &&
                    Find<Grid>(monitor).Any(grid => grid.ColumnDefinitions.Count == 3 &&
                        Math.Abs(grid.ColumnDefinitions[2].ActualWidth - 380) < 1), "assistant opens in the real overview from AGV");
                Console.WriteLine("PASS · 리뷰 17 · 원본 열 비율·간격과 AGV 화면에서 도우미 진입");

                station.Cam2.Connection.Begin();
                station.Cam2.Height.Connection.Begin();
                station.Cam2.Height.Connection.Received();
                for (int miss = 0; miss < 9; miss++) station.Cam2.Connection.Check();
                var lostCamera = new ConnectionAlarm(DateTime.Now, InspectionLine.Cameras[1], Recovered: false) { Id = 1 };
                station.AlarmHistory.Insert(0, lostCamera);
                Expect(station.ReadAssistantLive(DateTimeOffset.Now).ActiveCameraAlarms is [{ Device: AssistantDevice.Cam2 }],
                    "CAM2 packet loss remains an active camera alarm");
                station.Cam2.Connection.Received();
                var recoveredCamera = station.ReadAssistantLive(DateTimeOffset.Now);
                Expect(recoveredCamera.ActiveCameraAlarms is [] &&
                    recoveredCamera.Records.Any(row => row is { Device: AssistantDevice.Cam2, Kind: "CAMERA_LOST" }) &&
                    station.AlarmHistory.Contains(lostCamera),
                    "a healthy camera clears its active badge even if only the old loss entry is in the journal");
                Console.WriteLine("PASS · CAM2 현재 연결 상태와 과거 끊김 기록 분리");

                var receive = typeof(StationViewModel).GetMethod("ApplyAgv2", privateInstance)!;
                var now = DateTimeOffset.Now;
                var snapshot = new Agv2Snapshot("journal", 2, "idle", "standby", "idle", null, null, null, true,
                    [new(1, "agv-fault", "job", "fault", "standby", null, null, now.AddSeconds(-2)),
                     new(2, "agv-done", "job", "completed", "standby", null, null, now.AddSeconds(-1))]);
                receive.Invoke(station, [snapshot, true]);
                receive.Invoke(station, [snapshot with { Events = [] }, true]);
                var live = station.ReadAssistantLive(DateTimeOffset.Now);
                Expect(live.Records.Any(row => row is { Device: AssistantDevice.Agv2, Kind: "fault" }) &&
                    live.Records.Any(row => row is { Device: AssistantDevice.Agv2, Kind: "completed" }) &&
                    live.Agv2HistoryRead && !live.Agv2Connected &&
                    !station.ReadAssistantLive(DateTimeOffset.Now, live.Agv2Revision).Records.Any(row => row.Device == AssistantDevice.Agv2),
                    "AGV ApplyAgv2 retains two records after an empty response and incremental read does not repeat them");
                var history = new AssistantAgvHistory();
                history.Append(snapshot with { Events = Enumerable.Range(0, AssistantAgvHistory.Capacity + 1)
                    .Select(id => snapshot.Events[0] with { Sequence = id, EventId = $"bounded-{id}" }).ToArray() }, now);
                Expect(history.Read(now, 0).Length == AssistantAgvHistory.Capacity &&
                    history.Read(now.AddHours(27), 0).Length == 0, "AGV history count and age bounds");
                Console.WriteLine("PASS · 리뷰 4 · 실제 수신 적용 경로에서 다음 빈 응답 뒤에도 오류·복귀 근거 유지");

                string cam3Folder = Path.Combine(Path.GetTempPath(), "vc-assistant-cam3-" + Guid.NewGuid().ToString("N"));
                var outbox = new Cam3EventOutbox(cam3Folder);
                try
                {
                    typeof(StationViewModel).GetField("<Cam3Events>k__BackingField", privateInstance)!.SetValue(station, outbox);
                    var loading = new LoadingCameraView();
                    using var session = new CancellationTokenSource();
                    typeof(LoadingCameraView).GetField("_station", privateInstance)!.SetValue(loading, station);
                    typeof(LoadingCameraView).GetField("_view", privateInstance)!.SetValue(loading, session);
                    var execute = typeof(LoadingCameraView).GetMethod("ExecuteAsync", privateInstance)!;
                    Func<CancellationToken, Action<string>, Task> failed = (_, _) =>
                        Task.FromException(new InvalidOperationException("시험 · 적재 영상 확인 실패"));
                    ((Task)execute.Invoke(loading, ["시험 적재", failed, true])!).GetAwaiter().GetResult();
                    var rows = Directory.GetFiles(cam3Folder, "*.event.json").Select(path =>
                    {
                        using var stream = File.OpenRead(path);
                        return AssistantRecords.ReadPc(AssistantDevice.Cam3, stream, RecordSource.PcPending)!;
                    }).ToArray();
                    var fail = rows.Single(row => row is { Kind: "OPERATION_COMPLETED", Result: "FAILED" });
                    var raw = rows.Single(row => row.Kind == "AUTOMATION_STOPPED");
                    var stop = AssistantSnapshot.Merge(rows).Single(row => row.Kind == "AUTOMATION_STOPPED");
                    Expect(fail.Work is not null && raw.Work is null && stop.Work == fail.Work &&
                        AssistantIncident.From(fail)?.Key == AssistantIncident.From(stop)?.Key,
                        "unchanged CAM3 events are linked into one work key by the assistant");
                    Console.WriteLine("PASS · 리뷰 7 · 원본 CAM3 예외 처리 기록을 도우미가 같은 작업으로 연결");
                }
                finally
                {
                    outbox.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    if (Directory.Exists(cam3Folder)) Directory.Delete(cam3Folder, recursive: true);
                }
                window.Close();
                app.Shutdown();
                Console.WriteLine("PASS · 실제 WPF 템플릿의 닫힌 상태 복원, 380 DIP, 정지 띠, 답변 바인딩과 테마 전환");

                void Layout(ContentPresenter content)
                {
                    content.ApplyTemplate();
                    content.Measure(new Size(1260, 630));
                    content.Arrange(new Rect(0, 0, 1260, 630));
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                    content.UpdateLayout();
                }
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("WPF layout checks failed", failure);
    }

    private static IEnumerable<T> Find<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T found) yield return found;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(node, index))) yield return child;
    }

    private sealed record LayoutFixture(AssistantPanelState AssistantPanel);

    private static void Expect(bool value, string check)
    {
        if (!value) throw new InvalidOperationException("FAIL · " + check);
    }

    private sealed class FakeOllama(string explanation = "집기 확인 실패 99회", bool invalidToolArguments = false) : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        internal List<string> Packets { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (request.Method == HttpMethod.Get)
                return Json($$"""{"models":[{"model":"{{AssistantSettings.Default.Model}}","size":100}]}""");
            var packet = await request.Content!.ReadAsStringAsync(cancellationToken);
            Packets.Add(packet);
            if (packet.Contains("\"tools\""))
                return Json(invalidToolArguments
                    ? """{"message":{"tool_calls":[{"function":{"name":"pickup_retries","arguments":{"extra":true}}}]}}"""
                    : """{"message":{"tool_calls":[{"function":{"name":"pickup_retries","arguments":{}}}]}}""");
            var fragments = new[] { explanation[..(explanation.Length / 2)], explanation[(explanation.Length / 2)..] };
            return Json(string.Join("\n", fragments.Select(content => JsonSerializer.Serialize(new { message = new { content }, done = false }))) +
                "\n{\"done\":true}\n");
        }
    }

    private sealed class FakeV5(DateTimeOffset time) : HttpMessageHandler
    {
        internal const string AlarmId = "46d5fd1c248d4505ba055b23d6a825bc";
        internal System.Collections.Concurrent.ConcurrentBag<string> Requests { get; } = [];
        internal bool OmitSupplyFields { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Expect(request.Method == HttpMethod.Get, "read-only V5 API");
            string path = request.RequestUri!.PathAndQuery;
            Requests.Add(path);
            return Task.FromResult(path switch
            {
                "/health" => Json("""{"status":"ok","database":"connected","schema_version":5}"""),
                "/devices" => Json("[]"),
                "/statistics" => Json("""{"total":1,"ok":0,"ng":1,"failed":0,"pending":0}"""),
                "/inspections?limit=50" => Json(JsonSerializer.Serialize(new { items = new[]
                    { new { inspection_id = "test-1", product_id = "fixture", started_at = time, final_result = "NG" } } })),
                "/pc-events?after=9&limit=200" => Json(JsonSerializer.Serialize(new { next_cursor = 11,
                    items = OmitSupplyFields
                        ? new object[] { new { sequence = 10, device_id = "CAM1-SUPPLY", stage = "공급", result = "COMPLETED",
                            source = "LIVE", received_at = time, message = "공급 완료" } }
                        : new[] { SupplyRow(10, "COMPLETED", null), SupplyRow(11, "ABORTED", "SERIAL") } })),
                "/errors?limit=200" => Json(JsonSerializer.Serialize(new[] { new { error_id = AlarmId, device_id = "CAM1-SUPPLY",
                    error_code = "SERIAL", severity = "ERROR", description = "시리얼 오류", occurred_at = time, resolved_at = time.AddSeconds(10) } })),
                "/inspections/test-1" => Json("""{"measurements":[{"item_code":"HEIGHT","result":"NG"}]}"""),
                _ => throw new InvalidOperationException("unexpected V5 path " + path)
            });
        }

        private object SupplyRow(int sequence, string result, string? cause) => new
        {
            sequence, device_id = "CAM1-SUPPLY", station = "CAM1_SUPPLY", event_type = "SUPPLY_GEAR_DONE",
            event_id = $"gear-{sequence}", job_id = $"gear-{sequence}", job_seq = 1, stage = "공급", result,
            source = "LIVE", occurred_at = Stamp(time), received_at = Stamp(time.AddSeconds(10)),
            message = result == "COMPLETED" ? "투입 감지 후 왕복 시간이 끝났습니다." : "시리얼 응답이 없어 공급을 중단했습니다.",
            detail = new { session_id = "ea799611-a536-473b-849a-dcffe3e25a70", gear_no = sequence - 9,
                mode = "SINGLE", started_at = Stamp(time.AddSeconds(-4)), cylinder_started_at = Stamp(time.AddSeconds(-2)),
                ended_at = Stamp(time), outcome = result, abort_cause = cause }
        };

        private static string Stamp(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss",
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
