using System.Globalization;
using System.IO;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VisionCell.Wpf.Archive;

internal sealed record HeightReading(
    [property: JsonPropertyName("measured_value")] decimal? MeasuredValue,
    [property: JsonPropertyName("reference_value")] decimal? ReferenceValue,
    [property: JsonPropertyName("result")] string Result,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("deviation_mm")] decimal? ReportedDeviation = null)
{
    [JsonPropertyName("item_code")]
    public string ItemCode => "THICKNESS";

    [JsonPropertyName("unit")]
    public string Unit => "mm";

    [JsonIgnore]
    public decimal? Deviation => MeasuredValue - ReferenceValue ?? ReportedDeviation;

    [JsonIgnore]
    public bool Failed => Result is "NG" or "FAILED";

    [JsonIgnore]
    public string Display => Result switch
    {
        "OK" => "정상",
        "NG" when Deviation is decimal value =>
            "단차 " + value.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + " mm",
        "NG" => "불량 · 측정값 없음",
        "FAILED" => "측정 실패",
        "NOT_APPLICABLE" => "해당 없음",
        _ => "미측정"
    };

    public static HeightReading? FromDisplay(string text)
    {
        string display = text.Trim();
        switch (display)
        {
            case "" or "미측정" or "-": return null;
            case "정상": return new HeightReading(null, null, "OK", "EXCEL");
            case "측정 실패": return new HeightReading(null, null, "FAILED", "EXCEL");
            case "해당 없음": return new HeightReading(null, null, "NOT_APPLICABLE", "EXCEL");
            case "불량 · 측정값 없음": return new HeightReading(null, null, "NG", "EXCEL");
        }

        Match match = Regex.Match(display, @"^단차\s*([+-]\d+(?:\.\d+)?)\s*mm$");
        if (match.Success && decimal.TryParse(match.Groups[1].Value,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out decimal deviation))
            return new HeightReading(null, null, "NG", "EXCEL", deviation);

        throw new InvalidDataException("높이는 정상 또는 단차 +0.00 mm / 단차 -0.00 mm 형식이어야 합니다.");
    }
}
