using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

[SupportedOSPlatform("windows")]
internal sealed class UpperLiveInspection
{
    private const int BurstFrames = 8;
    private const double OverlayInterval = 0.16;
    private readonly object _io = new();
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly UpperCameraSettings _settings;
    private readonly Channel<Burst> _bursts = Channel.CreateBounded<Burst>(new BoundedChannelOptions(4)
    {
        SingleReader = true, SingleWriter = true
    });
    private readonly Channel<PreviewWork> _previewFrames = Channel.CreateBounded<PreviewWork>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        }, dropped => dropped.Dispose());
    private UpperColorInspection _color;
    private UpperHoleCalibration _calibration;
    private JsonObject? _calibrationData;
    private VideoCapture? _camera;
    private CameraDevice? _device;
    private JsonObject? _context;
    private long _sequence;
    private int _generation;
    private int _traceGeneration;
    private long _completedPasses;
    private bool _traceRegionReady;
    private readonly Queue<UpperFrame> _recentFrames = new();
    private readonly Queue<InspectionRow> _inspections = new();
    private readonly Queue<AppearancePass> _passes = new();
    private readonly Dictionary<string, double> _pendingDisplay = new();
    private readonly object _logGate = new();
    private UpperSavedPhoto? _photo;
    private (byte[] Data, string Tag, double Observed)? _preview;
    private object? _result;
    private JsonNode? _roi;
    private string? _error;
    private string? _warning;
    private string? _source;
    private string? _cameraId;
    private bool _controlsAvailable;
    private string? _editing;
    private IReadOnlyDictionary<string, CameraControlValue>? _beforeEdit;
    private string _mode = "all";
    private int[]? _size;
    private string? _product;
    private double? _entry;
    private double? _exit;
    private int _emptyFrames;
    private int _pending;
    private Burst? _collecting;
    private UpperLiveQr[] _liveQr = [];
    private int _previewEpoch;
    private bool _previewHasGear;
    private double _lastPreview;
    private double _lastOverlayPreview;
    private double _contextAt;
    private double _sidePriorityUntil;
    private string? _sidePriorityId;

    internal UpperLiveInspection(string directory)
    {
        _directory = directory;
        _settings = new UpperCameraSettings(directory);
        _color = new UpperColorInspection(_settings.ReferencePath);
        _calibration = UpperHoleCalibration.Load(_settings.HolePath);
        _calibrationData = ReadCalibration();
        _roi = _settings.RoiSettings;
    }

    internal async Task RunAsync(CancellationToken token)
    {
        var capture = Task.Run(() => Capture(token), CancellationToken.None);
        var inspect = Task.Run(() => InspectAsync(token), CancellationToken.None);
        var preview = Task.Run(() => RenderPreviewAsync(token), CancellationToken.None);
        try { await Task.WhenAll(capture, inspect, preview); }
        finally
        {
            lock (_gate) ResetCapture();
            while (_bursts.Reader.TryRead(out var remaining))
                remaining.Dispose();
            while (_previewFrames.Reader.TryRead(out var previewFrame))
                previewFrame.Dispose();
        }
    }

    private void Capture(CancellationToken token)
    {
        using var input = new Mat();
        int misses = 0;
        double retryAt = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                int idle = 0;
                lock (_io)
                {
                    try
                    {
                        double now = Clock();
                        if (_camera is null && now >= retryAt && now >= _sidePriorityUntil)
                        {
                            retryAt = now + 1.5;
                            Switch(null);
                        }
                        if (_camera is null)
                            idle = 100;
                        else if (!_camera.Read(input) || input.Empty())
                        {
                            SetError("카메라 영상을 받지 못했습니다. 연결과 카메라 사용 프로그램을 확인하세요.");
                            if (++misses >= 5)
                            {
                                CloseCamera();
                                misses = 0;
                                retryAt = now + 1.5;
                            }
                            idle = 100;
                        }
                        else
                        {
                            misses = 0;
                            now = Clock();
                            if (_context is null || now >= _contextAt + 1)
                            {
                                _context = _settings.Context(_device!, _camera, input);
                                _contextAt = now;
                            }
                            var frame = new UpperFrame(++_sequence, input, now, InspectionJson.Now(), _context);
                            Accept(frame, _settings.RoiFor(input));
                        }
                    }
                    catch (Exception error) when (IsInspectionError(error))
                    {
                        CloseCamera();
                        SetError(error.Message);
                        retryAt = Clock() + 1.5;
                        idle = 100;
                    }
                }
                if (idle > 0)
                    token.WaitHandle.WaitOne(idle);
            }
        }
        finally
        {
            lock (_io) CloseCamera();
            _bursts.Writer.TryComplete();
            _previewFrames.Writer.TryComplete();
        }
    }

    internal bool PauseCameraForSide(string priorityId, long requestDeadline)
    {
        lock (_io)
        {
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > requestDeadline)
                return false;
            lock (_gate)
                if (_editing is not null || _product is not null || _pending > 0)
                    return false;
            _sidePriorityId = priorityId;
            _sidePriorityUntil = Clock() + 20;
            CloseCamera();
            SetError("측면 카메라 재연결 중 · 상단 영상 잠시 대기");
            return true;
        }
    }

    internal void ResumeCameraAfterSide(string priorityId)
    {
        lock (_io)
        {
            if (_sidePriorityId != priorityId)
                return;
            _sidePriorityId = null;
            _sidePriorityUntil = 0;
        }
    }

    private void CloseCamera()
    {
        _camera?.Dispose();
        _camera = null;
        _device = null;
        _context = null;
        lock (_gate)
        {
            _cameraId = null;
            _controlsAvailable = false;
            _beforeEdit = null;
            ResetCapture();
        }
    }

    private object Switch(string? request)
    {
        if (Clock() < _sidePriorityUntil)
            throw new IOException("측면 카메라 재연결 중입니다. 잠시 후 상단 장치를 선택하세요.");
        var device = _settings.Resolve(request);
        var (profile, same, transferred) = _settings.ForDevice(device, automatic: request is null);
        if (_device?.Id == device.Id && !transferred && _camera is not null)
            return new { changed = false };
        var previous = _camera;
        var previousDevice = _device;
        VideoCapture? opened = null;
        try
        {
            if (previousDevice?.Id == device.Id && previous is not null)
            {
                // Rebinding the same DirectShow filter requires releasing the previous stream.
                CloseCamera();
                previous = null;
            }
            opened = UpperCameraSettings.Open(device, profile,
                requireSize: request is null && profile["camera_usb_interface"] is not null);
            _settings.Apply(profile, save: request is not null);
            _camera = opened;
            _device = device;
            opened = null;
            _context = null;
            previous?.Dispose();
            lock (_gate)
            {
                ResetCapture();
                _cameraId = device.Id;
                _source = $"USB camera {device.Index} / {_camera.GetBackendName().ToLowerInvariant()}";
                _controlsAvailable = _camera.GetBackendName().Equals("DSHOW", StringComparison.OrdinalIgnoreCase);
                _roi = _settings.RoiSettings;
                _error = null;
            }
            return new { changed = true, same_device = same, settings_transferred = transferred };
        }
        finally { opened?.Dispose(); }
    }

    private void SetError(string message)
    {
        lock (_gate)
        {
            if (_error != message || _preview is not null)
                ResetCapture();
            _error = message;
        }
    }

    internal void Accept(UpperFrame frame, Rect? roi)
    {
        lock (_gate)
        {
            _error = null;
            _traceRegionReady = roi.HasValue && _editing is null && _mode == "all";
            _size = [frame.Image.Width, frame.Image.Height];
            if (_editing is null)
            {
                _recentFrames.Enqueue(frame.Copy());
                if (_recentFrames.Count > 5)
                    _recentFrames.Dequeue().Dispose();
                if (_collecting is { } collecting)
                {
                    collecting.Frames.Add(frame.Copy());
                    if (collecting.Frames.Count >= BurstFrames || frame.Observed - collecting.Frames[0].Observed >= 0.78)
                        QueueBurst();
                }
            }
            if (frame.Observed - _lastPreview < 0.095)
                return;

            string stage = "NO_GEAR";
            GearOutline? previewGear = null;
            if (_editing is null && _mode == "all")
            {
                if (roi is { } area)
                {
                    var (gear, _) = UpperGearGeometry.Measure(frame.Image, area, presenceOnly: true);
                    var observation = _color.CaptureProfile.Observe(frame.Image, area, gear);
                    ObserveProduct(observation.Occupied, observation.Centered, frame, area);
                    if (observation.Valid)
                        previewGear = gear;
                    stage = _collecting is not null ? "BURST_CAPTURING" : _pending > 0 ? "BURST_PROCESSING" :
                        observation.Occupied && _product is null ? "ROI_CENTER_WAIT" : "NO_GEAR";
                }
                else
                    stage = "ROI_REQUIRED";
                _result = new { status = stage };
            }
            else if (_editing is null)
            {
                _result = Diagnostic(frame, roi);
            }
            else
                _result = null;

            _lastPreview = frame.Observed;
            EnqueuePreview(frame, _editing is null ? roi : null, previewGear);
        }
    }

    private void EnqueuePreview(UpperFrame frame, Rect? roi, GearOutline? gear)
    {
        bool hasGear = gear is not null;
        if (hasGear != _previewHasGear)
        {
            _previewEpoch++;
            _previewHasGear = hasGear;
            _lastOverlayPreview = double.NegativeInfinity;
        }
        if (hasGear)
        {
            if (frame.Observed - _lastOverlayPreview < OverlayInterval)
                return;
            _lastOverlayPreview = frame.Observed;
        }

        var work = new PreviewWork(frame.Copy(), _generation, _previewEpoch, roi, gear,
            hasGear ? _color : null, _product is not null ? _liveQr : []);
        if (!_previewFrames.Writer.TryWrite(work))
            work.Dispose();
    }

    private async Task RenderPreviewAsync(CancellationToken token)
    {
        try
        {
            await foreach (var work in _previewFrames.Reader.ReadAllAsync(token))
            {
                using (work)
                {
                    lock (_gate)
                        if (work.Epoch != _previewEpoch)
                            continue;

                    byte[] data;
                    try
                    {
                        data = UpperLivePreview.Render(work.Frame.Image, work.Roi, work.Gear, work.Color, work.Qr);
                    }
                    catch (Exception error) when (IsInspectionError(error))
                    {
                        Console.Error.WriteLine(error);
                        try { data = UpperLivePreview.Render(work.Frame.Image, work.Roi, null, null, []); }
                        catch (Exception fallback) when (IsInspectionError(fallback))
                        {
                            Console.Error.WriteLine(fallback);
                            continue;
                        }
                    }

                    lock (_gate)
                        if (work.Epoch == _previewEpoch)
                            _preview = (data, $"\"{work.Generation}-{work.Frame.Sequence}\"", work.Frame.Observed);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private object Diagnostic(UpperFrame frame, Rect? roi)
    {
        if (_mode == "qr")
        {
            using var qr = new UpperQrReader();
            var reading = qr.Read(frame.Image);
            return new { status = reading.Status, codes = CodeRows(reading), captured_at = frame.CapturedAt };
        }
        var (gear, _) = UpperGearGeometry.Measure(frame.Image, roi);
        var hole = _calibration.Measure(gear, frame.Image.Width, frame.Image.Height, frame.Context);
        string status = gear is null ? "NO_GEAR" : gear.Teeth?.Count is not { } count ? "GEAR_UNAVAILABLE" :
            count == 12 ? "GEAR_COUNT_MATCH" : "GEAR_COUNT_MISMATCH";
        var measurements = GearData(gear?.Teeth?.Count, gear?.Holes.Count, hole, _calibrationData);
        measurements["status"] = status;
        measurements["captured_at"] = frame.CapturedAt;
        return measurements;
    }

    private void ObserveProduct(bool occupied, bool centered, UpperFrame frame, Rect roi)
    {
        if (_product is { } id)
        {
            if (occupied)
            {
                _emptyFrames = 0;
                _exit = null;
                return;
            }
            _exit ??= frame.Observed;
            if (++_emptyFrames < 2)
                return;
            QueueBurst();
            Push(_passes, new AppearancePass(id, _entry!.Value, _exit.Value), 80);
            _completedPasses++;
            _product = null;
            _entry = _exit = null;
            _emptyFrames = 0;
            _liveQr = [];
            return;
        }
        // An object left the inspection area without yielding a centered product.
        // Downstream history can no longer assume an unbroken sequence.
        if (!occupied && _entry.HasValue) _traceGeneration++;
        _entry = occupied ? _entry ?? frame.Observed : null;
        if (!centered)
            return;
        _product = Guid.NewGuid().ToString("N")[..12];
        _entry ??= frame.Observed;
        _collecting = new Burst(_generation, _product, _entry.Value, roi, _color, _calibration,
            _calibrationData, [frame.Copy()]);
    }

    private void QueueBurst()
    {
        if (_collecting is not { } burst)
            return;
        _collecting = null;
        if (_bursts.Writer.TryWrite(burst))
            _pending++;
        else
        {
            _warning = "자동 검사 대기열이 가득 찼습니다.";
            burst.Dispose();
        }
    }

    private async Task InspectAsync(CancellationToken token)
    {
        using var qr = new UpperProductQr();
        try
        {
            await foreach (var burst in _bursts.Reader.ReadAllAsync(token))
            {
                using (burst)
                {
                    try
                    {
                        lock (_gate)
                            if (burst.Generation != _generation)
                                continue;
                        InspectBurst(burst, qr);
                    }
                    catch (Exception error) when (IsInspectionError(error))
                    {
                        lock (_gate)
                            if (burst.Generation == _generation)
                                _warning = $"자동 검사 또는 저장 실패: {error.Message}";
                        Console.Error.WriteLine(error);
                    }
                    finally
                    {
                        lock (_gate)
                            if (burst.Generation == _generation)
                                _pending--;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void InspectBurst(Burst burst, UpperProductQr qr)
    {
        var engine = new UpperBurstInspection(burst.Hole, burst.Color, qr);
        long start = Stopwatch.GetTimestamp();
        var result = engine.Inspect(burst.Frames.Select(frame => new UpperCapture(frame.Sequence, frame.Image, frame.Context)), burst.Roi);
        var selected = burst.Frames.First(frame => frame.Sequence == result.VisualSequence);
        int? holeCount = UpperGearGeometry.Measure(selected.Image, burst.Roi).Outline?.Holes.Count;
        var gearData = GearData(result.Teeth, holeCount, result.Hole, burst.Calibration);
        gearData["diameter_samples"] = result.DiameterSamples;
        var colorData = new
        {
            status = result.ColorStatus, total_area_px2 = result.Color.TotalArea,
            regions = result.Color.Regions.Select(region => new { bbox_px = UpperEvidence.Coordinates(region.Bounds), area_px2 = region.Area }),
            confirmed_regions = result.ColorStatus == "DEFECT"
                ? result.Color.Regions.Select(region => new { bbox_px = UpperEvidence.Coordinates(region.Bounds), area_px2 = region.Area }) : null
        };
        var qrData = new { status = result.Qr.Status, codes = CodeRows(result.Qr), rejected_polygons = result.Qr.RejectedPolygons };
        var reasons = Reasons(result);
        int? number = result.Qr.Status == "REGISTERED" ? result.Qr.Codes.FirstOrDefault()?.Number : null;
        double processing = Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 2);
        var measurements = new
        {
            gear = gearData, contamination = colorData, qr = qrData, confirm_frames = 2,
            image_width = selected.Image.Width, image_height = selected.Image.Height, processing_ms = processing
        };
        var row = new InspectionRow(burst.Product, selected.CapturedAt, result.Status, result.Qr.Status, number, result.Teeth,
            result.Hole.Millimeters, result.Hole.Status, result.ColorStatus, string.Join('\n', reasons), reasons, measurements);
        double verdictAt = Clock();
        lock (_gate)
        {
            if (burst.Generation != _generation)
                return;
            Push(_inspections, row, 80);
            _warning = null;
            _pendingDisplay[burst.Product] = verdictAt;
            if (_pendingDisplay.Count > 32)
                _pendingDisplay.Remove(_pendingDisplay.Keys.First());
        }

        if (result.QrSequence is { } qrSequence && result.Qr.Codes.Count > 0)
        {
            try
            {
                var qrFrame = burst.Frames.First(frame => frame.Sequence == qrSequence);
                var (qrGear, _) = UpperGearGeometry.Measure(qrFrame.Image, burst.Roi, presenceOnly: true);
                if (qrGear is not null)
                {
                    var anchors = UpperLiveQr.Create(qrFrame.Image, qrGear.Center, result.Qr.Codes);
                    lock (_gate)
                        if (burst.Generation == _generation && _product == burst.Product)
                            _liveQr = anchors;
                }
            }
            catch (Exception error) when (IsInspectionError(error))
            {
                Console.Error.WriteLine(error);
            }
        }

        var details = new
        {
            product_id = row.ProductId, captured_at = row.CapturedAt, status = row.Status, failure_reasons = reasons,
            gear = gearData, contamination = colorData, qr = qrData, confirm_frames = 2, processing_ms = processing,
            frame_sequence = selected.Sequence, source = selected.Context["source"], measurement_context = selected.Context,
            image_width = selected.Image.Width, image_height = selected.Image.Height,
            burst = new { captured_sequences = result.CapturedSequences, tooth_votes = result.ToothVotes },
            qr_burst = new { rejected_polygons = result.Qr.RejectedPolygons, frame_sequence = result.QrSequence }
        };
        try
        {
            var saved = UpperEvidence.SaveBurst(_directory, burst.Product, selected, result, burst.Frames, burst.Roi, details);
            lock (_gate)
                if (burst.Generation == _generation)
                    _photo = saved;
            Log(new { @event = "inspection", product_id = burst.Product, saved = true, verdict = row.Status, qr_number = number,
                first_capture_at = burst.Frames[0].CapturedAt, captured_frames = burst.Frames.Count,
                durations_ms = new { worker_to_verdict_ms = processing, roi_to_verdict_ms = (verdictAt - burst.Entry) * 1000,
                    verdict_to_save_ms = (Clock() - verdictAt) * 1000 } });
        }
        catch (Exception error) when (IsInspectionError(error))
        {
            Log(new { @event = "inspection", product_id = burst.Product, saved = false, error = error.Message });
            throw;
        }
    }

    private static JsonObject GearData(int? count, int? holes, HoleReading hole, JsonObject? calibration) => new()
    {
        ["teeth_count"] = count, ["expected_teeth"] = 12,
        ["teeth_comparison"] = count is null ? "UNAVAILABLE" : count == 12 ? "MATCH" : "MISMATCH",
        ["hole_count"] = holes, ["hole_diameter_mm"] = hole.Millimeters, ["diameter_status"] = hole.Status,
        ["diameter_message"] = hole.Message, ["diameter_limits_mm"] = new JsonArray(3.5, 4.5), ["calibration"] = calibration?.DeepClone()
    };

    private static object[] CodeRows(QrReading reading) => reading.Codes.Select(code => (object)new
    {
        code.Text, code.Number, code.Status, points_px = code.Polygon.Select(point => new[] { point.X, point.Y }), decode_method = code.Method
    }).ToArray();

    private static string[] Reasons(UpperBurstResult result)
    {
        if (result.Status == "PASS")
            return [];
        var reasons = new List<string>();
        if (result.Teeth is null)
            reasons.Add("톱니 개수 확인 실패 · 같은 개수 3장 이상 필요");
        else if (result.Teeth != 12)
            reasons.Add($"톱니 {result.Teeth}개 검출 · 기준 12개");
        if (result.Hole.Status != "PASS")
            reasons.Add(result.Hole.Message);
        if (result.ColorStatus is "DEFECT" or "CANDIDATE")
            reasons.Add(result.ColorStatus == "DEFECT" ? "기어 표면의 유색 이물질 검출" : "유색 이물질 후보를 추가로 확인해야 합니다.");
        if (result.Qr.Status != "REGISTERED")
            reasons.Add(result.Qr.Status switch
            {
                "MIXED" => "서로 다른 QR이 읽혀 제품 번호를 확정할 수 없습니다.",
                "UNREGISTERED" => "읽은 QR 번호가 등록 범위 001~015에 없습니다.",
                "UNREADABLE" => "QR 후보의 내용을 해독하지 못했습니다.",
                _ => "등록 QR을 찾지 못했습니다."
            });
        return reasons.ToArray();
    }

    internal object Status()
    {
        lock (_gate)
        {
            bool ready = Ready();
            var last = _inspections.LastOrDefault();
            string phase = !ready || _editing is not null || _mode != "all" ? "" :
                _warning is null && (_pending > 0 || _product is not null && _product != last?.ProductId) ? "appearance" :
                last?.Status == "PASS" ? "height_wait" : "";
            return new
            {
                camera_ready = ready, error = ready ? _error : _error ?? "최신 검사 결과를 기다리고 있습니다.",
                source = _source, camera_device_id = _cameraId, process_phase = phase, result = ready ? _result : null,
                capture_sequence = _sequence, registered_numbers = Enumerable.Range(1, 15), mode = _mode,
                hole_calibration_samples = _recentFrames.Count, editing = _editing, inspection_roi = _roi,
                last_verdict = last, last_inspection = last, recent_inspections = _inspections.Reverse().ToArray(),
                recent_passes = _passes.Reverse().ToArray(),
                trace_generation = _traceGeneration, trace_pass_count = _completedPasses,
                trace_ready = ready && _traceRegionReady && _editing is null && _mode == "all" && _warning is null,
                last_capture = _photo is { } photo ? new
                {
                    photo.ProductId, photo.Status, photo.Folder, photo.CapturedAt,
                    has_qr_photo = photo.Qr is not null, has_color_photo = photo.Color is not null
                } : null,
                capture_warning = _warning, camera_selection_available = true, camera_settings_available = _controlsAvailable,
                frame_size = _size, roi_size_mismatch = _size is { } size && _roi is JsonObject roi &&
                    (roi["width"]?.GetValue<int>() != size[0] || roi["height"]?.GetValue<int>() != size[1])
            };
        }
    }

    internal (byte[] Data, string Tag)? Preview()
    {
        lock (_gate)
            return Ready() && _preview is { } preview ? (preview.Data, preview.Tag) : null;
    }

    internal byte[]? Evidence(string path, string? id)
    {
        lock (_gate)
        {
            if (_photo is not { } photo || id is not null && id != photo.ProductId)
                return null;
            return path switch
            {
                "/last-capture.png" => photo.Annotated, "/last-capture-qr.png" => photo.Qr,
                "/last-capture-color.png" => photo.Color, _ => photo.Original
            };
        }
    }

    internal byte[] Snapshot()
    {
        lock (_gate)
            return UpperEvidence.Encode(FreshFrame().Image, ".png");
    }

    internal object Command(string path, JsonObject body)
    {
        if (path == "/inspection/displayed")
        {
            RequireFields(body, "product_id");
            string id = body["product_id"]?.GetValue<string>() ?? "";
            if (id.Length != 12 || !id.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
                throw new ArgumentException("검사 제품 ID를 보내세요.");
            double previous;
            lock (_gate)
                if (!_pendingDisplay.Remove(id, out previous))
                    return new { };
            Log(new { @event = "display", product_id = id, display_ack_mono = Clock(),
                verdict_to_display_ack_ms = (Clock() - previous) * 1000 });
            return new { };
        }

        lock (_io)
        {
            if (path == "/camera/devices")
            {
                RequireFields(body);
                var devices = _settings.Devices().Select(device => new
                {
                    index = device.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    device.Id, device.Name, device.BusName
                }).ToArray();
                return new { devices, selected = _device?.Id };
            }
            if (path == "/camera/select")
            {
                RequireFields(body, "id");
                CheckEditing();
                return Switch(body["id"]?.GetValue<string>() is { Length: > 0 } id ? id :
                    throw new ArgumentException("목록에서 카메라를 선택하세요."));
            }
            if (path == "/mode")
            {
                RequireFields(body, "mode");
                CheckEditing();
                string? mode = body["mode"]?.GetValue<string>();
                if (mode is not ("all" or "gear" or "qr"))
                    throw new ArgumentException("검사 모드를 확인하세요.");
                lock (_gate)
                {
                    _mode = mode;
                    ResetCapture();
                }
                return new { mode };
            }
            if (path == "/calibration")
            {
                RequireFields(body);
                CheckEditing();
                return new { calibration = Calibrate() };
            }
            if (path == "/save")
            {
                RequireFields(body);
                CheckEditing();
                return SaveCurrent();
            }
            var segments = path.Split('/');
            return Edit(segments[1], segments[2], body);
        }
    }

    private object Edit(string section, string operation, JsonObject body)
    {
        if (section == "roi" && operation == "save")
            RequireFields(body, "rect");
        else
            RequireFields(body);
        if (operation == "start")
        {
            CheckEditing();
            lock (_gate) _ = FreshFrame();
            if (section == "camera")
            {
                if (_camera is null || _device is null || !_controlsAvailable)
                    throw new IOException("Windows 카메라 설정 창은 DirectShow에서 열 수 있습니다.");
                _beforeEdit = DirectShowCameras.Snapshot(_device);
                if (_beforeEdit.Count == 0)
                    throw new IOException("현재 카메라 제어값을 읽지 못했습니다.");
                if (!_camera.Set(VideoCaptureProperties.Settings, 1))
                    throw new IOException("Windows 카메라 설정 창을 열 수 없습니다.");
            }
            lock (_gate)
            {
                ResetCapture();
                _editing = section;
            }
            return new { };
        }
        if (_editing != section)
            throw new IOException("먼저 해당 설정을 여세요.");
        if (section == "camera" && _camera is not null && _camera.Get(VideoCaptureProperties.Settings) > 0)
            throw new IOException("Windows 카메라 설정 창을 먼저 닫으세요.");
        if (operation == "save")
        {
            using var frame = FrameForEdit();
            if (section == "roi")
                _settings.SaveRoi(frame, body["rect"]);
            else
            {
                if (_device is null)
                    throw new IOException("상단 카메라를 먼저 연결하세요.");
                var settings = DirectShowCameras.Snapshot(_device);
                if (settings.Count == 0)
                    throw new IOException("저장할 수 있는 카메라 제어값을 읽지 못했습니다.");
                _color = _settings.SaveColorReference(_device, frame, settings);
            }
        }
        else if (section == "camera" && _device is not null && _beforeEdit is { } before)
            DirectShowCameras.Restore(_device, before);

        lock (_gate)
        {
            _editing = null;
            _beforeEdit = null;
            _context = null;
            _roi = _settings.RoiSettings;
            ResetCapture();
        }
        return new { };
    }

    private Mat FrameForEdit()
    {
        if (_camera is null)
            throw new IOException("최신 카메라 영상을 기다리세요.");
        var frame = new Mat();
        if (_camera.Read(frame) && !frame.Empty())
            return frame;
        frame.Dispose();
        throw new IOException("최신 카메라 영상을 기다리세요.");
    }

    private JsonObject Calibrate()
    {
        UpperFrame[] frames;
        lock (_gate)
        {
            _ = FreshFrame();
            frames = _recentFrames.Select(frame => frame.Copy()).ToArray();
        }
        try
        {
            var accepted = new List<(UpperFrame Frame, GearOutline Outline)>();
            var current = frames[^1].Context;
            foreach (var frame in frames)
            {
                if (Clock() - frame.Observed >= 5 || !JsonNode.DeepEquals(frame.Context, current))
                    continue;
                var (gear, _) = UpperGearGeometry.Measure(frame.Image, _settings.RoiFor(frame.Image));
                if (gear is not { Teeth.Count: 12, Holes: [var hole] } || hole.EllipseAxes[1] <= 0 ||
                    hole.EllipseAxes[0] / hole.EllipseAxes[1] < 0.8 || _color.Inspect(frame.Image, gear).Status != "CLEAR")
                    continue;
                accepted.Add((frame, gear));
            }
            if (accepted.Count < 5)
                throw new IOException("실측 4mm 기준품 전체와 중앙 구멍이 보이도록 놓고, 5프레임 이상 검출된 뒤 다시 누르세요.");
            var diameters = accepted.Select(item => item.Outline.Holes[0].Diameter).ToArray();
            double diameter = Statistics.Median(diameters);
            double spread = (diameters.Max() - diameters.Min()) / diameter;
            if (spread > 0.02)
                throw new IOException("구멍 검출값 변동이 2%를 넘습니다. 초점·조명·움직임을 확인하고 다시 보정하세요.");
            var (reference, outline) = accepted[^1];
            string id = Guid.NewGuid().ToString("N");
            string evidence = Path.Combine(_directory, "captures", "calibration", id);
            var record = new JsonObject
            {
                ["schema"] = 2, ["id"] = id, ["calibrated_at"] = InspectionJson.Now(),
                ["method"] = "measured_normal_hole_diameter", ["reference_hole_diameter_mm"] = 4.0,
                ["reference_hole_diameter_px"] = diameter, ["mm_per_px"] = 4 / diameter,
                ["image_width"] = reference.Image.Width, ["image_height"] = reference.Image.Height,
                ["camera_context"] = current.DeepClone(), ["sample_count"] = diameters.Length,
                ["sample_hole_diameters_px"] = JsonSerializer.SerializeToNode(diameters), ["relative_spread"] = Math.Round(spread, 6),
                ["reference_frame_sequence"] = reference.Sequence, ["evidence_folder"] = evidence
            };
            using var annotated = UpperEvidence.Render(reference.Image, outline);
            UpperEvidence.SaveSnapshot(evidence, reference.Image, annotated, new { calibration = record });
            InspectionJson.Save(_settings.HolePath, record);
            lock (_gate)
            {
                _calibration = UpperHoleCalibration.Load(_settings.HolePath);
                _calibrationData = record;
                ResetCapture();
            }
            return record;
        }
        finally
        {
            foreach (var frame in frames)
                frame.Dispose();
        }
    }

    private object SaveCurrent()
    {
        UpperFrame frame;
        object? result;
        lock (_gate)
        {
            frame = FreshFrame().Copy();
            result = _result;
        }
        using (frame)
        {
            string folder = Path.Combine(_directory, "captures", _mode,
                frame.CapturedAt.ToString("yyyyMMdd_HHmmss_ffffff", System.Globalization.CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..12]);
            var (gear, _) = UpperGearGeometry.Measure(frame.Image, _settings.RoiFor(frame.Image));
            using var annotated = UpperEvidence.Render(frame.Image, gear);
            UpperEvidence.SaveSnapshot(folder, frame.Image, annotated, new { result, frame.CapturedAt });
            return new { folder };
        }
    }

    private JsonObject? ReadCalibration()
    {
        if (!File.Exists(_settings.HolePath))
            return null;
        var record = InspectionJson.Load(_settings.HolePath);
        return record["schema"]?.GetValue<int>() == 2 ? record : null;
    }

    private void CheckEditing()
    {
        if (_editing is not null)
            throw new IOException("열려 있는 설정을 저장하거나 취소하세요.");
    }

    private UpperFrame FreshFrame() => Ready() && _recentFrames.LastOrDefault() is { } frame
        ? frame : throw new IOException("최신 카메라 영상을 기다리세요.");
    private bool Ready() => _error is null && _preview is { } frame && Clock() - frame.Observed < 2.0;
    private static double Clock() => SideCameraWorker.Monotonic();

    private void ResetCapture()
    {
        _generation++;
        _traceGeneration++;
        _traceRegionReady = false;
        _collecting?.Dispose();
        _collecting = null;
        while (_recentFrames.TryDequeue(out var frame))
            frame.Dispose();
        _preview = null;
        _result = null;
        _size = null;
        _product = null;
        _entry = _exit = null;
        _emptyFrames = 0;
        _pending = 0;
        _liveQr = [];
        _previewEpoch++;
        _previewHasGear = false;
        _lastPreview = 0;
        _lastOverlayPreview = double.NegativeInfinity;
    }

    private void Log(object value)
    {
        lock (_logGate)
        {
            try
            {
                string directory = Path.Combine(_directory, "captures");
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, "inspection_timing.jsonl"), JsonSerializer.Serialize(value, InspectionJson.Options) + "\n");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(error.Message); }
        }
    }

    private static void RequireFields(JsonObject data, params string[] fields)
    {
        if (data.Count != fields.Length || fields.Any(key => !data.ContainsKey(key)))
            throw new ArgumentException("요청 항목을 확인하세요.");
    }

    private static void Push<T>(Queue<T> queue, T value, int limit)
    {
        queue.Enqueue(value);
        if (queue.Count > limit)
            queue.Dequeue();
    }

    internal static bool IsInspectionError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException or
        ArgumentException or OpenCVException or COMException;

    private sealed record AppearancePass(string ProductId, double StartedMono, double EndedMono);
    private sealed record InspectionRow(string ProductId, DateTimeOffset CapturedAt, string Status, string QrStatus, int? Number,
        int? TeethCount, double? DiameterMm, string DiameterStatus, string ContaminationStatus, string FailureReason,
        string[] FailureReasons, object Measurements);
    private sealed record Burst(int Generation, string Product, double Entry, Rect Roi, UpperColorInspection Color,
        UpperHoleCalibration Hole, JsonObject? Calibration, List<UpperFrame> Frames) : IDisposable
    {
        public void Dispose()
        {
            foreach (var frame in Frames)
                frame.Dispose();
        }
    }

    private sealed record PreviewWork(UpperFrame Frame, int Generation, int Epoch, Rect? Roi, GearOutline? Gear,
        UpperColorInspection? Color, UpperLiveQr[] Qr) : IDisposable
    {
        public void Dispose() => Frame.Dispose();
    }
}
