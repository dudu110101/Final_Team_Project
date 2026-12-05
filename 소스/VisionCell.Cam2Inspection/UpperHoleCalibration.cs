using System.Text.Json.Nodes;

namespace VisionCell.Cam2Inspection;

public sealed record HoleReading(string Status, string Message, double? Millimeters = null, double? RawMillimeters = null,
    double[]? AxisMillimeters = null);

public sealed class UpperHoleCalibration
{
    private const double ReferenceDiameter = 4.0;
    private readonly JsonObject? _record;
    private readonly bool _legacyIgnored;

    private UpperHoleCalibration(JsonObject? record, bool legacyIgnored = false)
    {
        _record = record;
        _legacyIgnored = legacyIgnored;
    }

    public static UpperHoleCalibration Load(string path)
    {
        if (!File.Exists(path))
            return new UpperHoleCalibration(null);
        if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject record)
            throw new InvalidDataException("구멍 보정 파일의 형식을 확인하세요.");
        int? schema = record["schema"]?.GetValue<int>();
        if (schema == 1 && record.ContainsKey("outer_diameter_mm"))
            return new UpperHoleCalibration(null, legacyIgnored: true);
        if (schema != 2 || record["method"]?.GetValue<string>() != "measured_normal_hole_diameter" ||
            record["camera_context"] is not JsonObject || string.IsNullOrEmpty(record["id"]?.GetValue<string>()))
            throw new InvalidDataException("지원하지 않는 구멍 보정 형식입니다.");
        double mm = PositiveNumber(record, "reference_hole_diameter_mm");
        double px = PositiveNumber(record, "reference_hole_diameter_px");
        double scale = PositiveNumber(record, "mm_per_px");
        if (mm != ReferenceDiameter || Math.Abs(scale - mm / px) > Math.Max(scale, mm / px) * 1e-9 ||
            record["image_width"]?.GetValue<int>() is not > 0 || record["image_height"]?.GetValue<int>() is not > 0)
            throw new InvalidDataException("보정 배율과 기준 구멍 값 또는 영상 크기를 확인하세요.");
        return new UpperHoleCalibration(record);
    }

    public HoleReading Measure(GearOutline? outline, int width, int height, JsonObject? cameraContext,
        double target = 4.0, double tolerance = 0.5)
    {
        if (!double.IsFinite(target) || !double.IsFinite(tolerance) || tolerance <= 0 || target <= tolerance)
            throw new ArgumentOutOfRangeException(nameof(tolerance), "구멍 기준과 허용오차는 양수이며 허용오차는 기준 지름보다 작아야 합니다.");
        if (outline is { Holes.Count: 0, Teeth.Count: not null } &&
            Math.Min(outline.Bounds.Width, outline.Bounds.Height) >= 0.8 * Math.Max(outline.Bounds.Width, outline.Bounds.Height))
            return new HoleReading("MISSING", "중앙 구멍이 없는 제품입니다.");

        if (_record is null)
        {
            string prefix = _legacyIgnored ? "기존 외경 보정값은 사용하지 않습니다. " : "";
            return new HoleReading("UNCALIBRATED", prefix + "실측 4mm 기준품의 구멍으로 먼저 보정하세요.");
        }
        if (width != _record["image_width"]!.GetValue<int>() || height != _record["image_height"]!.GetValue<int>() ||
            !MatchesContext((JsonObject)_record["camera_context"]!, cameraContext, _record["reference_manual_focus"]))
            return new HoleReading("CALIBRATION_MISMATCH", "보정 당시와 영상 크기 또는 카메라 설정이 다릅니다. 다시 보정하세요.");
        if (outline is not { Holes: [var hole] } || hole.Diameter == 0)
            return new HoleReading("UNAVAILABLE", "중앙 구멍 1개를 온전히 검출해야 지름을 판정할 수 있습니다.");

        double[] axes = hole.EllipseAxes;
        if (axes[1] <= 0 || axes[0] / axes[1] < 0.8)
            return new HoleReading("UNAVAILABLE", "구멍 경계가 많이 찌그러져 지름 확인이 필요합니다.");
        double scale = _record["mm_per_px"]!.GetValue<double>();
        double mm = hole.Diameter * scale;
        string status = mm >= target - tolerance - 1e-9 && mm <= target + tolerance + 1e-9 ? "PASS" : "FAIL";
        return new HoleReading(status, "실측 4mm 기준 구멍으로 보정한 타원 두 축 평균 지름입니다.",
            Math.Round(mm, 3), mm, axes.Select(axis => Math.Round(axis * scale, 3)).ToArray());
    }

    private static double PositiveNumber(JsonObject record, string key)
    {
        double value = record[key]?.GetValue<double>() ?? 0;
        if (!double.IsFinite(value) || value <= 0)
            throw new InvalidDataException($"유효하지 않은 보정 값: {key}");
        return value;
    }

    public static bool MatchesContext(JsonObject saved, JsonObject? current, JsonNode? manualFocus = null)
    {
        if (saved.Count == 0 || JsonNode.DeepEquals(saved, current))
            return true;
        if (current is null || current.Count == 0)
            return false;
        string? id = saved["camera_usb_interface"]?.GetValue<string>();
        if (string.IsNullOrEmpty(id))
        {
            var legacy = (JsonObject)current.DeepClone();
            legacy.Remove("camera_usb_interface");
            return JsonNode.DeepEquals(saved, legacy);
        }
        if (id != current["camera_usb_interface"]?.GetValue<string>())
            return false;
        if (Portable(saved, id) is not { } portableSaved)
            return false;
        if (manualFocus is not null && !portableSaved.ContainsKey("usb_focus"))
            portableSaved["usb_focus"] = new JsonObject { ["focus"] = manualFocus.DeepClone(), ["autofocus"] = 0 };
        return JsonNode.DeepEquals(portableSaved, Portable(current, id));
    }

    private static JsonObject? Portable(JsonObject context, string usbInterface)
    {
        if (context["setup"] is not JsonObject setup || setup["backend"]?.GetValue<string>() != "dshow" ||
            setup["camera"]?.GetValue<string>() is not { Length: > 0 } camera ||
            !camera.All(char.IsAsciiDigit) || context["source"]?.GetValue<string>() != $"USB camera {camera} / dshow")
            return null;
        if (context["device_id"] is { } device &&
            (device is not JsonValue value || !value.TryGetValue(out string? id) ||
                CameraSelection.UsbInterface(id) != usbInterface))
            return null;

        var portable = (JsonObject)context.DeepClone();
        portable.Remove("source");
        portable.Remove("device_id");
        ((JsonObject)portable["setup"]!).Remove("camera");
        return portable;
    }
}
