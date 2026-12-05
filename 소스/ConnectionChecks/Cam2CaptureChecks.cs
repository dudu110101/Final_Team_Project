using System.Globalization;
using System.IO;
using System.Text.Json;
using VisionCell.Wpf;

internal static class Cam2CaptureChecks
{
    internal static void Run()
    {
        string directory = Path.Combine(Path.GetTempPath(), "visioncell-evidence-" + Guid.NewGuid().ToString("N"));
        var first = DateTimeOffset.Parse("2026-12-02T14:54:04.3802983+09:00", CultureInfo.InvariantCulture);
        var second = first.AddMinutes(2);
        const string product = "same-gear";
        string AddTop(DateTimeOffset at)
        {
            string folder = Path.Combine(directory, "captures", "all",
                at.ToString("yyyyMMdd_HHmmss_ffffff", CultureInfo.InvariantCulture) + "_" + product);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(new
            {
                captured_at = at, product_id = product, saved_images = new { annotated = "top.png" }
            }));
            string picture = Path.Combine(folder, "top.png");
            File.WriteAllBytes(picture, [1]);
            return picture;
        }
        try
        {
            string original = AddTop(first);
            if (Cam2CaptureEvidence.Top(directory, product, first) != original ||
                Cam2CaptureEvidence.Top(directory, product, second) is not null)
                throw new Exception("다른 시각에 검사한 같은 제품의 상단 사진이 섞였습니다.");
            string next = AddTop(second);
            if (Cam2CaptureEvidence.Top(directory, product, second) != next)
                throw new Exception("뒤늦게 저장된 상단 사진을 찾지 못했습니다.");
            var sideDir = Directory.CreateDirectory(Path.Combine(directory, "Side", "gauge_edge_evidence"));
            string log = Path.Combine(sideDir.Parent!.FullName, "gauge_edge_comparison.jsonl");
            string Line(DateTimeOffset at, string name) => JsonSerializer.Serialize(new
                { started_mono = 1.0, ended_mono = 2.0, logged_at = at, representative = new { image = name } });
            File.WriteAllLines(log, [Line(first.AddDays(-1), "old.png"), Line(first, "side.png"), "{"]);
            File.WriteAllBytes(Path.Combine(sideDir.FullName, "old.png"), [1]);
            if (Cam2CaptureEvidence.Side(directory, first, 1, 2) is not null)
                throw new Exception("현재 측정의 사진이 없는 상태에서 다른 사진을 선택했습니다.");
            string side = Path.Combine(sideDir.FullName, "side.png");
            File.WriteAllBytes(side, [1]);
            if (Cam2CaptureEvidence.Side(directory, first, 1, 2) != side ||
                Cam2CaptureEvidence.Side(directory, first, 2, 3) is not null)
                throw new Exception("측면 사진과 측정 구간이 일치하지 않습니다.");

            var row1 = new Cam2Inspection(product, first, "PASS");
            var row2 = row1 with { CapturedAt = second };
            var matcher = new Cam2HeightMatcher();
            var pass1 = new Cam2AppearancePass(product, 1, 4);
            var pass2 = new Cam2AppearancePass(product, 5, 8);
            matcher.Advance(0, null);
            matcher.Observe(new Cam2HeightReading(2, 3, 4.1m, "NORMAL") { CapturedAt = first });
            matcher.Advance(4, null);
            var old = matcher.Merge([row1], [pass1]).Single();
            if (old.HeightMm != 4.1m || old.HeightStartedMono != 2 || old.HeightEndedMono != 3)
                throw new Exception("측면 측정 구간과 측정값을 보존하지 못했습니다.");
            if (matcher.Merge([row2, row1], [pass1])[0].HeightEventId != null)
                throw new Exception("새 검사에 이전 측면 측정이 연결됐습니다.");
            matcher.Observe(new Cam2HeightReading(6, 7, 4.3m, "NORMAL") { CapturedAt = second });
            matcher.Advance(8, null);
            var both = matcher.Merge([row2, row1], [pass2, pass1]);
            if (both[0].HeightMm != 4.3m || both[1].HeightMm != 4.1m)
                throw new Exception("같은 제품 ID의 개별 측정이 섞였습니다.");
            var events = new List<Cam2WorkEvent>();
            var journal = new Cam2InspectionJournal(e => { events.Add(e); return true; });
            journal.Observe([old]);
            journal.Observe(both);
            journal.Observe(both);
            journal.Observe([]);
            var finals = events.Where(e => e.EventId.StartsWith("C2F-")).ToArray();
            if (finals.Length != 2 || finals.Select(e => e.EventId).Distinct().Count() != 2)
                throw new Exception("서로 다른 두 검사 건을 구분하지 못했습니다.");
            Console.WriteLine("PASS: capture occurrence, late and missing pictures, exact side evidence, repeated product ID.");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
