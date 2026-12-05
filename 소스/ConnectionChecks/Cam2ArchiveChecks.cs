using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VisionCell.Wpf;
using VisionCell.Wpf.Archive;

internal static class Cam2ArchiveChecks
{
    internal static void Run()
    {
        string root = Directory.CreateTempSubdirectory("VisionCell-CAM2-archive-check-").FullName;
        string cameras = Path.Combine(root, "camera-fixture");
        var at = new DateTimeOffset(2026, 12, 2, 10, 10, 0, TimeSpan.FromHours(9));
        var side = new Cam2HeightReading(11, 12, 7.82m, "THIN") { CapturedAt = at.AddSeconds(1) };
        var first = new Cam2Inspection("SAME-ID", at, "PASS")
        {
            HeightSettled = true, HeightEventId = side.EventId, HeightCapturedAt = side.CapturedAt,
            HeightStartedMono = 11, HeightEndedMono = 12, HeightMm = 7.82m, HeightStatus = "THIN",
            DiameterMm = 15.35, QrStatus = "REGISTERED", QrNumber = 2
        };
        var second = new Cam2Inspection(first.ProductId, at.AddMilliseconds(300), "DEFECT")
            { HeightSettled = true, AppearanceFailureReason = "치형 결손", HeightNote = "측정 결과 없음" };
        var firstFinal = Cam2WorkEvent.Final(first);
        var secondFinal = Cam2WorkEvent.Final(second);
        var firstDay = at.LocalDateTime.Date;
        string day = firstDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string excel = ReportHistory.FilePath(root, day);
        string pdf = ReportHistory.FilePath(root, day, pdf: true);
        string previous = Path.Combine(Path.GetDirectoryName(excel)!, day + ".xlsx");
        Directory.CreateDirectory(Path.GetDirectoryName(previous)!);
        using (var previousOutput = File.Create(previous))
            Reports.WriteExcel(previousOutput, [Cam2ArchiveDetail.FromFinal(firstFinal)!]);
        byte[] keep = File.ReadAllBytes(previous);
        Check(new ReportHistory(root).Search(firstDay, firstDay, first.ProductId).Rows.Single().Key == firstFinal.EventId,
            "기존 날짜 파일명에 저장된 실검사 보고서 조회");

        string oldDatabase = Path.Combine(root, "원본", "검사이력.sqlite3");
        Directory.CreateDirectory(Path.GetDirectoryName(oldDatabase)!);
        using (var db = new SqliteConnection("Data Source=" + oldDatabase))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE history(seq INTEGER PRIMARY KEY,event_key TEXT NOT NULL UNIQUE,day TEXT NOT NULL,ticks INTEGER NOT NULL,
                    time TEXT NOT NULL,product TEXT NOT NULL,qr TEXT NOT NULL,appearance TEXT NOT NULL,verdict TEXT NOT NULL,destination TEXT NOT NULL);
                INSERT INTO history VALUES(1,'sim_legacy',$day,1000,'10:00:00','MOCK','','정상','정상','');
                INSERT INTO history VALUES(2,$key,$day,$ticks,$time,$product,'','불량','불량','');
                """;
            cmd.Parameters.AddWithValue("$day",day);
            cmd.Parameters.AddWithValue("$key", secondFinal.EventId);
            cmd.Parameters.AddWithValue("$ticks", second.CapturedAt.LocalDateTime.Ticks);
            cmd.Parameters.AddWithValue("$time", second.Time);
            cmd.Parameters.AddWithValue("$product", second.ProductId);
            cmd.ExecuteNonQuery();
        }

        string topPath = ArchiveService.PicturePath(root, day, firstFinal.EventId, false);
        string sidePath = ArchiveService.PicturePath(root, day, firstFinal.EventId, true);
        var report = new ReportHistory(root);
        var statuses = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using (var archive = new ArchiveService(root, msg => { if (msg is not null) statuses.Enqueue(msg); }, cameras))
        {
            archive.Capture(Cam2WorkEvent.Top(first));
            archive.Capture(Cam2WorkEvent.Side(side));
            archive.Capture(firstFinal);
            archive.Capture(secondFinal);
            archive.Capture(firstFinal);
            var rows = report.Search(firstDay, firstDay, "").Rows;
            Check(rows.Count == 2 && rows.All(row => !row.IsSample), "반복 ID, 중복 이벤트 또는 모의 자료 필터");
            string migratedId = firstDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-N001";
            Check(report.Search(firstDay, firstDay, migratedId).Rows.Single().Key == secondFinal.EventId,
                "이전 SQLite의 QR 미확인 제품 ID 및 표시 ID 조회");
            var persisted = rows.Single(row => row.Key == firstFinal.EventId);
            Check(persisted.MeasuredHeight == "7.82 mm" && persisted.HoleDiameter == "15.35 mm" &&
                persisted.HeightVerdict == first.HeightVerdict && persisted.Verdict == first.Verdict &&
                persisted.DefectReason == first.FailureReason, "상단·측면 측정값과 판정");
            Check(!File.Exists(topPath) && !File.Exists(sidePath), "빈 사진 대기 상태");
            Wait(() => File.Exists(pdf) && File.Exists(excel) &&
                ReportHistory.ReadFile(excel, firstDay, []).Count == 2, "두 검사 건의 Excel/PDF 게시", statuses);
            var roundTrip = ReportHistory.ReadFile(excel, firstDay, []);
            Check(roundTrip.Count == 2 && roundTrip.Single(row => row.Key == firstFinal.EventId).Cam2 == persisted.Cam2,
                "SQLite 없는 Excel 검사 식별자·출처·측정값 복원");
            Check(Encoding.ASCII.GetString(File.ReadAllBytes(pdf), 0, 5) == "%PDF-", "PDF 문서 형식");
            Check(File.ReadAllBytes(previous).SequenceEqual(keep), "기존 일일 보고서 보존");
        }

        // A pre-upgrade final lacks diameter and side timing. Exact top/side IDs can recover them.
        using var wire = JsonDocument.Parse(firstFinal.Message);
        var legacy = wire.RootElement.EnumerateObject().Where(p => p.Name is not
            ("diameterMm" or "sideOccurredAt" or "startedMono" or "endedMono")).ToDictionary(p => p.Name, p => p.Value);
        var oldFinal = firstFinal with { Message = JsonSerializer.Serialize(legacy) };
        var recovered = Cam2ArchiveDetail.FromJournal([oldFinal, Cam2WorkEvent.Top(first), Cam2WorkEvent.Side(side)]).Single();
        Check(recovered.Cam2 is { DiameterMm: 15.35, HasSideLocator: true }, "이전 버전 원본 이벤트 결합");

        WriteTop(cameras, second, [9,9]);
        string sideDir = Path.Combine(cameras, "Side", "gauge_edge_evidence");
        Directory.CreateDirectory(sideDir);
        var sideLog = new { started_mono = 11, ended_mono = 12, logged_at = side.CapturedAt,
            representative = new { image = "first.png" } };
        File.WriteAllText(Path.Combine(cameras, "Side", "gauge_edge_comparison.jsonl"), JsonSerializer.Serialize(sideLog));
        File.WriteAllBytes(Path.Combine(sideDir, "first.png"), [3,4]);
        using (var restarted = new ArchiveService(root, msg => { if (msg is not null) statuses.Enqueue(msg); }, cameras))
        {
            restarted.Restore([firstFinal, secondFinal, firstFinal]);
            Wait(() => File.Exists(sidePath), "재시작 후 지연된 측면 사진", statuses);
            Check(!File.Exists(topPath) && !File.Exists(ArchiveService.PicturePath(root, day, secondFinal.EventId, true)),
                "다른 발생 건 사진 연결 차단");
            WriteTop(cameras, first, [1,2]);
            Wait(() => File.Exists(topPath), "지연된 상단 사진", statuses);
            Check(File.ReadAllBytes(topPath).SequenceEqual(new byte[] {1,2}) &&
                File.ReadAllBytes(sidePath).SequenceEqual(new byte[] {3,4}), "같은 발생 건 사진 원본 보관");
            Check(report.Search(firstDay, firstDay, first.ProductId).Rows.Count == 2, "재시작 멱등 저장");
        }
        using (var db = new SqliteConnection("Data Source=" + oldDatabase))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM history WHERE event_key='sim_legacy'";
            Check(Convert.ToInt32(cmd.ExecuteScalar()) == 1, "기존 모의 원본 보존");
        }
        VerifyDisplayIds(Path.Combine(root, "display-ids"), at);
        Console.WriteLine("PASS: CAM2 live archive, duplicate/reused IDs, legacy migration, independent daily Excel/PDF, delayed photos and restart.");
    }

    private static void VerifyDisplayIds(string root, DateTimeOffset at)
    {
        var first = new Cam2Inspection("same-camera-id", at, "DEFECT") { QrStatus = "NO_QR" };
        var second = first with { CapturedAt = at.AddSeconds(1), QrStatus = "UNREADABLE" };
        var nextDay = first with { CapturedAt = at.AddDays(1) };
        var concurrent = Enumerable.Range(2, 8).Select(i => first with { CapturedAt = at.AddSeconds(i) }).ToArray();
        var firstRow = Cam2ArchiveDetail.FromFinal(Cam2WorkEvent.Final(first))!;
        var secondRow = Cam2ArchiveDetail.FromFinal(Cam2WorkEvent.Final(second))!;
        var nextDayRow = Cam2ArchiveDetail.FromFinal(Cam2WorkEvent.Final(nextDay))!;
        var store = new ArchiveStore(root);
        var live = store.ReserveDisplaySequences([firstRow.DisplayOccurrence, secondRow.DisplayOccurrence]);
        Parallel.ForEach(concurrent, row => new ArchiveStore(root).ReserveDisplaySequences(
            [(Cam2WorkEvent.FinalEventId(row), row.DisplayDay, null)]));
        store.Append([secondRow, firstRow, firstRow, nextDayRow]);
        var restarted = new ArchiveStore(root);
        var rows = restarted.ReadMetadata(at.LocalDateTime.Date, at.LocalDateTime.Date.AddDays(1));
        var sameDay = rows.Where(row => row.Day == firstRow.Day).ToDictionary(row => row.Key);
        Check(live[firstRow.Key] == 1 && live[secondRow.Key] == 2 && rows.Count == 3 &&
            sameDay[firstRow.Key].DisplayProductId == (first with { UnconfirmedQrSequence = live[firstRow.Key] }).DisplayProductId &&
            sameDay[secondRow.Key].DisplayProductId == (second with { UnconfirmedQrSequence = live[secondRow.Key] }).DisplayProductId &&
            rows.Single(row => row.Key == nextDayRow.Key).DisplayProductId.EndsWith("-N001"),
            "실시간·이력 표시 ID 일치, 중복 이벤트, 날짜별 번호 및 재시작");
        var reserved = restarted.ReserveDisplaySequences(concurrent.Select(row =>
            (Cam2WorkEvent.FinalEventId(row), row.DisplayDay, (long?)null)));
        Check(reserved.Count == concurrent.Length && reserved.Values.Order().SequenceEqual(Enumerable.Range(3, 8).Select(i => (long)i)),
            "동시 번호 발급과 동일 캡처 재조회");
        string exported = ReportHistory.FilePath(root, secondRow.Day);
        Directory.CreateDirectory(Path.GetDirectoryName(exported)!);
        using (var file = File.Create(exported)) Reports.WriteExcel(file, [sameDay[secondRow.Key], sameDay[firstRow.Key]]);
        var copyRoot = Path.Combine(root, "restored-from-excel");
        string copy = ReportHistory.FilePath(copyRoot, secondRow.Day);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(exported, copy);
        var restoredRows = new ReportHistory(copyRoot).Search(at.LocalDateTime.Date, at.LocalDateTime.Date, "").Rows;
        Check(restoredRows.Count == 2 && restoredRows.All(row => row.DisplayProductId == sameDay[row.Key].DisplayProductId),
            "Excel 단독으로 재조회해도 기존 제품 ID 유지");
        Console.WriteLine("PASS: shared display IDs, persistent daily numbers, concurrent allocation, and Excel recovery.");
    }

    private static void WriteTop(string camera, Cam2Inspection row, byte[] bytes)
    {
        string dir = Path.Combine(camera, "captures", "all", row.CapturedAt.ToString("yyyyMMdd_HHmmss_ffffff",
            CultureInfo.InvariantCulture) + "_" + row.ProductId);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "top.png"), bytes);
        File.WriteAllText(Path.Combine(dir, "result.json"), JsonSerializer.Serialize(new
            { product_id = row.ProductId, captured_at = row.CapturedAt, saved_images = new { annotated = "top.png" } }));
    }

    private static void Wait(Func<bool> condition, string check, System.Collections.Concurrent.ConcurrentQueue<string> statuses)
    {
        if (!SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(35)))
            throw new Exception(check + " 시간 초과 · " + string.Join(" / ", statuses));
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception("검사 이력 확인 실패 · " + label);
    }
}
