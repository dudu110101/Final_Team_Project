using System.Text.Json;
using VisionCell.Wpf;

internal static class Cam2DeliveryChecks
{
    internal static void Run()
    {
        // Replay the Python worker's old compact UUID and its standard wire format.
        const string compact = "69acac25002343b88c28bcc7d64bdc9d";
        foreach (var id in new[] { compact, Guid.Parse(compact).ToString("D") })
        {
            var wire = JsonSerializer.Serialize(new { type = "result", height_mm = 8, label = "NORMAL",
                reading_id = id, captured_at = "2026-11-27T03:10:00+00:00", started_mono = 12.0, ended_mono = 13.0 });
            var received = JsonSerializer.Deserialize<Cam2HeightSession.HeightMessage>(wire)?.ToReading();
            if (received?.EventId != "C2S-" + compact || received.Millimeters != 8 ||
                received.CapturedAt != DateTimeOffset.Parse("2026-11-27T03:10:00+00:00"))
                throw new Exception("측면 검사 결과의 기록 번호·시간·높이를 보존하지 못했습니다.");
        }
        var records = new List<Cam2WorkEvent>();
        var journal = new Cam2InspectionJournal(item => { records.Add(item); return true; });
        var top = new Cam2Inspection("GEAR-1", DateTimeOffset.UtcNow, "PASS")
            { QrStatus = "REGISTERED", QrNumber = 15 };
        journal.Observe([top]);
        journal.Observe([top]);
        var side = new Cam2HeightReading(10, 11, 4.1m, "PASS");
        journal.Side(side);
        var result = top with { HeightSettled = true, HeightEventId = side.EventId, HeightStatus = "PASS", HeightMm = 4.1m };
        journal.Observe([result]);
        journal.Observe([result]);
        journal.Observe([]);
        if (records.Count != 3 || records.Select(x => x.EventId).Distinct().Count() != 3)
            throw new Exception("반복된 카메라 조회가 검사 기록을 중복 생성했습니다.");
        using var final = JsonDocument.Parse(records[2].Message);
        if (records[2].Result != "OK" || final.RootElement.GetProperty("sideEventId").GetString() != side.EventId ||
            final.RootElement.GetProperty("heightMm").GetDecimal() != 4.1m)
            throw new Exception("최종 검사 기록에서 실제 측면 결과를 확인할 수 없습니다.");

        var device = new ServerDevice("CAM2-INSPECTION", "CAM2", "ONLINE", "IDLE", null, "INSPECTION_CAMERA");
        if (StationViewModel.ResolveCam2Device([device]) != device ||
            StationViewModel.ResolveCam2Device([device with { DeviceType = "LOAD_ARM" }]) != null)
            throw new Exception("잘못된 장비에 검사 기록을 보낼 수 있습니다.");
        var counts = new Cam2InspectionStatistics();
        counts.Restore(records);
        counts.Record(records[2]);
        counts.Record(new Cam2WorkEvent("C2F-next", null, "NG", ""));
        if (counts.Total != 2 || counts.Good != 1 || counts.Bad != 1 || counts.RejectPercent != 50)
            throw new Exception("실제 최종 판정 집계가 상단·측면 또는 중복 기록을 포함했습니다.");
        var one = new Uri("http://agv-one.test:8092/");
        var two = new Uri("http://agv-two.test:8092/");
        StationViewModel.CheckAgvIdentity(one, "AGV1", two, "AGV2");
        foreach (var collision in new[] { (one, "AGV2"), (two, "agv1") })
        {
            try
            {
                StationViewModel.CheckAgvIdentity(one, "AGV1", collision.Item1, collision.Item2);
                throw new Exception("두 AGV 설정의 중복 주소 또는 ID를 허용했습니다.");
            }
            catch (System.IO.InvalidDataException) { }
        }
        Console.WriteLine("PASS: CAM2 repeated snapshots, matched result, device identity, actual totals, independent AGV endpoints.");
    }
}
