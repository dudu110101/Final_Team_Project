using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

internal static class InspectionJson
{
    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };

    internal static JsonObject Load(string path) =>
        JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidDataException($"JSON 설정 형식을 확인하세요: {path}");

    internal static void Save(string path, object value)
    {
        string temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(value, Indented) + "\n");
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal static DateTimeOffset Now() => DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9));
}

[SupportedOSPlatform("windows")]
internal sealed class UpperCameraSettings
{
    private readonly string _directory;
    private string ConfigPath => Path.Combine(_directory, "pc_camera.json");
    private JsonObject _config;
    internal UpperCameraSettings(string directory)
    {
        _directory = directory;
        _config = LoadConfig(ConfigPath);
    }

    internal string ReferencePath => Path.GetFullPath(GetString(_config, "color_reference") ?? "color_reference.png", _directory);
    internal string HolePath => Path.Combine(_directory, "gear_hole_calibration.json");
    internal string? SavedInterface => GetString(_config, "camera_usb_interface");
    private static string? SavedId(JsonObject config) => GetString(config, "device_id") ?? GetString(config["camera_controls"], "device_id");
    internal string? Backend => GetString(_config, "backend");
    internal JsonNode? RoiSettings => _config["inspection_roi"]?.DeepClone();

    internal Rect? RoiFor(Mat frame)
    {
        if (_config["inspection_roi"] is not JsonObject roi || roi["width"]?.GetValue<int>() != frame.Width ||
            roi["height"]?.GetValue<int>() != frame.Height)
            return null;
        return ReadRoi(roi["rect"], frame.Width, frame.Height);
    }

    internal IReadOnlyList<CameraDevice> Devices() => DirectShowCameras.List().Where(device => !IsSide(device)).ToArray();

    internal CameraDevice Resolve(string? requestId)
    {
        var devices = DirectShowCameras.List();
        var device = requestId is null ? CameraSelection.SelectUpper(devices, SavedId(_config), SavedInterface) :
            devices.FirstOrDefault(item => string.Equals(item.Id, requestId, StringComparison.OrdinalIgnoreCase)) ??
            throw new IOException("선택한 카메라가 연결되어 있는지 확인하고 목록을 새로고침하세요.");
        if (IsSide(device))
            throw new IOException("측면 높이 검사에 지정된 카메라입니다. 상단 카메라를 선택하세요.");
        return device;
    }

    private bool IsSide(CameraDevice device)
    {
        string side = Path.Combine(_directory, "Side");
        JsonObject? selected = OptionalConfig(Path.Combine(side, "camera_selection.json"));
        SavedSideCamera? saved = GetString(selected, "device_id") is { Length: > 0 } id
            ? new SavedSideCamera(id, GetString(selected, "camera_name"), GetString(selected, "usb_interface"),
                selected?["automatic"]?.GetValue<bool>() ?? false) : null;
        JsonObject? config = OptionalConfig(Path.Combine(side, "gauge_config.json"));
        return CameraSelection.IsReservedForSide(device, saved, GetString(config, "camera_device_id"), GetString(config, "camera_name"));
    }

    internal (JsonObject Profile, bool Same, bool Transferred) ForDevice(CameraDevice device, bool automatic)
    {
        bool same = string.Equals(SavedId(_config), device.Id, StringComparison.OrdinalIgnoreCase);
        var config = (JsonObject)_config.DeepClone();
        bool transfer = false;
        string? deviceInterface = CameraSelection.UsbInterface(device.Id);
        if (deviceInterface?.StartsWith("vid_32e6&pid_9251", StringComparison.Ordinal) is true &&
            (SavedInterface is null || SavedInterface == deviceInterface))
        {
            var donor = Controls(_config).Count > 0 &&
                CameraSelection.UsbInterface(GetString(_config["camera_controls"], "device_id")) == deviceInterface ? _config :
                OptionalConfig(Path.Combine(_directory, "..", "\uC124\uC815_\uCC38\uACE0", "pc_camera.json"));
            if (donor is not null && donor["camera_controls"] is JsonObject driver && Controls(donor).Count > 0 &&
                CameraSelection.UsbInterface(GetString(driver, "device_id")) == deviceInterface)
            {
                config["camera_controls"] = driver.DeepClone();
                config["camera_controls"]!["device_id"] = device.Id;
                config["camera_usb_interface"] = deviceInterface;
                config.Remove("focus_controls");
                config["inspection_roi"] = (_config["inspection_roi"] ?? donor["inspection_roi"])?.DeepClone();
                transfer = !same || Controls(_config).Count == 0;
            }
        }
        if (!same && !transfer)
        {
            config.Remove("camera_controls");
            config.Remove("camera_usb_interface");
            config.Remove("focus_controls");
            config.Remove("inspection_roi");
        }
        config["device_id"] = device.Id;
        config["camera"] = device.Index.ToString(CultureInfo.InvariantCulture);
        config["backend"] = automatic ? Backend ?? "dshow" : "dshow";
        config["schema"] = 2;
        if (!automatic)
            config["configured_at"] = InspectionJson.Now();
        return (config, same, transfer);
    }

    internal void Apply(JsonObject profile, bool save)
    {
        if (save)
            InspectionJson.Save(ConfigPath, profile);
        _config = profile;
    }

    internal JsonObject SaveRoi(Mat frame, JsonNode? rect)
    {
        _ = ReadRoi(rect, frame.Width, frame.Height);
        var config = (JsonObject)_config.DeepClone();
        config["width"] = frame.Width;
        config["height"] = frame.Height;
        config["inspection_roi"] = rect is null ? null :
            new JsonObject { ["width"] = frame.Width, ["height"] = frame.Height, ["rect"] = rect.DeepClone() };
        Apply(config, save: true);
        return config;
    }

    internal UpperColorInspection SaveColorReference(CameraDevice device, Mat frame, IReadOnlyDictionary<string, CameraControlValue> controls)
    {
        var roi = RoiFor(frame);
        var (gear, _) = UpperGearGeometry.Measure(frame, roi);
        if (gear is not { Teeth.Count: 12, Holes.Count: 1 })
            throw new IOException("검사 영역 안에 깨끗한 12톱니·4mm 기준품을 놓으세요.");
        var config = (JsonObject)_config.DeepClone();
        config["width"] = frame.Width;
        config["height"] = frame.Height;
        config["configured_at"] = InspectionJson.Now();
        config["camera_controls"] = JsonSerializer.SerializeToNode(new { device_id = device.Id, values = controls }, InspectionJson.Options);
        config["color_reference"] = Path.GetRelativePath(_directory, ReferencePath);
        config.Remove("focus_controls");

        string path = ReferencePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string staging = path + $".{Guid.NewGuid():N}.png";
        byte[]? previous = File.Exists(path) ? File.ReadAllBytes(path) : null;
        try
        {
            using var canvas = roi is null ? null : new Mat(frame.Size(), frame.Type(), Scalar.Black);
            if (canvas is not null && roi is { } section)
            {
                using var source = new Mat(frame, section);
                using var target = new Mat(canvas, section);
                source.CopyTo(target);
            }
            Cv2.ImEncode(".png", canvas ?? frame, out byte[] bytes);
            File.WriteAllBytes(staging, bytes);
            _ = new UpperColorInspection(staging);
            File.Move(staging, path, overwrite: true);
            try
            {
                var reader = new UpperColorInspection(path);
                Apply(config, save: true);
                return reader;
            }
            catch
            {
                if (previous is null)
                    File.Delete(path);
                else
                {
                    File.WriteAllBytes(staging, previous);
                    File.Move(staging, path, overwrite: true);
                }
                throw;
            }
        }
        finally { File.Delete(staging); }
    }

    internal JsonObject Context(CameraDevice device, VideoCapture camera, Mat image)
    {
        string backend = camera.GetBackendName().ToLowerInvariant();
        var setup = new JsonObject
        {
            ["camera"] = device.Index.ToString(CultureInfo.InvariantCulture), ["backend"] = backend,
            ["sensor_mode"] = 1, ["width"] = image.Width, ["height"] = image.Height
        };
        var context = new JsonObject
        {
            ["source"] = $"USB camera {device.Index} / {backend}", ["setup"] = setup,
            ["scaler_crop"] = null, ["device_id"] = device.Id
        };
        double focus = camera.Get(VideoCaptureProperties.Focus);
        double mode = camera.Get(VideoCaptureProperties.AutoFocus);
        if (SavedInterface is { } usb && CameraSelection.UsbInterface(device.Id) == usb)
        {
            context["camera_usb_interface"] = usb;
            if (mode == 2)
                mode = 0;
            if (Controls(_config).TryGetValue("focus", out var saved) && saved.Mode == 2)
            {
                if (focus <= 0)
                    focus = saved.Value;
                if (mode is not (0 or 1))
                    mode = 0;
            }
        }
        if (double.IsFinite(focus) && focus >= 0 && mode is 0 or 1)
            context["usb_focus"] = new JsonObject { ["focus"] = focus, ["autofocus"] = (int)mode };
        return context;
    }

    internal static VideoCapture Open(CameraDevice device, JsonObject profile, bool requireSize)
    {
        int width = profile["width"]!.GetValue<int>();
        int height = profile["height"]!.GetValue<int>();
        double fps = profile["fps"]!.GetValue<double>();
        string backend = GetString(profile, "backend")!;
        VideoCaptureAPIs[] backends = backend switch
        {
            "dshow" => [VideoCaptureAPIs.DSHOW], "msmf" => [VideoCaptureAPIs.MSMF],
            _ => [VideoCaptureAPIs.DSHOW, VideoCaptureAPIs.MSMF]
        };
        foreach (var api in backends)
        {
            var cap = new VideoCapture(device.Index, api);
            try
            {
                if (!cap.IsOpened())
                {
                    cap.Dispose();
                    continue;
                }
                cap.Set(VideoCaptureProperties.FourCC, VideoWriter.FourCC('M', 'J', 'P', 'G'));
                cap.Set(VideoCaptureProperties.FrameWidth, width);
                cap.Set(VideoCaptureProperties.FrameHeight, height);
                cap.Set(VideoCaptureProperties.Fps, fps);
                cap.Set(VideoCaptureProperties.BufferSize, 1);
                using var frame = new Mat();
                if (!ReadFirst(cap, frame))
                {
                    cap.Dispose();
                    continue;
                }
                CheckSize();
                var controls = Controls(profile);
                if (api == VideoCaptureAPIs.DSHOW && controls.Count > 0)
                {
                    bool portable = GetString(profile, "camera_usb_interface") is not null;
                    try { DirectShowCameras.Restore(device, controls); }
                    catch (Exception error) when (!portable && error is IOException or COMException)
                    {
                        Console.Error.WriteLine(error.Message);
                    }
                    if (!ReadFirst(cap, frame))
                        throw new IOException("상단 카메라 수동 설정 적용 뒤 영상을 받지 못했습니다.");
                    CheckSize();
                }
                else if (profile["focus_controls"] is JsonObject legacy)
                {
                    var auto = legacy["autofocus"]!.GetValue<double>();
                    cap.Set(VideoCaptureProperties.AutoFocus, auto);
                    if (auto == 0)
                        cap.Set(VideoCaptureProperties.Focus, legacy["focus"]!.GetValue<double>());
                }
                return cap;

                void CheckSize()
                {
                    if (requireSize && (frame.Width != width || frame.Height != height))
                        throw new IOException($"상단 영상 해상도 {frame.Width}×{frame.Height} · 저장된 검사 해상도 {width}×{height} 필요");
                }
            }
            catch
            {
                cap.Dispose();
                throw;
            }
        }
        throw new IOException($"상단 카메라에서 영상을 받을 수 없습니다. ({device.Name})");
    }

    private static bool ReadFirst(VideoCapture cap, Mat frame)
    {
        long deadline = Stopwatch.GetTimestamp();
        do
        {
            if (cap.Read(frame) && !frame.Empty())
                return true;
            Thread.Sleep(50);
        } while (Stopwatch.GetElapsedTime(deadline) < TimeSpan.FromSeconds(0.5));
        return false;
    }

    private static Rect? ReadRoi(JsonNode? node, int width, int height)
    {
        if (node is null)
            return null;
        if (node is not JsonArray { Count: 4 } coordinates || coordinates.Any(value => value is not JsonValue number || !number.TryGetValue<int>(out _)))
            throw new InvalidDataException("검사 영역 좌표를 확인하세요.");
        var points = coordinates.Select(value => value!.GetValue<int>()).ToArray();
        var rect = new Rect(points[0], points[1], points[2], points[3]);
        if (rect.X < 0 || rect.Y < 0 || Math.Min(rect.Width, rect.Height) < 64 ||
            (long)rect.X + rect.Width > width || (long)rect.Y + rect.Height > height)
            throw new InvalidDataException("검사 영역은 영상 안에 있어야 하며 최소 64×64픽셀입니다.");
        return rect;
    }

    private static JsonObject LoadConfig(string path)
    {
        var config = InspectionJson.Load(path);
        if (config["schema"]?.GetValue<int>() is not (1 or 2) ||
            GetString(config, "backend") is not ("dshow" or "msmf" or "auto") ||
            !int.TryParse(GetString(config, "camera"), out int index) || index is < 0 or > 9 ||
            config["width"]?.GetValue<int>() is not (>= 64 and <= 8192) ||
            config["height"]?.GetValue<int>() is not (>= 64 and <= 8192) ||
            config["fps"]?.GetValue<double>() is not (>= 0.5 and <= 120))
            throw new InvalidDataException("pc_camera.json의 카메라 설정을 확인하세요.");
        if (config["inspection_roi"] is JsonObject roi)
            _ = ReadRoi(roi["rect"], roi["width"]!.GetValue<int>(), roi["height"]!.GetValue<int>());
        if (!config.ContainsKey("camera_usb_interface") && GetString(config, "backend") == "dshow" &&
            CameraSelection.UsbInterface(GetString(config["camera_controls"], "device_id")) is { } detected &&
            detected.StartsWith("vid_32e6&pid_9251", StringComparison.Ordinal) && Controls(config).Count > 0)
            config["camera_usb_interface"] = detected;
        if (GetString(config, "camera_usb_interface") is { } usb &&
            (GetString(config, "backend") != "dshow" || usb != CameraSelection.UsbInterface(GetString(config["camera_controls"], "device_id")) ||
                Controls(config).Count == 0))
            throw new InvalidDataException("상단 USB 모델과 저장된 수동 설정을 확인하세요.");
        return config;
    }

    private static IReadOnlyDictionary<string, CameraControlValue> Controls(JsonObject profile) =>
        profile["camera_controls"]?["values"]?.Deserialize<Dictionary<string, CameraControlValue>>(InspectionJson.Options) ??
        new Dictionary<string, CameraControlValue>();

    private static JsonObject? OptionalConfig(string path)
    {
        try { return File.Exists(path) ? InspectionJson.Load(path) : null; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static string? GetString(JsonNode? node, string key) => node?[key] is JsonValue text && text.TryGetValue<string>(out var value) ? value : null;
}
