using System.Globalization;
using System.Text.Json;

namespace VisionCell.Wpf.Archive;

// The upper camera's product ID can repeat. CapturedAt identifies the occurrence,
// and only the side event explicitly linked by that occurrence can supply height evidence.
internal sealed record Cam2ArchiveDetail
{
    public string Source { get; init; } = "CAM2_LIVE";
    public DateTimeOffset CapturedAt { get; init; }
    public string? HeightResult { get; init; }
    public decimal? HeightMm { get; init; }
    public double? DiameterMm { get; init; }
    public string? DiameterStatus { get; init; }
    public string? ContaminationStatus { get; init; }
    public int? TeethCount { get; init; }
    public string? QrStatus { get; init; }
    public string? Reason { get; init; }
    public string? SideEventId { get; init; }
    public DateTimeOffset? SideOccurredAt { get; init; }
    public double? StartedMono { get; init; }
    public double? EndedMono { get; init; }
    public bool HasSideLocator => SideEventId?.StartsWith("C2S-", StringComparison.Ordinal) == true
        && SideOccurredAt.HasValue && StartedMono.HasValue && EndedMono.HasValue;

    private sealed record Wire(string Kind, string? LocalProductId, DateTimeOffset? CapturedAt,
        DateTimeOffset? OccurredAt, string? Appearance, string? QrStatus, int? QrNumber,
        string? FinalResult, string? HeightStatus, string? HeightNote, decimal? HeightMm,
        double? DiameterMm, string? DiameterStatus, string? ContaminationStatus, int? TeethCount,
        string? Reason, string? AppearanceReason, string? SideEventId, DateTimeOffset? SideOccurredAt, double? StartedMono, double? EndedMono);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static Wire? Read(Cam2WorkEvent? item)
    {
        if (string.IsNullOrWhiteSpace(item?.Message)) return null;
        try { return JsonSerializer.Deserialize<Wire>(item.Message, Json); }
        catch (JsonException) { return null; }
    }

    internal static IEnumerable<HistoryRow> FromJournal(IReadOnlyList<Cam2WorkEvent> events)
    {
        var related = events.Where(item => item.EventId?.StartsWith("C2T-", StringComparison.Ordinal) == true
                || item.EventId?.StartsWith("C2S-", StringComparison.Ordinal) == true)
            .DistinctBy(item => item.EventId).ToDictionary(item => item.EventId);
        return events.Select(item => FromFinal(item, related)).OfType<HistoryRow>().DistinctBy(row => row.Key);
    }

    private static string? DefectReason(string verdict, Wire final, Wire? top)
    {
        if (verdict != "NG") return null;
        var reasons = (final.Reason ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(reason => reason != "외관 불량").ToList();
        string? appearance = final.AppearanceReason ?? top?.Reason;
        if (!string.IsNullOrWhiteSpace(appearance) && appearance != "외관 불량")
            reasons.AddRange(appearance.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        if (reasons.Count == 0)
        {
            if ((final.ContaminationStatus ?? top?.ContaminationStatus) == "DEFECT") reasons.Add("기어 표면의 유색 이물질 검출");
            switch (final.DiameterStatus ?? top?.DiameterStatus)
            {
                case "FAIL": reasons.Add("구멍 직경 허용 범위 이탈"); break;
                case "MISSING": reasons.Add("중앙 구멍 없음"); break;
            }
        }
        return string.Join("\n", reasons.Distinct());
    }

    internal static HistoryRow? FromFinal(Cam2WorkEvent item, IReadOnlyDictionary<string, Cam2WorkEvent>? related = null)
    {
        if (item.EventId?.StartsWith("C2F-", StringComparison.Ordinal) != true ||
            item.Result is not ("OK" or "NG" or "PENDING") || Read(item) is not { Kind: "CAM2_FINAL",
            CapturedAt: { } captured, LocalProductId: { } product } final ||
            string.IsNullOrWhiteSpace(product) || final.FinalResult != item.Result ||
            item.EventId != FormattableString.Invariant($"C2F-{product}-{captured.UtcTicks}")) return null;
        Wire? top = Read(related?.GetValueOrDefault("C2T-" + item.EventId[4..]));
        if (top?.Kind != "CAM2_TOP" || top.LocalProductId != product || top.OccurredAt != captured) top = null;
        Wire? side = final.SideEventId is { } sideId ? Read(related?.GetValueOrDefault(sideId)) : null;
        if (side?.Kind != "CAM2_SIDE") side = null;
        string? qrStatus = final.QrStatus ?? top?.QrStatus;
        int? qrNumber = final.QrNumber ?? (qrStatus == "REGISTERED" && top?.QrStatus == "REGISTERED" ? top.QrNumber : null);

        var inspection = new Cam2Inspection(product, captured, final.Appearance ?? "")
        {
            QrStatus = qrStatus, HeightStatus = final.HeightStatus,
            HeightMm = final.HeightMm, HeightNote = final.HeightNote
        };
        var detail = new Cam2ArchiveDetail
        {
            CapturedAt = captured, HeightResult = inspection.HeightVerdict, HeightMm = final.HeightMm,
            DiameterMm = final.DiameterMm ?? top?.DiameterMm, DiameterStatus = final.DiameterStatus ?? top?.DiameterStatus,
            ContaminationStatus = final.ContaminationStatus ?? top?.ContaminationStatus, TeethCount = final.TeethCount ?? top?.TeethCount,
            QrStatus = qrStatus, Reason = DefectReason(item.Result, final, top), SideEventId = final.SideEventId,
            SideOccurredAt = final.SideOccurredAt ?? side?.OccurredAt, StartedMono = final.StartedMono ?? side?.StartedMono,
            EndedMono = final.EndedMono ?? side?.EndedMono
        };
        string verdict = item.Result switch { "OK" => "정상", "NG" => "불량", _ => "대기" };
        string? heightCode = final.HeightStatus switch
        {
            "PASS" or "NORMAL" => "OK", "FAIL" when !final.HeightMm.HasValue => "FAILED",
            "DEFECT" or "FAIL" or "THIN" or "THICK" or "OUT" or "UNSURE" => "NG", _ => null
        };
        return new HistoryRow(item.EventId, captured.LocalDateTime.Ticks, inspection.Time, product,
            qrNumber?.ToString(CultureInfo.InvariantCulture) ?? "", inspection.Appearance, verdict, "",
            heightCode is null ? null : new HeightReading(final.HeightMm, null, heightCode, "CAM2_LIVE"), detail);
    }
}
