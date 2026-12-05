using System.IO;
using System.Text.Json;
using VisionCell.Wpf;
using VisionCell.Wpf.PalletArm;

internal static class NormalPlacementTraceChecks
{
    internal static void Run()
    {
        var trace = new NormalPlacementTrace();
        var pass1 = new Cam2AppearancePass("same", 12, 13);
        var reject = new Cam2AppearancePass("bad", 14, 15);
        var pass2 = new Cam2AppearancePass("same", 16, 17);
        Cam2Inspection Row(Cam2AppearancePass pass, string status) =>
            new(pass.ProductId, DateTimeOffset.UnixEpoch.AddSeconds(pass.StartedAt), status)
                { AppearancePass = pass, HeightSettled = true, HeightStatus = "NORMAL" };
        var first = Row(pass1, "PASS");
        var bad = Row(reject, "DEFECT");
        var last = Row(pass2, "PASS");
        var passes = new[] { pass2, reject, pass1 };
        void Start()
        {
            trace.SetLineRunning(false, 9);
            trace.Observe(1, 0, [], []);
            trace.SetLineRunning(true, 11);
        }
        void Check(bool condition, string detail)
        {
            if (!condition) throw new Exception("정상 적재 이력 확인 실패 · " + detail);
        }

        trace.Observe(1, 0, [], []);
        trace.SetLineRunning(true, 11);
        trace.Observe(1, 1, [pass1], [first]);
        trace.BeginPickup("start-without-button", false);
        Check(trace.VerifyPlacement("start-without-button") == Cam2WorkEvent.FinalEventId(first),
            "메인 시작만으로 정상 검사 건의 적재 위치를 연결");

        trace.SetLineRunning(false, 9);
        trace.Observe(1, 0, [], []);
        trace.SetLineRunning(true, 11);
        trace.Observe(1, 1, [new("cleared", 7, 8)], []);
        trace.Observe(1, 1, [new("cleared", 7, 8)], []);
        trace.Observe(1, 2, [pass1, new("cleared", 7, 8)], [first]);
        trace.BeginPickup("after-start", false);
        Check(trace.VerifyPlacement("after-start") == Cam2WorkEvent.FinalEventId(first), "운전 시작 전 카메라 기록 제외");

        // The camera reports newest first, heights may settle in a different order.
        Start();
        trace.Observe(1, 3, passes, [last, bad]);
        trace.Observe(1, 3, passes, [bad, first, last]);
        trace.RecordRejectReceipt(bad, Task.CompletedTask);
        trace.BeginPickup("op1", false);
        Check(trace.VerifyPlacement("manual") is null, "다른 작업의 확인은 연결할 수 없음");
        Check(trace.VerifyPlacement("op1") == Cam2WorkEvent.FinalEventId(first), "재사용 제품명 중 앞의 발생 건");
        Check(trace.VerifyPlacement("op1") is null, "같은 영상 확인 재처리");
        trace.BeginPickup("op2", false);
        Check(trace.VerifyPlacement("op2") == Cam2WorkEvent.FinalEventId(last), "불량 제외 후 뒤의 발생 건");

        Start();
        trace.Observe(1, 3, passes, [first, last, bad]);
        trace.BeginPickup("op", false);
        trace.VerifyPlacement("op");
        trace.BeginPickup("op2", false);
        Check(!trace.Aligned && trace.VerifyPlacement("op2") is null, "배출 미확인 불량 다음 건 보호");
        Start();
        trace.Observe(1, 3, passes, [last]);
        trace.BeginPickup("early", false);
        Check(!trace.Aligned, "앞 제품 판정이 없을 때 다음 정상 오연결 차단");
        Start();
        trace.Observe(1, 1, [pass1], [first]);
        trace.BeginPickup("op", true);
        Check(!trace.Aligned, "배출기 사용 시 정상 통과 명령 응답 전 감지");
        Start();
        trace.Observe(1, 1, [pass1], [first]);
        trace.RecordRejectReceipt(first, Task.CompletedTask);
        trace.BeginPickup("op", true);
        trace.LoseCamera();
        Check(trace.VerifyPlacement("op") is null, "진행 중 카메라 연결 중단");
        Start();
        trace.Observe(1, 5, passes, [first, bad, last]);
        Check(!trace.Aligned, "스냅샷 누락");
        Start();
        trace.Observe(2, 1, [pass1], [first]);
        Check(!trace.Aligned, "카메라 재설정");
        Start();
        trace.Observe(1, 1, [new("old", 9, 12)], []);
        Check(!trace.Aligned, "기준 확인 이전부터 남아 있던 제품");
        Start();
        trace.BeginPickup("unexpected", false);
        Check(!trace.Aligned, "CAM2 관측 없는 센서 제품 방지");
        trace.SetLineRunning(true, 11);
        trace.Observe(1, 1, [pass1], [first]);
        trace.BeginPickup("after-unexpected", false);
        Check(trace.VerifyPlacement("after-unexpected") is null, "운전 중 순서가 끊긴 뒤 임의로 연결하지 않음");

        var empty = Enumerable.Repeat(PalletOccupancy.Empty, 6).ToArray();
        var filled = empty.ToArray();
        filled[4] = PalletOccupancy.Occupied;
        Check(LoadingCameraView.OnlyTargetFilled(empty, filled, 5), "5번 칸만 빈 상태에서 점유 상태로 변경");
        filled[2] = PalletOccupancy.Occupied;
        Check(!LoadingCameraView.OnlyTargetFilled(empty, filled, 5), "다른 칸도 변경됨");
        Check(!LoadingCameraView.OnlyTargetFilled(filled, filled, 5), "처음부터 점유 상태인 칸");

        // Late delivery may bind the event to a different current pallet on the server.
        // Retain the identification that accompanied the camera confirmation.
        var verified = new Cam3WorkEvent("event", DateTimeOffset.UtcNow, "op", "PLACEMENT_VERIFIED",
            "적재", "SUCCESS", "영상 확인", 5, 1, null, "CAMERA", null, "cycle", null,
            Cam2FinalEventId: Cam2WorkEvent.FinalEventId(first), PlacementPalletId: "P-17");
        var binding = new Cam3ServerBinding("demo", "CAM3", "P-18");
        var payload = Cam3EventOutbox.ToPayload(new(verified, binding));
        Check(payload.ProductId is null && payload.Message.Contains("P-17") && !payload.Message.Contains("P-18") &&
            payload.Message.Contains(Cam2WorkEvent.FinalEventId(first)) && payload.Message.Length <= 1000,
            "서버 지연 전송 중 팔레트 번호 변경 방지");
        var unidentified = Cam3EventOutbox.ToPayload(new(verified with { PlacementPalletId = null }, binding));
        Check(!unidentified.Message.Contains("P-18"), "미확인 번호를 현재 서버 설정으로 덮어쓰지 않음");
        var exchange = verified with { EventType = "PALLET_REPLACED", Cam2FinalEventId = null, PlacementPalletId = null, HasPalletSnapshot = true };
        Check(!Cam3EventOutbox.ToPayload(new(exchange, binding)).Message.Contains("P-18"), "교체 직후 이전 번호 제외");
        var legacy = exchange with { HasPalletSnapshot = false };
        Check(Cam3EventOutbox.ToPayload(new(legacy, binding)).Message.Contains("P-18"), "기존 기록의 서버 바인딩 보존");
        string folder = Path.Combine(Path.GetTempPath(), "vc-normal-trace-" + Guid.NewGuid().ToString("N"));
        var outbox = new Cam3EventOutbox(folder);
        try
        {
            outbox.IdentifyPallet("P-17");
            outbox.Capture(verified);
            outbox.IdentifyPallet(null);
            outbox.Capture(exchange with { EventId = "replacement" });
            var restored = outbox.ReadStoredPlacements().Single();
            Check(restored.HasPalletSnapshot && restored.PlacementPalletId == "P-17" &&
                restored.Cam2FinalEventId == verified.Cam2FinalEventId, "실제 저장 기록에서만 적재 연결 복구");
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var stored = Directory.GetFiles(folder, "*.event.json")
                .Select(path => JsonSerializer.Deserialize<Cam3Pending>(File.ReadAllText(path), json)!)
                .Single(item => item.Event.EventType == "PALLET_REPLACED");
            Check(stored.Event.HasPalletSnapshot && stored.Event.PlacementPalletId is null &&
                !Cam3EventOutbox.ToPayload(stored with { Binding = binding }).Message.Contains("P-18"),
                "실제 교체 기록의 미확인 번호를 나중 서버 연결에도 보존");
        }
        finally
        {
            outbox.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
        Console.WriteLine("PASS: ordered CAM2 passes, D22 operation identity, camera-confirmed slot changes and trace interruption.");
    }
}
