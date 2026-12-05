using System.Globalization;
using System.Text.Json.Serialization;

namespace VisionCell.Wpf;

public sealed record Cam2Inspection(
    [property: JsonPropertyName("product_id")] string ProductId,
    [property: JsonPropertyName("captured_at")] DateTimeOffset CapturedAt,
    [property: JsonPropertyName("status")] string Status)
{
    [JsonPropertyName("number")]
    public int? QrNumber { get; init; }
    [JsonPropertyName("teeth_count")]
    public int? TeethCount { get; init; }
    [JsonPropertyName("diameter_mm")]
    public double? DiameterMm { get; init; }
    [JsonPropertyName("diameter_status")]
    public string? DiameterStatus { get; init; }
    [JsonPropertyName("contamination_status")]
    public string? ContaminationStatus { get; init; }

    internal bool HeightSettled { get; init; }
    internal Cam2AppearancePass? AppearancePass { get; init; }
    internal string? HeightEventId { get; init; }
    internal DateTimeOffset? HeightCapturedAt { get; init; }
    internal double? HeightStartedMono { get; init; }
    internal double? HeightEndedMono { get; init; }
    internal long? UnconfirmedQrSequence { get; init; }

    [JsonPropertyName("qr_status")]
    public string? QrStatus { get; init; }

    [JsonPropertyName("failure_reason")]
    public string? AppearanceFailureReason { get; init; }

    public string Time => CapturedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    [JsonIgnore]
    public string DisplayProductId => FormatDisplayProductId(CapturedAt.LocalDateTime, ConfirmedQrNumber, UnconfirmedQrSequence);
    internal string DisplayDay => CapturedAt.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    internal int? ConfirmedQrNumber => ConfirmedNumber(QrStatus, QrNumber);

    internal static int? ConfirmedNumber(string? status, int? number) => status == "REGISTERED" && number is >= 0
        ? number : null;

    internal static string FormatDisplayProductId(DateTime date, int? confirmedNumber, long? unconfirmedSequence)
    {
        if (confirmedNumber is { } number) return FormattableString.Invariant($"{date:yyyyMMdd}-{number:D3}");
        return unconfirmedSequence is > 0 ? FormattableString.Invariant($"{date:yyyyMMdd}-N{unconfirmedSequence:D3}") : "—";
    }

    private bool QrFailed => QrStatus is "NO_QR" or "UNREADABLE" or "UNREGISTERED" or "MIXED";
    private bool AppearanceFailed => Status == "DEFECT" || QrFailed;
    public string Appearance => AppearanceFailed ? "불량" : Status == "PASS" ? "정상" : "판정 보류";

    [JsonPropertyName("height_status")]
    public string? HeightStatus { get; init; }

    public decimal? HeightMm { get; init; }
    public string? HeightNote { get; init; }
    public string MeasuredHeight => HeightMm is { } height ? height.ToString("0.00", CultureInfo.InvariantCulture) + " mm" : "—";
    private bool HeightUnavailable => HeightStatus == "FAIL" && HeightMm is null;
    private bool HeightFailed => HeightStatus is "DEFECT" or "FAIL" or "THIN" or "THICK" or "OUT" or "UNSURE";
    public string HeightVerdict => HeightUnavailable ? "측정값 확인 불가" :
        HeightFailed ? "불량" : HeightStatus is "PASS" or "NORMAL" ? "정상" : HeightNote ?? "미측정";

    public string Verdict => AppearanceFailed || HeightFailed ? "불량" :
        Status == "PASS" && (HeightStatus is "PASS" or "NORMAL") ? "정상" : "대기";

    public string FailureReason
    {
        get
        {
            var appearance = AppearanceFailed
                ? (string.IsNullOrWhiteSpace(AppearanceFailureReason) ? QrFailed ? "QR 미인식" : "외관 불량" : AppearanceFailureReason)
                : null;
            var height = HeightStatus switch
            {
                "UNSURE" => "높이 판정 보류 (UNSURE)",
                "THIN" => "기어 높이가 기준보다 낮음",
                "THICK" => "기어 높이가 기준보다 높음",
                "OUT" => "높이 측정 범위 초과",
                "FAIL" when HeightUnavailable => "유효한 높이 측정값 부족",
                "DEFECT" or "FAIL" => "높이 불량",
                _ => null
            };
            return string.Join("\n", new[] { appearance, height }.Where(reason => reason is not null));
        }
    }
}
