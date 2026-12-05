using System.IO;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using VisionCell.Wpf;
using VisionCell.Wpf.Archive;

internal static class PlacementArchiveChecks
{
    internal static void Run()
    {
        string root = Directory.CreateTempSubdirectory("VisionCell-placement-").FullName;
        try { Verify(root); }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Verify(string root)
    {
        var at = DateTimeOffset.Now;
        var camera = new Cam2Inspection("reused-gear", at, "PASS")
            { HeightSettled = true, HeightStatus = "NORMAL", HeightMm = 8m, QrStatus = "REGISTERED", QrNumber = 8 };
        HistoryRow Row(Cam2Inspection item) => Cam2ArchiveDetail.FromFinal(Cam2WorkEvent.Final(item))!;
        var first = Row(camera);
        var second = Row(camera with { CapturedAt = at.AddMilliseconds(10) });
        var rejected = Row(camera with { CapturedAt = at.AddMilliseconds(20), Status = "DEFECT" });
        var store = new ArchiveStore(root);
        var place = new VerifiedPlacement(first.Key, "P-04", 2);
        store.SavePlacements([place]);
        store.Append([first, second, rejected]);
        var oldDay = store.Pending().Single();
        Check(store.Read(oldDay).Single(row => row.Key == first.Key).Destination == place.Label, "적재 기록 선도착");
        store.SavePlacements([new(second.Key, null, 5), new(rejected.Key, null, 3)]);
        store.MarkExported(oldDay, pdf: false);
        var day = store.Pending().Single();
        Check(day.Revision != oldDay.Revision && day.Excel == 0, "이전 게시가 새 적재 위치를 덮어씀");
        var rows = new ArchiveStore(root).Read(day);
        Check(rows.Single(row => row.Key == rejected.Key).ProcessingLocation == "불량 분류", "불량 분류에 칸 표시");
        Check(rows.Single(row => row.Key == second.Key).ProcessingLocation.Contains("5번 칸 영상 확인"), "같은 QR 재검사 구분");
        store.SavePlacements([place, new(second.Key, null, 5)]);
        Check(store.Pending().Single().Revision == day.Revision, "중복 기록 재처리");
        string path = ReportHistory.FilePath(root, day.Day);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var file = File.Create(path)) Reports.WriteExcel(file, rows);
        var fromExcel = ReportHistory.ReadFile(path, new DateTime(first.Ticks).Date, []);
        Check(fromExcel.Single(row => row.Key == first.Key).ProcessingLocation == place.Label, "Excel 적재 위치 복원");
        // The previous live workbook stored the key and JSON in J/K without a location column.
        var previousPath = Path.Combine(root, "previous-format.xlsx");
        File.Copy(path, previousPath);
        using (var doc = SpreadsheetDocument.Open(previousPath, true))
        {
            var sheet = doc.WorkbookPart!.WorksheetParts.Single().Worksheet;
            foreach (var sheetRow in sheet.Descendants<Row>())
            {
                string index = sheetRow.RowIndex!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var cells = sheetRow.Elements<Cell>().ToDictionary(c => c.CellReference!.Value!);
                cells["J" + index].Remove();
                cells["K" + index].CellReference = "J" + index;
                cells["L" + index].CellReference = "K" + index;
            }
            sheet.Save();
        }
        Check(ReportHistory.ReadFile(previousPath, new DateTime(first.Ticks).Date, []).Count == rows.Count,
            "이전 실검사 Excel 읽기");
        store.SavePlacements([new(first.Key, "P-04", 6)]);
        Check(store.Read(store.Pending().Single()).Single(row => row.Key == first.Key).ProcessingLocation.Contains("불일치"), "충돌 기록 위치 확정");
        Console.WriteLine("PASS: product-specific video-confirmed placements, duplicate QR, reject route, replay, conflicting evidence and Excel round-trip.");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
