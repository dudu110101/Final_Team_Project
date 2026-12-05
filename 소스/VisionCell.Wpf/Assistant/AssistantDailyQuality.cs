using System.Globalization;
using System.Text.Json;

namespace VisionCell.Wpf.Assistant;

// Keep each reading attached to the final inspection event that supplied it.
internal sealed record AssistantDailyQuality(string[] Causes, string? Note, decimal? Height, decimal? Diameter)
{
    internal static AssistantDailyQuality Read(JsonElement final)
    {
        string? Field(string name) => final.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        decimal? Millimeters(string name) => final.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDecimal(out var mm) ? mm : null;

        var height = Millimeters("heightMm");
        var causes = new HashSet<string>(StringComparer.Ordinal);
        string? heightCause = Field("heightStatus") switch
        {
            "THIN" => "높이 기준 미달", "THICK" => "높이 기준 초과", "OUT" => "높이 측정 범위 초과",
            "FAIL" when height is null => "유효한 높이 측정값 부족", "UNSURE" => "높이 판정 보류",
            "DEFECT" or "FAIL" => "높이 불량", _ => null
        };
        if (heightCause != null) causes.Add(heightCause);
        if (Field("diameterStatus") == "FAIL") causes.Add("구멍 직경 기준 이탈");
        if (Field("diameterStatus") == "MISSING") causes.Add("중앙 구멍 없음");
        if (Field("contaminationStatus") == "DEFECT") causes.Add("표면 이물질 검출");
        if (Field("qrStatus") is "NO_QR" or "UNREADABLE" or "UNREGISTERED" or "MIXED") causes.Add("QR 식별 실패");
        string? reason = Field("reason");
        string? appearance = Field("appearanceReason");
        // Retain the original wording in the reading, including defects whose measurements vary per product.
        var original = new[] { reason, appearance }.OfType<string>()
            .SelectMany(note => note.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct().ToArray();
        foreach (string note in original)
        {
            if (note.Contains("톱니")) causes.Add("톱니 개수 이상");
            else if (note.Contains("높이") && heightCause != null || note.Contains("QR") && causes.Contains("QR 식별 실패") ||
                (note.Contains("구멍") || note.Contains("직경") || note.Contains("지름")) &&
                    Field("diameterStatus") is "FAIL" or "MISSING" ||
                note.Contains("이물질") && Field("contaminationStatus") == "DEFECT" || note == "외관 불량") continue;
            else if (AssistantRecords.DisplayField(note, 100) is { } label) causes.Add(label);
        }
        if (Field("appearance") == "DEFECT" && original.All(s => s == "외관 불량" || s.Contains("높이")) &&
            causes.All(c => c == heightCause)) causes.Add("외관 불량");
        return new(causes.Order(StringComparer.Ordinal).ToArray(), AssistantRecords.DisplayField(string.Join(" / ", original), 220),
            height, Millimeters("diameterMm"));
    }

    internal static AssistantDefectGroup[] Group(IEnumerable<AssistantRecord> finals)
    {
        var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var row in finals.Where(r => AssistantRecordText.Verdict(r.Result) == "불량").OrderByDescending(r => r.OccurredAt))
        {
            var detail = row.InspectionDetail;
            string reading = $"{row.OccurredAt!.Value.ToLocalTime():HH:mm:ss} · {row.Work ?? "제품 번호 미확인"}" +
                $" · 높이 {Mm(detail?.Height)} · 구멍 직경 {Mm(detail?.Diameter)}";
            if (detail?.Note is { } note) reading += " · " + note;
            foreach (var cause in detail?.Causes is { Length: > 0 } causes ? causes : ["사유 미기록"])
            {
                if (!groups.TryGetValue(cause, out var rows)) groups[cause] = rows = [];
                rows.Add(reading);
            }
        }
        return groups.Select(g => new AssistantDefectGroup(g.Key, g.Value.ToArray()))
            .OrderByDescending(g => g.Readings.Length).ThenBy(g => g.Reason, StringComparer.Ordinal).ToArray();
    }

    private static string Mm(decimal? value) => value is { } mm ? mm.ToString("0.00######", CultureInfo.InvariantCulture) + " mm" : "미기록";
}
