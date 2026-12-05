using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

[SupportedOSPlatform("windows")]
internal sealed class SideLogs(string directory, SideCalibration calibration)
{
    private readonly List<object> _frames = [];
    private readonly string _sessionStart = Timestamp(DateTimeOffset.Now);
    private (double Distance, SideEdgePair Pair, byte[] Png)? _representative;
    private int _index;
    private int _ignoredFrames;

    internal void RecordCameraMode(SideFrameRateEvent change) =>
        AppendJson("gauge_camera_mode.jsonl", new
        {
            logged_at = Timestamp(DateTimeOffset.Now), session_started_at = _sessionStart,
            requested_fps = change.RequestedFps, measured_fps = change.MeasuredFps, outcome = change.Outcome,
            detail = change.Detail, width = calibration.Width, height = calibration.Height
        });

    internal void Observe(Mat frame, SideFrameResult result, double observedAt)
    {
        // Ignored detections are only recorded while a gear pass is open, so each pass shows what was set aside.
        bool ignored = result.IgnoredTop is not null && result.ActiveSince is not null;
        if (ignored)
            _ignoredFrames++;
        if (calibration.FrameDiagnostics && (result.Top ?? (ignored ? result.IgnoredTop : null)) is { } top)
        {
            _frames.Add(new
            {
                ignored_reason = result.Top is null ? result.IgnoredReason : null,
                observed_mono = observedAt,
                edge_x_range_px = new[] { top.Left, top.Right },
                top_y_px = top.Top,
                baseline_mode = top.BaselineMode,
                baseline_segment_px = new[] { Coordinates(top.BaselineLeft), Coordinates(top.BaselineRight) },
                baseline_offset_px = top.Height - (calibration.BaselineY - top.Top),
                height_px = top.Height,
                edge_columns = top.Columns,
                edge_spread_px = top.Spread,
                contrast = top.Contrast,
                belt_background_used = top.BackgroundUsed,
                preferred_for_measurement = top.Preferred
            });
        }
        if (result.Edges is { } pair)
        {
            double center = calibration.Roi.Left + calibration.Roi.Width / 2.0;
            double distance = Math.Abs(pair.CenterX - center);
            if (_representative is not { } previous || distance < previous.Distance)
            {
                using var crop = new Mat(frame, calibration.Roi);
                Cv2.ImEncode(".png", crop, out byte[] image);
                _representative = (distance, pair, image);
            }
        }
    }

    internal void Publish(SidePassResult result)
    {
        var observation = result.Observation;
        string? label = result.Label;
        var now = DateTimeOffset.Now;
        double monotonic = SideCameraWorker.Monotonic();
        int? index = null;
        if (label is not null)
        {
            index = ++_index;
            SideCameraWorker.Send(new
            {
                type = "result", height_mm = result.HeightMillimeters, label, reading_id = Guid.NewGuid(),
                captured_at = Timestamp(now.ToUniversalTime()), started_mono = observation.StartedAt, ended_mono = observation.EndedAt
            });
            Save(() =>
            {
                string csv = Path.Combine(directory, "gauge_log.csv");
                string header = File.Exists(csv) ? "" : "time,index,height_px,height_mm,label,frames\n";
                string line = FormattableString.Invariant(
                    $"{now:yyyy-MM-dd HH:mm:ss},{index},{result.ThicknessPixels:F2},{result.HeightMillimeters:F3},{label},{result.AgreementFrames}\n");
                File.AppendAllText(csv, header + line, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            });
        }

        AppendJson("gauge_passes.jsonl", new
        {
            @event = index is null ? "insufficient_frames" : "measured",
            started_at = Timestamp(now.AddSeconds(observation.StartedAt - monotonic)),
            ended_at = Timestamp(now.AddSeconds(observation.EndedAt - monotonic)),
            started_mono = observation.StartedAt, ended_mono = observation.EndedAt,
            frames = observation.Frames, ignored_frames = _ignoredFrames, index, height_mm = result.HeightMillimeters, label
        });
        if (calibration.FrameDiagnostics)
        {
            AppendJson("gauge_frame_diagnostics.jsonl", new
            {
                session_started_at = _sessionStart,
                started_mono = observation.StartedAt, ended_mono = observation.EndedAt, baseline_y_px = calibration.BaselineY,
                result_height_px = observation.HeightPixels, ignored_frames = _ignoredFrames, frames = _frames
            });
        }
        object? representative = null;
        if (_representative is { } sample)
        {
            Save(() =>
            {
                string evidence = Path.Combine(directory, "gauge_edge_evidence");
                Directory.CreateDirectory(evidence);
                string name = now.ToString("yyyyMMdd_HHmmss_ffffff", CultureInfo.InvariantCulture) + ".png";
                File.WriteAllBytes(Path.Combine(evidence, name), sample.Png);
                var roi = calibration.Roi;
                representative = new
                {
                    image = name, roi = new[] { roi.Left, roi.Top, roi.Width, roi.Height },
                    edges = sample.Pair.Edges.Select(edge => new[] { edge.Column, edge.Top, edge.Bottom }),
                    edge_thickness_px = sample.Pair.ThicknessPixels
                };
            });
        }
        double? legacy = calibration.LegacyHeight(observation.HeightPixels);
        AppendJson("gauge_edge_comparison.jsonl", new
        {
            edge_algorithm = 4, session_started_at = _sessionStart, logged_at = Timestamp(now),
            started_mono = observation.StartedAt, ended_mono = observation.EndedAt, pass_frames = observation.Frames,
            old_height_px = observation.HeightPixels, old_height_mm = legacy, old_label = calibration.ClassifyLegacy(legacy),
            edge_thickness_px = result.ThicknessPixels, edge_height_mm = result.HeightMillimeters, edge_label = label,
            edge_frame_px = result.ThicknessSamples, edge_center_frame_px = result.CenteredThicknessSamples,
            edge_used_center_frames = result.SampleSource == ThicknessSampleSource.Center,
            edge_near_center_frame_px = result.NearCenterThicknessSamples,
            edge_used_near_center_frames = result.SampleSource == ThicknessSampleSource.NearCenter,
            edge_agreement_frames = result.AgreementFrames, representative
        });
        ResetPass();
    }

    internal void ResetPass()
    {
        _frames.Clear();
        _ignoredFrames = 0;
        _representative = null;
    }

    private void AppendJson<T>(string file, T payload) =>
        Save(() => File.AppendAllText(Path.Combine(directory, file), JsonSerializer.Serialize(payload) + "\n"));

    private static void Save(Action write)
    {
        try { write(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"측면 로그 저장 실패: {error.Message}");
        }
    }

    private static int[] Coordinates(Point point) => [point.X, point.Y];

    private static string Timestamp(DateTimeOffset time) =>
        time.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
}
