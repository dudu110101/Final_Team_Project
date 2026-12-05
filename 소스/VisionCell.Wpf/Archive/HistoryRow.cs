using System.Globalization;
using System.Text.Json.Serialization;

namespace VisionCell.Wpf.Archive;

internal sealed record HistoryRow(string Key, long Ticks, string Time, string Product, string Qr,
    string Appearance, string Verdict, string Destination, HeightReading? Thickness = null, Cam2ArchiveDetail? Cam2 = null,
    long? UnconfirmedQrSequence = null)
{
    public string Height => Thickness?.Display ?? "미측정";
    [JsonIgnore]
    public string ProcessingLocation => Verdict switch
    {
        "불량" => "불량 분류",
        "정상" when !string.IsNullOrWhiteSpace(Destination) => Destination,
        "정상" => "정상 팔레트행 · 적재 미확인",
        _ => "판정 대기"
    };
    public string MeasuredHeight => (Cam2?.HeightMm ?? Thickness?.MeasuredValue) is { } value
        ? value.ToString("0.00", CultureInfo.InvariantCulture) + " mm" : "확인 불가";
    public string HeightVerdict => Cam2?.HeightResult ?? Height;
    public string HoleDiameter => Cam2?.DiameterMm is { } value
        ? value.ToString("0.00#", CultureInfo.InvariantCulture) + " mm" : "확인 불가";
    public string DefectReason => !string.IsNullOrWhiteSpace(Cam2?.Reason) ? Cam2!.Reason! :
        Verdict == "불량" ? "확인 불가" : Verdict == "정상" ? "해당 없음" : "확인 불가";

    public bool IsSample => Key.StartsWith("sim_", StringComparison.OrdinalIgnoreCase)
        || Key.StartsWith("sample_", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Thickness?.Source, "MOCK", StringComparison.OrdinalIgnoreCase);

    public bool IsLive => !IsSample && (Cam2?.Source == "CAM2_LIVE" && Cam2.CapturedAt != default &&
        Key == FormattableString.Invariant($"C2F-{Product}-{Cam2.CapturedAt.UtcTicks}") ||
        Cam2 is null && (Thickness?.Source is "CAM2_LIVE" or "LIVE" ||
        Key.StartsWith("C2F-" + Product + "-", StringComparison.Ordinal) &&
        long.TryParse(Key.AsSpan(5 + Product.Length), CultureInfo.InvariantCulture, out long t) && t > 0));

    public bool HeightFailed => Thickness?.Failed == true;
    public bool AppearanceFailed => Appearance is not ("정상" or "미측정" or "해당 없음" or "판정 보류");
    public string Day => new DateTime(Ticks).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    [JsonIgnore]
    public string DisplayProductId => Cam2Inspection.FormatDisplayProductId(new DateTime(Ticks), ConfirmedQrNumber, UnconfirmedQrSequence);
    internal int? ConfirmedQrNumber => int.TryParse(Qr, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
        ? Cam2Inspection.ConfirmedNumber(Cam2?.QrStatus, number) : null;
    internal (string Key, string Day, long? PreviousSequence) DisplayOccurrence => (Key, Day, UnconfirmedQrSequence);

    [JsonIgnore]
    public string QrReadingLabel => Cam2?.QrStatus switch
    {
        "REGISTERED" => ConfirmedQrNumber.HasValue ? "등록 QR 판독" : "QR 번호 미확인",
        "UNREGISTERED" => "미등록 QR",
        "NO_QR" => "QR 미검출",
        "UNREADABLE" => "QR 판독 실패",
        "MIXED" => "QR 복수 판독",
        _ => "QR 기록 없음"
    };
    public string DateTimeLabel => new DateTime(Ticks).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    public string ShortDateTime => new DateTime(Ticks).ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    public string[] Cells => [Time, DisplayProductId, Appearance, MeasuredHeight, HeightVerdict, Verdict, HoleDiameter, ProcessingLocation];
    public static readonly string[] LiveHeaders = ["시각", "제품 ID", "외관", "높이 측정값", "높이 판정", "종합 판정", "구멍 직경"];
    public static readonly string[] Headers = ["시각", "제품 ID", "외관", "높이", "종합 판정", "처리 위치"];
    public static readonly string[] LegacyHeaders = ["시각", "제품 ID", "QR", "외관", "종합 판정", "처리 위치"];
}
