using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

public sealed class SideCalibration
{
    public int Width { get; }
    public int Height { get; }
    public Rect Roi { get; }
    public int BaselineY { get; }
    public bool FrameDiagnostics { get; }
    // Anything whose top edge sits lower than this above the belt line is the belt edge, not a gear (4 mm gears stand ~100 px).
    public double MinimumGearHeightPixels { get; }
    public string? CameraName { get; }
    public string? CameraDeviceId { get; }
    public IReadOnlyDictionary<string, CameraControlValue> CameraControls { get; }
    public ThicknessVerdict Thickness { get; }
    public string? BackgroundError { get; }
    internal float[]? Reference { get; }
    internal (float[] Low, float[] High)? Background { get; }
    internal BeltContactLine? Contact { get; }

    private readonly (double Slope, double Intercept)? _scale;
    private readonly double _thinLimit;
    private readonly double _normalLimit;
    private readonly double _thickLimit;
    private readonly double _margin;
    private readonly double _upperBoundary;
    private readonly double _upperMargin;

    private SideCalibration(JsonElement config, string directory)
    {
        Width = GetInt(config, "width", 1280);
        Height = GetInt(config, "height", 720);
        CameraName = GetString(config, "camera_name");
        CameraDeviceId = GetString(config, "camera_device_id");
        FrameDiagnostics = config.TryGetProperty("frame_diagnostics", out var diagnostics) && diagnostics.ValueKind == JsonValueKind.True;
        var controls = new Dictionary<string, CameraControlValue>();
        foreach (string key in new[] { "exposure", "white_balance" })
        {
            if (GetNumber(config, key) is not { } value)
                continue;
            if (value != Math.Truncate(value) || value < int.MinValue || value > int.MaxValue)
                throw new InvalidDataException($"측면 카메라 설정 {key}은 정수여야 합니다.");
            controls.Add(key, new CameraControlValue((int)value, 2));
        }
        CameraControls = controls;
        int[] roi = config.GetProperty("roi").EnumerateArray().Select(item => item.GetInt32()).ToArray();
        BaselineY = config.GetProperty("baseline_y").GetInt32();
        if (roi is not [var left, var top, var width, var height] ||
            left < 0 || top < 0 || width < 10 || height < 10 ||
            (long)left + width > Width || (long)top + height > Height ||
            BaselineY - top < 10 || BaselineY > Height)
            throw new InvalidDataException("측면검사 영역과 기준선을 먼저 보정하세요.");
        Roi = new Rect(left, top, width, height);

        var thickness = config.GetProperty("edge_thickness");
        var points = thickness.GetProperty("calibration").EnumerateArray()
            .Select(point => (DecimalValue(point[0]), DecimalValue(point[1])));
        Thickness = new ThicknessVerdict(points, DecimalValue(thickness.GetProperty("lower_limit_mm")),
            DecimalValue(thickness.GetProperty("upper_limit_mm")));

        if (config.TryGetProperty("calib", out var calibration))
        {
            var pairs = calibration.EnumerateArray().Select(item => (X: item[0].GetDouble(), Y: item[1].GetDouble())).ToArray();
            if (pairs.Length > 0)
                _scale = LinearCalibration(pairs);
        }
        _thinLimit = 4.0;
        _normalLimit = 8.0;
        _thickLimit = 10.0;
        if (config.TryGetProperty("classes", out var classes))
        {
            _thinLimit = classes.GetProperty("thin").GetDouble();
            _normalLimit = classes.GetProperty("normal").GetDouble();
            _thickLimit = classes.GetProperty("thick").GetDouble();
        }
        _margin = GetNumber(config, "margin") ?? 0.3;
        MinimumGearHeightPixels = GetNumber(config, "min_gear_height_px") ?? 75;
        if (!(MinimumGearHeightPixels > 0) || MinimumGearHeightPixels >= BaselineY - Roi.Top)
            throw new InvalidDataException("측면 min_gear_height_px는 0보다 크고 검사 영역 높이보다 작아야 합니다.");
        _upperBoundary = GetNumber(config, "upper_boundary_mm") ?? (_normalLimit + _thickLimit) / 2;
        _upperMargin = GetNumber(config, "upper_unsure_width_mm") is double band ? band / 2 : _margin;

        string referencePath = Path.Combine(directory, "gauge_ref.npy");
        if (!File.Exists(referencePath))
            return;
        byte[] referenceBytes = File.ReadAllBytes(referencePath);
        using var referenceStream = new MemoryStream(referenceBytes, writable: false);
        var array = NumpyArray.Read(referenceStream);
        if (!array.Shape.SequenceEqual([Height, Width]))
            return;
        Reference = array.Floats();
        if (config.TryGetProperty("track_belt_reference", out var tracking) && tracking.ValueKind == JsonValueKind.True)
            Contact = BeltContactLine.Create(Reference, Width, Height, Roi, BaselineY);

        string backgroundPath = Path.Combine(directory, "gauge_belt_background.npz");
        if (!File.Exists(backgroundPath))
            return;
        try
        {
            int bottom = Math.Min(Roi.Bottom, BaselineY);
            int[] region = [Roi.Left, Roi.Top, Roi.Right, bottom];
            using var archive = ZipFile.OpenRead(backgroundPath);
            var savedRegion = ReadEntry(archive, "region").Integers();
            string savedHash = ReadEntry(archive, "reference_hash").UnicodeScalar();
            string referenceHash = Convert.ToHexString(SHA256.HashData(referenceBytes));
            if (!savedRegion.SequenceEqual(region.Select(value => (long)value)) ||
                !string.Equals(savedHash, referenceHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("검사 영역 또는 기준 영상이 바뀌었습니다.");
            var low = ReadEntry(archive, "low");
            var high = ReadEntry(archive, "high");
            int[] shape = [bottom - Roi.Top, Roi.Width];
            if (!low.Shape.SequenceEqual(shape) || !high.Shape.SequenceEqual(shape))
                throw new InvalidDataException("벨트 배경 범위가 올바르지 않습니다.");
            var lower = low.Floats();
            var upper = high.Floats();
            for (int i = 0; i < lower.Length; i++)
                if (!float.IsFinite(lower[i]) || !float.IsFinite(upper[i]) || lower[i] > upper[i])
                    throw new InvalidDataException("벨트 배경 범위가 올바르지 않습니다.");
            Background = (lower, upper);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
        {
            BackgroundError = error.Message;
        }
    }

    public static SideCalibration Load(string directory)
    {
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "gauge_config.json")));
        return new SideCalibration(config.RootElement, directory);
    }

    internal bool HasObject(double height) =>
        LegacyHeight(height) is { } mm ? ClassifyLegacy(mm) != "EMPTY" : height >= 15;

    public double? LegacyHeight(double? height) =>
        height is { } px && _scale is { } model ? model.Slope * px + model.Intercept : null;

    public string? ClassifyLegacy(double? height)
    {
        if (height is not { } mm)
            return null;
        double lower = (_thinLimit + _normalLimit) / 2;
        if (mm < _thinLimit - 1.0)
            return "EMPTY";
        if (mm > _thickLimit + 2.0)
            return "OUT";
        if (Math.Abs(mm - lower) < _margin || Math.Abs(mm - _upperBoundary) < _upperMargin)
            return "UNSURE";
        return mm < lower ? "THIN" : mm < _upperBoundary ? "NORMAL" : "THICK";
    }

    private static (double Slope, double Intercept) LinearCalibration((double X, double Y)[] points)
    {
        if (points.Length == 1 || points.Max(point => point.X) - points.Min(point => point.X) < 1)
            return (points.Average(point => point.Y / point.X), 0);
        double x = points.Average(point => point.X);
        double y = points.Average(point => point.Y);
        double slope = points.Sum(point => (point.X - x) * (point.Y - y)) /
            points.Sum(point => (point.X - x) * (point.X - x));
        return (slope, y - slope * x);
    }

    private static int GetInt(JsonElement config, string key, int fallback) =>
        config.TryGetProperty(key, out var value) ? value.GetInt32() : fallback;

    private static double? GetNumber(JsonElement config, string key) =>
        config.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetDouble() : null;

    private static string? GetString(JsonElement config, string key) =>
        config.TryGetProperty(key, out var value) ? value.GetString() : null;

    private static decimal DecimalValue(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? decimal.Parse(value.GetString()!, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture)
        : value.GetDecimal();

    private static NumpyArray ReadEntry(ZipArchive archive, string name)
    {
        using var stream = (archive.GetEntry(name + ".npy") ?? throw new InvalidDataException($"배경 데이터 누락: {name}")).Open();
        return NumpyArray.Read(stream);
    }
}

internal sealed class NumpyArray(string type, int[] shape, byte[] data)
{
    private static readonly Regex Header = new(
        @"'descr'\s*:\s*'(?<type>[^']+)'\s*,\s*'fortran_order'\s*:\s*False\s*,\s*'shape'\s*:\s*\((?<shape>[0-9,\s]*)\)",
        RegexOptions.CultureInvariant);

    public int[] Shape { get; } = shape;

    public static NumpyArray Read(Stream source)
    {
        using var reader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
        if (!reader.ReadBytes(6).AsSpan().SequenceEqual(new byte[] { 0x93, 0x4e, 0x55, 0x4d, 0x50, 0x59 }))
            throw new InvalidDataException("NumPy 보정 파일 형식이 잘못됐습니다.");
        int version = reader.ReadByte();
        reader.ReadByte();
        int headerLength = version switch
        {
            1 => reader.ReadUInt16(),
            2 or 3 => reader.ReadInt32(),
            _ => throw new InvalidDataException("지원하지 않는 NumPy 보정 파일 버전입니다.")
        };
        if (headerLength is < 1 or > 10000)
            throw new InvalidDataException("NumPy 보정 파일 헤더가 잘못됐습니다.");
        var match = Header.Match(Encoding.UTF8.GetString(reader.ReadBytes(headerLength)));
        if (!match.Success)
            throw new InvalidDataException("NumPy 보정 파일의 배열 형식을 확인하세요.");
        string type = match.Groups["type"].Value;
        int[] shape = match.Groups["shape"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(int.Parse).ToArray();
        int size = type switch
        {
            "<f4" or "<i4" => 4,
            "<f8" or "<i8" => 8,
            "|u1" => 1,
            "<U64" => 256,
            _ => throw new InvalidDataException($"지원하지 않는 NumPy 배열 형식: {type}")
        };
        long length = shape.Aggregate((long)size, (total, next) => checked(total * next));
        if (length > 128L * 1024 * 1024)
            throw new InvalidDataException("NumPy 보정 배열이 너무 큽니다.");
        byte[] data = reader.ReadBytes((int)length);
        if (data.Length != length || source.ReadByte() != -1)
            throw new InvalidDataException("NumPy 보정 배열 길이가 일치하지 않습니다.");
        return new NumpyArray(type, shape, data);
    }

    public float[] Floats() => type switch
    {
        "<f4" => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(data).ToArray(),
        "<f8" => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, double>(data).ToArray().Select(value => (float)value).ToArray(),
        "|u1" => data.Select(value => (float)value).ToArray(),
        _ => throw new InvalidDataException("NumPy 배열에 영상 값이 없습니다.")
    };

    public long[] Integers() => type switch
    {
        "<i8" => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(data).ToArray(),
        "<i4" => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(data).ToArray().Select(value => (long)value).ToArray(),
        _ => throw new InvalidDataException("NumPy 배열에 영역 값이 없습니다.")
    };

    public string UnicodeScalar() => type == "<U64" && Shape.Length == 0
        ? Encoding.UTF32.GetString(data).TrimEnd('\0')
        : throw new InvalidDataException("NumPy 배열에 기준 영상 해시가 없습니다.");
}
