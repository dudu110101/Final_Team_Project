using System.Xml;
using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Data.Sqlite;

namespace VisionCell.Wpf.Archive;

internal sealed class ReportStatistics(string root)
{
    private readonly ReportHistory reports = new(root);
    private List<ReportFile>? files;
    private (long Db, long Wal, long Size) database;
    private SavedTotals? last;

    internal SavedTotals Read()
    {
        var snapshot = reports.Snapshot(DateTime.MinValue, DateTime.MaxValue);
        var stamp = reports.DatabaseStamp();
        if (last is not null && database == stamp && files is not null && snapshot.SequenceEqual(files)) return last;
        var result = reports.Search(DateTime.MinValue, DateTime.MaxValue, "");
        if (result.Errors.Count != 0) throw new IOException(string.Join(Environment.NewLine, result.Errors));
        files = result.Files;
        database = stamp;
        last = new SavedTotals(result.Rows.Count, result.Rows.LongCount(row => row.Verdict == "정상"),
            result.Rows.LongCount(row => row.Verdict == "불량"));
        return last;
    }

    internal static bool IsReadError(Exception ex) => ex is IOException or InvalidDataException or
        UnauthorizedAccessException or OpenXmlPackageException or FormatException or XmlException or
        ArgumentException or SqliteException or JsonException;
}
