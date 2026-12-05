using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Data.Sqlite;

namespace VisionCell.Wpf.Archive;

internal sealed class ReportHistory(string root)
{
    public static string FilePath(string root, string day, bool pdf = false)
    {
        return Path.Combine(root, pdf ? "PDF" : "Excel", day.Substring(0, 4) + "년", day.Substring(5, 2) + "월", day + "_실검사" + (pdf ? ".pdf" : ".xlsx"));
    }

    public List<ReportFile> Snapshot(DateTime start, DateTime end)
    {
        string path = Path.Combine(root, "Excel");
        if (!Directory.Exists(path))
        {
            return new List<ReportFile>();
        }
        List<ReportFile> list = new List<ReportFile>();
        foreach (string item in Directory.EnumerateFiles(path, "*.xlsx", SearchOption.AllDirectories))
        {
            if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(item), new[] { "yyyy-MM-dd", "yyyy-MM-dd'_실검사'" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var result) && !(result < start) && !(result > end))
            {
                FileInfo fileInfo = new FileInfo(item);
                if (fileInfo.Exists)
                {
                    list.Add(new ReportFile(item, result, fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks));
                }
            }
        }
        return list.OrderBy<ReportFile, string>((ReportFile file) => file.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public ReportSearch Search(DateTime start, DateTime end, string term)
    {
        var files = Snapshot(start, end);
        var errors = new List<string>();
        var rows = new Dictionary<string, HistoryRow>(StringComparer.Ordinal);
        var store = new ArchiveStore(root);
        var exportOnly = new List<HistoryRow>();
        try
        {
            foreach (var row in store.ReadMetadata(start, end)) rows[row.Key] = row;
        }
        catch (Exception ex) when (ReportStatistics.IsReadError(ex)) { errors.Add("검사 원본 · " + ex.Message); }
        foreach (var file in files)
        {
            try
            {
                var day = file.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var metadata = rows.Values.Where(row => row.Day == day).ToArray();
                foreach (var row in ReadFile(file.Path, file.Day, metadata))
                    if (row.IsLive && rows.TryAdd(row.Key, row)) exportOnly.Add(row);
            }
            catch (Exception ex) when (ReportStatistics.IsReadError(ex)) { errors.Add(Path.GetFileName(file.Path) + " · " + ex.Message); }
        }
        try
        {
            foreach (var row in store.WithDisplaySequences(exportOnly.Concat(rows.Values.Where(row =>
                         row.ConfirmedQrNumber is null && !row.UnconfirmedQrSequence.HasValue)).DistinctBy(row => row.Key)))
                rows[row.Key] = row;
        }
        catch (Exception ex) when (ReportStatistics.IsReadError(ex)) { errors.Add("제품 표시 ID · " + ex.Message); }
        return new ReportSearch(rows.Values.Where(row => row.Product.Contains(term, StringComparison.OrdinalIgnoreCase)
                || row.Qr.Contains(term, StringComparison.OrdinalIgnoreCase)
                || row.DisplayProductId.Contains(term, StringComparison.OrdinalIgnoreCase)).OrderByDescending(row => row.Ticks).ToList(), files, errors);
    }

    internal (long Db, long Wal, long Size) DatabaseStamp()
    {
        string path = Path.Combine(root, "원본", "검사이력.sqlite3");
        var db = new FileInfo(path);
        var wal = new FileInfo(path + "-wal");
        return (db.Exists ? db.LastWriteTimeUtc.Ticks : 0, wal.Exists ? wal.LastWriteTimeUtc.Ticks : 0, wal.Exists ? wal.Length : 0);
    }

    public static List<HistoryRow> ReadFile(string path, DateTime day, IReadOnlyList<HistoryRow> metadata)
    {
        using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using SpreadsheetDocument spreadsheetDocument = SpreadsheetDocument.Open(stream, isEditable: false);
        WorkbookPart? obj = spreadsheetDocument.WorkbookPart ?? throw new InvalidDataException("Excel 통합 문서가 없습니다.");
        string id = (obj.Workbook.Sheets?.Elements<Sheet>().FirstOrDefault((Sheet item) => item.Name == "실시간 판정 이력") ?? throw new InvalidDataException("실시간 판정 이력 시트가 없습니다.")).Id?.Value ?? throw new InvalidDataException("검사 이력 시트 연결이 없습니다.");
        SheetData sheetData = ((obj.GetPartById(id) as WorksheetPart) ?? throw new InvalidDataException("검사 이력 시트를 읽을 수 없습니다.")).Worksheet.GetFirstChild<SheetData>() ?? throw new InvalidDataException("검사 이력 표가 없습니다.");
        string[] shared = obj.SharedStringTablePart?.SharedStringTable.Elements<SharedStringItem>()
            .Select(item => item.InnerText).ToArray() ?? [];
        Row[] array = sheetData.Elements<Row>().ToArray();
        string[] fullHeaders = array.Length == 0 ? [] : Values(array[0], shared, Reports.ExportHeaders.Length);
        int liveColumns = fullHeaders.SequenceEqual(Reports.ExportHeaders) ? Reports.ExportHeaders.Length :
            fullHeaders.Take(Reports.PreviousLiveHeaders.Length).SequenceEqual(Reports.PreviousLiveHeaders) ? Reports.PreviousLiveHeaders.Length : 0;
        if (liveColumns > 0)
        {
            var result = new List<HistoryRow>();
            foreach (var record in array.Skip(1))
            {
                var cells = Values(record, shared, liveColumns);
                if (cells.All(string.IsNullOrWhiteSpace)) continue;
                var saved = JsonSerializer.Deserialize<HistoryRow>(cells[^1]);
                if (saved is null || !saved.IsLive || saved.Key != cells[^2] || saved.Day != day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    throw new InvalidDataException("실검사 원본과 검사 식별자가 일치하지 않습니다.");
                result.Add(saved);
            }
            return result;
        }
        string[] headers = fullHeaders.Take(6).ToArray();
        bool legacy = headers.SequenceEqual(HistoryRow.LegacyHeaders);
        if (!legacy && !headers.SequenceEqual(HistoryRow.Headers))
            throw new InvalidDataException("검사 이력 열 구성이 다릅니다.");

        var metadataByRow = metadata.GroupBy(row => Identity(row, legacy))
            .ToDictionary(group => group.Key, group => new Queue<HistoryRow>(group));
        List<HistoryRow> list = new List<HistoryRow>();
        for (int num = 1; num < array.Length; num++)
        {
            string[] array2 = Values(array[num], shared);
            if (!array2.All(string.IsNullOrWhiteSpace))
            {
                DateTime dateTime = day.Date.AddSeconds(ParseSeconds(array2[0]));
                string product = array2[1];
                var historyRow = new HistoryRow($"file_{day:yyyyMMdd}_{num}", dateTime.Ticks,
                    dateTime.ToString("HH:mm:ss"), product, legacy ? array2[2] : product,
                    legacy ? array2[3] : array2[2], array2[4], array2[5],
                    legacy ? null : HeightReading.FromDisplay(array2[3]));
                if (metadataByRow.TryGetValue(Identity(historyRow, legacy), out var matches) && matches.TryDequeue(out var stored))
                {
                    historyRow = historyRow with
                    {
                        Key = stored.Key,
                        Ticks = stored.Ticks,
                        Qr = stored.Qr,
                        Cam2 = stored.Cam2,
                        Thickness = stored.Thickness ?? historyRow.Thickness,
                        UnconfirmedQrSequence = stored.UnconfirmedQrSequence
                    };
                }
                list.Add(historyRow);
            }
        }
        return list;
    }

    private static (string, string, string, string, string, string) Identity(HistoryRow row, bool legacy) =>
        legacy ? (row.Time, row.Product, row.Qr, row.Appearance, row.Verdict, row.Destination)
               : (row.Time, row.Product, row.Appearance, row.Height, row.Verdict, row.Destination);

    private static string[] Values(Row row, string[] shared, int length = 6)
    {
        string[] array = new string[length];
        Array.Fill(array, "");
        int num = 0;
        foreach (Cell item in row.Elements<Cell>())
        {
            int num2 = num++;
            string? text = item.CellReference?.Value;
            if (text != null)
            {
                num2 = 0;
                foreach (char item2 in text.TakeWhile(char.IsLetter))
                {
                    num2 = num2 * 26 + char.ToUpperInvariant(item2) - 65 + 1;
                }
                num2--;
            }
            if (num2 < 0 || num2 >= array.Length)
            {
                continue;
            }
            string text2 = item.CellValue?.Text ?? "";
            if (item.DataType?.Value == CellValues.SharedString)
            {
                if (!int.TryParse(text2, out var result) || result < 0 || result >= shared.Length)
                {
                    throw new InvalidDataException("Excel 문자열을 읽을 수 없습니다.");
                }
                text2 = shared[result];
            }
            else if (item.DataType?.Value == CellValues.InlineString)
            {
                text2 = item.InlineString?.InnerText ?? "";
            }
            array[num2] = text2;
        }
        return array;
    }

    private static int ParseSeconds(string value)
    {
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
        {
            if (!double.IsFinite(result) || result < 0.0)
            {
                throw new InvalidDataException("검사 시각이 올바르지 않습니다.");
            }
            return (int)Math.Round(result % 1.0 * 86400.0) % 86400;
        }
        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var result2))
        {
            return result2.Hour * 3600 + result2.Minute * 60 + result2.Second;
        }
        throw new InvalidDataException("검사 시각을 읽을 수 없습니다.");
    }
}
