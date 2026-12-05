using System.Globalization;
using System.IO;
using System.Text;

namespace VisionCell.Supply;

/// <summary>CAM1 history owned by the running application, including across station replacements.</summary>
public sealed class SupplyHistory
{
    internal SupplyTimeline Hardware { get; } = new();

    internal static void WriteCsv(string path, IEnumerable<SupplyEntry> entries)
    {
        path = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".supply-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
            {
                writer.WriteLine("시간,운전,내용,소요(초)");
                foreach (var entry in entries)
                {
                    var time = entry.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    var duration = entry.Duration is { TotalSeconds: >= 0 } elapsed
                        ? elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) : "";
                    writer.WriteLine($"{time},{CsvText(entry.Mode)},{CsvText(entry.Message)},{duration}");
                }
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string CsvText(string text)
    {
        if (text.TrimStart() is ['=' or '+' or '-' or '@', ..]) text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}

internal sealed record SupplyEntry(DateTimeOffset Time, Guid Session, int Gear, int Step,
    string Mode, string Message, TimeSpan? Duration, string? Result)
{
    public string TimeText => Time.ToLocalTime().ToString("MM-dd  HH:mm:ss");
    public string DurationText => Duration is { TotalSeconds: >= 0 } elapsed ? $"{elapsed.TotalSeconds:0.0}초" : "—";
}

internal sealed class SupplyTimeline
{
    public SortedSet<SupplyEntry> Rows { get; } = new(Comparer<SupplyEntry>.Create((a, b) =>
        (b.Time, b.Session, b.Gear, b.Step).CompareTo((a.Time, a.Session, a.Gear, a.Step))));
    public int Completed { get; private set; }

    internal void Add(SupplyReport report)
    {
        var mode = report.Continuous ? "연속" : "1회";
        bool Insert(DateTimeOffset time, int step, string text, string? result = null) =>
            Rows.Add(new(time, report.Session, report.Gear, step, mode, text, step == 2 ? time - report.Started : null, result));
        Insert(report.Started, 0, report.Continuous ? $"기어 {report.Gear} 공급 시작" : "1회 공급 시작");
        if (report.CylinderStarted is { } cylinder)
            Insert(cylinder, 1, "투입구 감지 · 실린더 왕복 시작");
        if (report.Ended is not { } ended) return;
        if (report.Outcome == "투입 감지·왕복 시간 종료")
        {
            if (Insert(ended, 2, "공급 완료 · 초기 자세 복귀", "공급 완료")) Completed++;
        }
        else Insert(ended, 2, SupplyOperatorText.Describe(report.Detail ?? report.Outcome), "공급 중단");
    }
}
