using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

[SupportedOSPlatform("windows")]
internal sealed class SideCameraWorker
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1.5);
    private readonly string _sideDirectory;
    private readonly string _selectionFile;
    private readonly string _configFile;
    private readonly SideCalibration _calibration;
    private readonly string? _upperInterface;
    private readonly Channel<CameraCommand> _commands = Channel.CreateUnbounded<CameraCommand>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    private SavedSideCamera? _saved;
    private SideControlProfile? _profile;
    private SideControlProfile? _highRateProfile;
    private string? _activeId;
    private double _lastFrameAt = double.NegativeInfinity;
    private string? ActiveDeviceId =>
        Monotonic() - _lastFrameAt < 2.0 ? _activeId : null;
    private bool _ready;
    private string? _status;

    internal SideCameraWorker(string inspectionDirectory)
    {
        _sideDirectory = Path.Combine(inspectionDirectory, "Side");
        _selectionFile = Path.Combine(_sideDirectory, "camera_selection.json");
        _configFile = Path.Combine(_sideDirectory, "gauge_config.json");
        _calibration = SideCalibration.Load(_sideDirectory);
        _profile = SideControlProfile.Load(_configFile);
        try { _highRateProfile = SideControlProfile.Load(_configFile, SideControlProfile.HighRateKey); }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            Console.Error.WriteLine($"측면 30 FPS 설정 사용 불가: {error.Message}");
        }
        if (_calibration.BackgroundError is { } backgroundError)
            Console.Error.WriteLine($"측면 벨트 배경 데이터 사용 불가: {backgroundError}");
        _saved = LoadSelection(_selectionFile);
        _upperInterface = ReadUpperInterface(Path.Combine(inspectionDirectory, "pc_camera.json"));
    }

    internal async Task RunAsync()
    {
        using var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                while (await Console.In.ReadLineAsync() is { } line)
                {
                    CameraCommand? command;
                    try { command = JsonSerializer.Deserialize<CameraCommand>(line, Json); }
                    catch (JsonException) { continue; }
                    if (command is { RequestId.Length: > 0 })
                        await _commands.Writer.WriteAsync(command);
                }
            }
            finally
            {
                _commands.Writer.TryComplete();
                stop.Cancel();
            }
        });
        CancellationToken token = stop.Token;
        var logs = new SideLogs(_sideDirectory, _calibration);
        CameraCommand? pending = null;
        string? interruptedHighRateDevice = null;
        string? lastLoggedError = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                pending ??= TakeSelection();
                var request = pending;
                pending = null;
                CameraDevice? device = null;
                bool highRate = false;
                try
                {
                    if (request?.ExpiresMs is long startExpiry && NowMilliseconds() > startExpiry)
                        throw new IOException("측면 카메라 연결 확인 시간이 지났습니다. 다시 선택하세요.");
                    device = ResolveDevice(request);
                    bool tryHighRate = _calibration is { Width: 1280, Height: 720 } &&
                        _highRateProfile?.Matches(device) == true &&
                        (request is not null || !StringComparer.OrdinalIgnoreCase.Equals(interruptedHighRateDevice, device.Id));
                    var connection = SideFrameRate.Open(tryHighRate,
                        high => OpenCamera(device, high, token, logs), camera => ProbeFrameRate(camera, token), logs.RecordCameraMode);
                    using var camera = connection.Camera;
                    highRate = connection.HighRate;
                    // 최종 모드가 정해진 뒤 한 번만, 밝기가 자리잡을 때까지 첫 프레임을 버립니다.
                    WaitForStableBrightness(camera, token, logs, highRate);
                    token.ThrowIfCancellationRequested();
                    if (request?.ExpiresMs is long endExpiry && NowMilliseconds() > endExpiry)
                        throw new IOException("측면 카메라 연결 확인 시간이 지났습니다. 다시 선택하세요.");
                    if (request is not null || _saved is null)
                    {
                        var saved = new SavedSideCamera(device.Id, device.Name, CameraSelection.UsbInterface(device.Id),
                            string.IsNullOrEmpty(request?.DeviceId));
                        try { SaveSelection(saved); }
                        catch (Exception error) when (request is null && (error is IOException or UnauthorizedAccessException))
                        {
                            Console.Error.WriteLine($"측면 장치 선택은 이번 실행에만 적용됩니다: {error.Message}");
                        }
                        _saved = saved;
                    }

                    _activeId = device.Id;
                    _lastFrameAt = Monotonic();
                    if (request is not null)
                        Reply(request, true, $"{device.Name}을(를) 측면 카메라로 지정했습니다.", device.Id);
                    lastLoggedError = null;
                    pending = Stream(camera, device, logs, highRate, token);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException
                                              or OpenCVException or COMException)
                {
                    if (highRate && device is not null && error is SideStreamReadException)
                    {
                        interruptedHighRateDevice = device.Id;
                        logs.RecordCameraMode(new(SideFrameRate.Target, "stream_interrupted", Detail: error.Message));
                    }
                    SetStatus(false, error.Message);
                    // 연결 실패·끊김 원인을 파일에 남깁니다. 같은 오류가 반복되면 한 번만 기록합니다.
                    if (error.Message != lastLoggedError)
                    {
                        lastLoggedError = error.Message;
                        logs.RecordCameraMode(new(null, "camera_error", Detail: error.Message));
                    }
                    bool openFailed = error is SideDeviceOpenException;
                    if (request is not null && _activeId is null)
                        Reply(request, false, error.Message, openFailed: openFailed);
                    else if (request is null && openFailed && device is not null && IsCalibratedSideDevice(device))
                        Send(new { type = "camera_open_failed", device_id = device.Id });
                }
                finally
                {
                    _activeId = null;
                    _lastFrameAt = double.NegativeInfinity;
                    logs.ResetPass();
                }
                if (pending is not null)
                {
                    SetStatus(false, "측면 카메라 전환 중");
                    continue;
                }
                using var retry = CancellationTokenSource.CreateLinkedTokenSource(token);
                retry.CancelAfter(RetryDelay);
                try { await _commands.Reader.WaitToReadAsync(retry.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && retry.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private bool IsCalibratedSideDevice(CameraDevice device) =>
        (_profile?.UsbInterface is { } known &&
            StringComparer.OrdinalIgnoreCase.Equals(known, CameraSelection.UsbInterface(device.Id))) ||
        (_calibration.CameraName is { } name &&
            (StringComparer.OrdinalIgnoreCase.Equals(name, device.Name) ||
             StringComparer.OrdinalIgnoreCase.Equals(name, device.BusName)));

    private sealed class SideDeviceOpenException(string message, Exception inner) : IOException(message, inner);
    private sealed class SideStreamReadException(string message) : IOException(message);

    private CameraDevice ResolveDevice(CameraCommand? request)
    {
        try
        {
            return CameraSelection.SelectSide(DirectShowCameras.List(), request is null ? _saved : null,
                _calibration.CameraDeviceId, _calibration.CameraName, request?.DeviceId, request?.UpperId, _upperInterface);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or COMException)
        {
            throw new IOException($"측면 카메라 장치 확인 실패 · {error.Message}", error);
        }
    }

    private VideoCapture OpenCamera(CameraDevice device, bool highRate, CancellationToken token, SideLogs logs)
    {
        token.ThrowIfCancellationRequested();
        var camera = new VideoCapture();
        string stage = "장치 열기";
        try
        {
            if (!camera.Open(device.Index, VideoCaptureAPIs.DSHOW))
                throw new IOException("Windows에서 장치를 열지 못했습니다.");
            stage = "영상 형식 설정";
            int mjpg = VideoWriter.FourCC('M', 'J', 'P', 'G');
            if (highRate)
            {
                if (!camera.Set(VideoCaptureProperties.Fps, SideFrameRate.Target))
                    throw new IOException("30 FPS 요청을 적용할 수 없습니다.");
            }
            else
            {
                camera.Set(VideoCaptureProperties.FourCC, mjpg);
            }
            camera.Set(VideoCaptureProperties.FrameWidth, _calibration.Width);
            camera.Set(VideoCaptureProperties.FrameHeight, _calibration.Height);
            if (highRate && (!camera.Set(VideoCaptureProperties.FourCC, mjpg) || (int)camera.Get(VideoCaptureProperties.FourCC) != mjpg))
                throw new IOException("MJPG 영상 형식을 확인할 수 없습니다.");
            stage = "첫 영상 수신";
            int attempts = highRate ? 2 : 5;
            CheckFrames(camera, token, attempts);
            var profile = highRate ? _highRateProfile : _profile;
            var settings = profile?.ForDevice(device, _calibration.CameraControls) ?? _calibration.CameraControls;
            if (settings.Count > 0)
            {
                stage = "영상 설정 적용";
                var skipped = DirectShowCameras.Restore(device, settings, SideCameraStartup.Essential);
                if (skipped.Count > 0)
                    logs.RecordCameraMode(new(highRate ? SideFrameRate.Target : null, "optional_controls_skipped",
                        Detail: string.Join(",", skipped)));
                stage = "영상 설정 적용 후 수신";
                CheckFrames(camera, token, attempts);
            }
            return camera;
        }
        catch (Exception error) when (error is IOException or OpenCVException or COMException or InvalidOperationException)
        {
            camera.Dispose();
            string message = $"측면 카메라 {stage} 실패 ({device.Name}) · {error.Message}";
            if (highRate)
                throw new SideFrameRateModeException(message, error);
            if (stage == "장치 열기")
                throw new SideDeviceOpenException(message, error);
            throw new IOException(message, error);
        }
        catch
        {
            camera.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 수동값을 넣은 직후에는 이전(자동 노출) 밝기의 프레임이 몇 장 남아 있으므로,
    /// 평균 밝기가 연속으로 비슷해질 때까지 버립니다. 시간이 넘어도 연결은 유지합니다.
    /// </summary>
    private void WaitForStableBrightness(VideoCapture camera, CancellationToken token, SideLogs logs, bool highRate)
    {
        var settle = new SideBrightnessSettle();
        using var frame = new Mat();
        using var small = new Mat();
        long started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < SideCameraStartup.SettleLimit)
        {
            token.ThrowIfCancellationRequested();
            if (!camera.Read(frame) || frame.Empty())
            {
                token.WaitHandle.WaitOne(30);
                continue;
            }
            Cv2.Resize(frame, small, new Size(160, 90), interpolation: InterpolationFlags.Area);
            Scalar mean = Cv2.Mean(small);
            double brightness = small.Channels() >= 3 ? (mean.Val0 + mean.Val1 + mean.Val2) / 3 : mean.Val0;
            if (settle.Add(brightness))
            {
                logs.RecordCameraMode(new(highRate ? SideFrameRate.Target : null, "brightness_settled",
                    Detail: FormattableString.Invariant($"frames={settle.Frames} mean={settle.LastMean:F1} ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}")));
                return;
            }
        }
        logs.RecordCameraMode(new(highRate ? SideFrameRate.Target : null, "brightness_settle_timeout",
            Detail: FormattableString.Invariant($"frames={settle.Frames} mean={settle.LastMean:F1}")));
    }

    private double ProbeFrameRate(VideoCapture camera, CancellationToken token)
    {
        const int intervals = 10;
        using var frame = new Mat();
        long first = 0;
        long last = 0;
        try
        {
            for (int i = 0; i <= intervals; i++)
            {
                token.ThrowIfCancellationRequested();
                if (!camera.Read(frame) || frame.Empty())
                    throw new IOException("30 FPS 확인 중 측면 프레임을 받지 못했습니다.");
                last = Stopwatch.GetTimestamp();
                if (i == 0)
                    first = last;
                CheckSize(frame);
                if (Cv2.Norm(frame, NormTypes.L1) <= 0)
                    throw new IOException("30 FPS 확인 중 빈 영상이 들어왔습니다.");
            }
        }
        catch (Exception error) when (error is IOException or OpenCVException or COMException or InvalidOperationException)
        {
            throw new SideFrameRateModeException(error.Message, error);
        }
        double elapsed = Stopwatch.GetElapsedTime(first, last).TotalSeconds;
        return elapsed > 0 ? intervals / elapsed : 0;
    }

    private void CheckFrames(VideoCapture camera, CancellationToken token, int attempts = 5)
    {
        using var frame = new Mat();
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (camera.Read(frame) && !frame.Empty() && Cv2.Norm(frame, NormTypes.L1) > 0)
            {
                CheckSize(frame);
                return;
            }
            token.WaitHandle.WaitOne(50);
        }
        throw new IOException("측면 카메라에서 영상을 받을 수 없습니다.");
    }

    private CameraCommand? Stream(VideoCapture camera, CameraDevice device, SideLogs logs, bool highRate, CancellationToken token)
    {
        var inspection = new SideInspection(_calibration);
        double previewAt = double.NegativeInfinity;
        int bad = 0;
        using var frame = new Mat();
        using var gray = new Mat();
        while (!token.IsCancellationRequested)
        {
            if (TakeSelection(camera, device, RestartInspection, token, highRate) is { } selection)
                return selection;
            bool received = camera.Read(frame) && !frame.Empty();
            if (received)
                Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
            if (!received || Cv2.CountNonZero(gray) == 0)
            {
                if (++bad >= 5)
                    throw new SideStreamReadException("측면 카메라에서 영상을 받을 수 없습니다.");
                token.WaitHandle.WaitOne(50);
                continue;
            }
            bad = 0;
            CheckSize(gray);
            double now = Monotonic();
            _lastFrameAt = now;
            var result = inspection.Inspect(gray, now);
            if (result.CompletedPass is { } completed)
                logs.Publish(completed);
            logs.Observe(frame, result, now);
            if (now - previewAt < 0.10)
                continue;
            byte[] jpeg = Preview(frame, result.Edges);
            SetStatus(true, "측면 카메라 연결 정상");
            Send(new { type = "preview", jpeg = Convert.ToBase64String(jpeg), observed_mono = now, active_since_mono = result.ActiveSince });
            previewAt = now;
        }
        return null;

        void RestartInspection()
        {
            inspection = new SideInspection(_calibration);
            logs.ResetPass();
            previewAt = double.NegativeInfinity;
            SetStatus(false, "측면 카메라 영상 설정 적용 중");
        }
    }

    private byte[] Preview(Mat frame, SideEdgePair? pair)
    {
        using var annotated = frame.Clone();
        var roi = _calibration.Roi;
        Cv2.Rectangle(annotated, roi.TopLeft, roi.BottomRight, new Scalar(255, 120, 0), 2);
        if (pair is not null)
        {
            Cv2.Polylines(annotated, [pair.Edges.Select(edge => new Point(edge.Column, edge.Top))], false, new Scalar(0, 255, 0), 2);
            Cv2.Polylines(annotated, [pair.Edges.Select(edge => new Point(edge.Column, edge.Bottom))], false, new Scalar(255, 255, 0), 2);
        }
        Cv2.ImEncode(".jpg", annotated, out byte[] bytes, new ImageEncodingParam(ImwriteFlags.JpegQuality, 75));
        return bytes;
    }

    private CameraCommand? TakeSelection(VideoCapture? camera = null, CameraDevice? active = null,
        Action? restartInspection = null, CancellationToken token = default, bool highRate = false)
    {
        while (_commands.Reader.TryRead(out var command))
        {
            if (command.Action == "select")
            {
                if (string.IsNullOrWhiteSpace(command.DeviceId))
                {
                    Reply(command, false, "목록에서 측면 카메라를 선택하세요.");
                    continue;
                }
                if (command.ExpiresMs is long expiry && NowMilliseconds() > expiry)
                {
                    Reply(command, false, "측면 카메라 연결 확인 시간이 지났습니다. 다시 선택하세요.");
                    continue;
                }
                if (active is not null && ActiveDeviceId is { } current &&
                    StringComparer.OrdinalIgnoreCase.Equals(current, command.DeviceId) &&
                    !CameraSelection.IsReservedForUpper(active, command.UpperId, _upperInterface))
                {
                    Reply(command, true, "이미 사용 중인 측면 카메라입니다.", current, alreadyActive: true);
                    continue;
                }
                if (active is not null)
                {
                    try { _ = ResolveDevice(command); }
                    catch (IOException error)
                    {
                        Reply(command, false, error.Message);
                        continue;
                    }
                }
                return command;
            }
            if (command.Action is "read_controls" or "save_controls")
            {
                HandleControls(command, camera, active, restartInspection, token, highRate);
                continue;
            }
            if (command.Action != "list")
                continue;
            try
            {
                var devices = DirectShowCameras.List().Select(device => new
                {
                    index = device.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    device.Id, device.Name, device.BusName,
                    upper = CameraSelection.IsReservedForUpper(device, command.UpperId, _upperInterface)
                }).ToArray();
                string? current = ActiveDeviceId;
                Send(new
                {
                    type = "camera_reply", command.RequestId, ready = true, devices,
                    device_id = current ?? _saved?.DeviceId, active_device_id = current
                });
            }
            catch (Exception error) when (error is COMException or IOException)
            {
                Reply(command, false, error.Message);
            }
        }
        return null;
    }

    private void HandleControls(CameraCommand command, VideoCapture? camera, CameraDevice? device,
        Action? restartInspection, CancellationToken token, bool highRate)
    {
        try
        {
            if (command.ExpiresMs is long expiry && NowMilliseconds() > expiry)
                throw new IOException("측면 영상 설정 요청 시간이 지났습니다. 다시 시도하세요.");
            if (camera is null || device is null)
                throw new IOException("측면 카메라를 연결한 뒤 영상 설정을 확인하세요.");
            var current = DirectShowCameras.ReadSettings(device);
            if (current.Count == 0)
                throw new IOException("측면 카메라 드라이버에서 영상 설정을 읽을 수 없습니다.");
            if (command.Action == "read_controls")
            {
                Reply(command, true, "현재 영상 설정을 불러왔습니다.", device.Id, current);
                return;
            }
            if (!StringComparer.OrdinalIgnoreCase.Equals(device.Id, command.DeviceId))
                throw new IOException("측면 카메라가 바뀌었습니다. 영상 설정을 다시 불러오세요.");
            if (command.Controls is not { Count: > 0 } requested ||
                requested.Count != current.Count ||
                current.Any(item => !requested.TryGetValue(item.Name, out var value) || value is null || !item.Accepts(value)))
                throw new IOException("측면 영상 설정값과 드라이버 지원 범위를 확인하세요.");

            var before = current.ToDictionary(item => item.Name, item => new CameraControlValue(item.Value, item.Mode));
            var changes = requested.Where(entry => Differs(before[entry.Key], entry.Value))
                .ToDictionary(entry => entry.Key, entry => entry.Value);
            var applied = current;
            try
            {
                if (changes.Count > 0)
                {
                    restartInspection!();
                    DirectShowCameras.Restore(device, changes);
                    CheckFrames(camera, token);
                }
                applied = DirectShowCameras.ReadSettings(device);
                var actual = applied.ToDictionary(item => item.Name, item => new CameraControlValue(item.Value, item.Mode));
                if (requested.Count != actual.Count || requested.Any(entry =>
                        !actual.TryGetValue(entry.Key, out var observed) || Differs(observed, entry.Value)))
                    throw new IOException("측면 영상 설정의 적용 후 읽은 값이 저장 요청과 다릅니다.");
                if (command.ExpiresMs is long saveExpiry && NowMilliseconds() > saveExpiry)
                    throw new IOException("측면 영상 설정 확인 시간이 지났습니다. 다시 저장하세요.");
                var profile = new SideControlProfile(device.Id, CameraSelection.UsbInterface(device.Id), actual);
                profile.Save(_configFile, highRate ? SideControlProfile.HighRateKey : SideControlProfile.DefaultKey);
                if (highRate)
                    _highRateProfile = profile;
                else
                    _profile = profile;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or
                                          OpenCVException or OperationCanceledException or JsonException or InvalidDataException)
            {
                try
                {
                    if (changes.Count > 0)
                        DirectShowCameras.Restore(device, before);
                }
                catch (Exception rollback) when (rollback is IOException or COMException)
                {
                    throw new CameraSettingsRollbackException("이전 측면 영상 설정 복원에 실패했습니다. 카메라를 다시 연결합니다.", rollback);
                }
                throw;
            }
            Reply(command, true, $"측면 영상 설정 {applied.Count}개 저장 완료", device.Id, applied);
        }
        catch (CameraSettingsRollbackException error)
        {
            Reply(command, false, error.Message);
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or
                                      OpenCVException or JsonException or InvalidDataException)
        {
            Reply(command, false, error.Message);
        }
    }

    private static bool Differs(CameraControlValue actual, CameraControlValue expected) =>
        actual.Mode != expected.Mode || expected.Mode == 2 && actual.Value != expected.Value;

    private sealed class CameraSettingsRollbackException(string message, Exception inner) : IOException(message, inner);

    private void CheckSize(Mat frame)
    {
        if (frame.Width != _calibration.Width || frame.Height != _calibration.Height)
            throw new IOException($"측면 영상 해상도 {frame.Width}×{frame.Height} · 보정 해상도 {_calibration.Width}×{_calibration.Height} 필요");
    }

    private void SetStatus(bool ready, string message)
    {
        if (!ready || _ready != ready || _status != message)
            Send(new { type = "status", ready, message, device_id = ready ? _activeId : null });
        _ready = ready;
        _status = message;
    }

    private void Reply(CameraCommand command, bool ready, string message, string? id = null,
        IReadOnlyList<CameraControlSetting>? controls = null, bool alreadyActive = false, bool openFailed = false) =>
        Send(new
        {
            type = "camera_reply", command.RequestId, ready, message, device_id = id, controls,
            active_device_id = ActiveDeviceId, already_active = alreadyActive, open_failed = openFailed
        });

    internal static void Send<T>(T message)
    {
        Console.WriteLine(JsonSerializer.Serialize(message, Json));
        Console.Out.Flush();
    }

    internal static double Monotonic() => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
    private static long NowMilliseconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static SavedSideCamera? LoadSelection(string file)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ReadString(root, "device_id") is not { } id)
                return null;
            bool automatic = root.TryGetProperty("automatic", out var flag) && flag.ValueKind == JsonValueKind.True;
            return new SavedSideCamera(id, ReadString(root, "camera_name"), ReadString(root, "usb_interface"), automatic);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? ReadUpperInterface(string file)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            return document.RootElement.ValueKind == JsonValueKind.Object ? ReadString(document.RootElement, "camera_usb_interface") : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void SaveSelection(SavedSideCamera saved)
    {
        string temporary = Path.Combine(_sideDirectory, $".camera-selection-{Guid.NewGuid():N}.tmp");
        try
        {
            var payload = new { saved.DeviceId, camera_name = saved.Name, saved.UsbInterface, saved.Automatic };
            File.WriteAllText(temporary, JsonSerializer.Serialize(payload, Json) + Environment.NewLine);
            File.Move(temporary, _selectionFile, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string? ReadString(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed record CameraCommand(string? Action, string RequestId, string? UpperId, string? DeviceId,
        [property: JsonPropertyName("expires_ms")] long? ExpiresMs, Dictionary<string, CameraControlValue>? Controls);
}
