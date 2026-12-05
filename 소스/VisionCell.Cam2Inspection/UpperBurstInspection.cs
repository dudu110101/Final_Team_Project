using System.Text.Json.Nodes;
using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

public sealed record UpperCapture(long Sequence, Mat Image, JsonObject? CameraContext);
public sealed record UpperBurstResult(string Status, long VisualSequence, long? QrSequence, int? Teeth,
    int ToothVotes, HoleReading Hole, int DiameterSamples, string ColorStatus, ColorFinding Color,
    QrReading Qr, IReadOnlyList<long> CapturedSequences, long? ColorEvidence, long? ToothEvidence);

public sealed class UpperBurstInspection(UpperHoleCalibration calibration, UpperColorInspection color, UpperProductQr qr,
    int colorConfirmationFrames = 2, double holeTarget = 4.0, double holeTolerance = 0.5)
{
    private const int PrimaryFrames = 5;
    private const int MaximumFrames = 8;
    private const int RequiredVotes = 3;
    private readonly int _colorConfirmationFrames = colorConfirmationFrames is >= 1 and <= 30 ? colorConfirmationFrames :
        throw new ArgumentOutOfRangeException(nameof(colorConfirmationFrames), "이물질 확인 프레임 수는 1~30 정수입니다.");

    public UpperBurstResult Inspect(IEnumerable<UpperCapture> frames, Rect? roi = null, bool qrRecovery = true)
    {
        var captured = new List<long>();
        var primary = new List<Observation>();
        var retry = new List<Observation>();
        var consecutiveMissing = new List<Observation>();
        var confirmedMissing = new List<Observation>();
        var allVotes = new Dictionary<int, int>();
        var interiorVotes = new Dictionary<int, int>();
        Observation? previous = null;
        Observation? colorEvidence = null;
        Observation? boundary = null;
        var priorColors = Array.Empty<Point2d>();
        int colorRun = 0;

        foreach (var frame in frames.Take(MaximumFrames))
        {
            if (captured.Count > 0 && frame.Sequence != captured[^1] + 1)
            {
                captured.Add(frame.Sequence);
                break;
            }
            captured.Add(frame.Sequence);
            var (gear, _) = UpperGearGeometry.Measure(frame.Image, roi, filterToothValleys: true);
            var hole = calibration.Measure(gear, frame.Image.Width, frame.Image.Height, frame.CameraContext, holeTarget, holeTolerance);
            if (gear is null)
            {
                boundary = new Observation(frame, null, hole, color.Inspect(frame.Image, null), 0, false);
                break;
            }
            if (previous?.Gear is { } earlier &&
                (Distance(gear.Center.X - earlier.Center.X, gear.Center.Y - earlier.Center.Y) > Math.Max(18, 0.9 * earlier.Radius) ||
                 (double)gear.Radius / earlier.Radius is < 0.72 or > 1.38))
                break;
            var area = roi ?? new Rect(0, 0, frame.Image.Width, frame.Image.Height);
            var bounds = gear.Bounds;
            int margin = Math.Min(Math.Min(bounds.Left - area.Left, bounds.Top - area.Top),
                Math.Min(area.Right - bounds.Right, area.Bottom - bounds.Bottom));
            bool interior = margin >= Math.Max(8, Math.Ceiling(0.08 * gear.Radius));
            var observed = new Observation(frame, gear, hole, color.Inspect(frame.Image, gear), Sharpness(frame.Image, bounds), interior);
            previous = observed;
            if (observed.ToothCount is { } count)
            {
                allVotes[count] = allVotes.GetValueOrDefault(count) + 1;
                if (interior)
                    interiorVotes[count] = interiorVotes.GetValueOrDefault(count) + 1;
            }
            if (captured.Count > PrimaryFrames)
            {
                retry.Add(observed);
                continue;
            }
            primary.Add(observed);
            if (hole.Status == "MISSING")
            {
                consecutiveMissing.Add(observed);
                if (consecutiveMissing.Count == RequiredVotes)
                    confirmedMissing = [.. consecutiveMissing];
            }
            else
            {
                consecutiveMissing.Clear();
            }
            var positions = observed.Color.Regions.Select(region => region.RelativeCenter).ToArray();
            bool repeated = positions.Any(point => priorColors.Any(other => Distance(point.X - other.X, point.Y - other.Y) < 0.18));
            colorRun = positions.Length == 0 ? 0 : repeated ? colorRun + 1 : 1;
            if (colorRun >= _colorConfirmationFrames)
                colorEvidence ??= observed;
            priorColors = positions;
            if (captured.Count == PrimaryFrames && ConfirmedCount(interiorVotes) is not null)
                break;
        }
        if (captured.Count == 0)
            throw new ArgumentException("저장할 촬영 사진이 없습니다.", nameof(frames));

        int? teeth = ConfirmedCount(interiorVotes, allVotes);
        var ranked = primary.OrderByDescending(observation => observation.Sharpness).ToArray();
        var measured = ranked.Where(observation => observation.Hole.RawMillimeters is not null).ToArray();
        var choices = confirmedMissing.Count > 0 ? confirmedMissing.OrderByDescending(observation => observation.Sharpness).ToArray() :
            measured.Length > 0 ? measured : ranked;
        var selected = WithTeeth(choices, teeth) ?? choices.FirstOrDefault(observation => observation.ToothCount is not null)
            ?? choices.FirstOrDefault() ?? boundary ?? throw new InvalidOperationException("유효한 검사 사진이 없습니다.");
        var toothEvidence = WithTeeth(retry, teeth);
        var finalHole = CompleteDiameter(selected.Hole, measured, confirmedMissing.Count > 0);
        string colorStatus = colorEvidence is not null ? "DEFECT" : primary.Any(observation => observation.Color.Regions.Count > 0)
            ? "CANDIDATE" : selected.Color.Status;
        var displacement = primary.Count == 0 ? new Point2f() : primary[^1].Gear!.Center - primary[0].Gear!.Center;
        var qrResult = qr.Inspect(ranked.Select(observation =>
            new QrCapture(observation.Capture.Sequence, observation.Capture.Image, observation.Gear!.Bounds)
            {
                Contour = observation.Gear.Contour
            }), roi, displacement, qrRecovery);
        bool pass = selected.Gear is not null && teeth == 12 && selected.Gear.Holes.Count == 1 && finalHole.Status == "PASS" &&
            colorStatus == "CLEAR" && qrResult.Reading is { Status: "REGISTERED", Codes.Count: 1 };
        return new UpperBurstResult(pass ? "PASS" : "DEFECT", selected.Capture.Sequence, qrResult.Sequence, teeth,
            teeth is { } confirmed ? allVotes[confirmed] : 0, finalHole, measured.Length, colorStatus,
            colorEvidence?.Color ?? selected.Color, qrResult.Reading, captured, colorEvidence?.Capture.Sequence, toothEvidence?.Capture.Sequence);
    }

    private HoleReading CompleteDiameter(HoleReading selected, Observation[] measured, bool confirmedMissing)
    {
        if (confirmedMissing)
            return selected with { Status = "MISSING", Message = "촬영 원본 3장 연속으로 중앙 구멍 없음이 확인됐습니다." };
        if (measured.Length >= RequiredVotes)
        {
            double median = Statistics.Median(measured.Select(observation => observation.Hole.RawMillimeters!.Value));
            double lower = holeTarget - holeTolerance;
            double upper = holeTarget + holeTolerance;
            bool pass = median >= lower - 1e-9 && median <= upper + 1e-9;
            string message = pass ? selected.Message : $"측정 중앙값 {median:F3}mm가 정상 범위 {lower:G}~{upper:G}mm를 벗어났습니다.";
            return selected with { Status = pass ? "PASS" : "FAIL", Millimeters = Math.Round(median, 3), Message = message };
        }
        return measured.Length > 0 || selected.Status == "MISSING"
            ? selected with { Status = "REVIEW", Message = "치수 또는 구멍 없음 판정에 필요한 유효 프레임이 부족합니다." }
            : selected;
    }

    private static Observation? WithTeeth(IEnumerable<Observation> group, int? count) =>
        count is null ? null : group.Where(observation => observation.ToothCount == count)
            .OrderByDescending(observation => observation.Interior).ThenByDescending(observation => observation.Sharpness).FirstOrDefault();

    private static int? ConfirmedCount(params Dictionary<int, int>[] groups)
    {
        foreach (var group in groups)
        {
            var matches = group.Where(vote => vote.Value >= RequiredVotes).Take(2).ToArray();
            if (matches.Length > 0)
                return matches.Length == 1 ? matches[0].Key : null;
        }
        return null;
    }

    private static double Sharpness(Mat image, Rect rect)
    {
        using var section = new Mat(image, rect);
        using var gray = new Mat();
        using var laplacian = new Mat();
        Cv2.CvtColor(section, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Laplacian(gray, laplacian, MatType.CV_32F);
        Cv2.MeanStdDev(laplacian, out _, out Scalar deviation);
        return deviation.Val0 * deviation.Val0;
    }

    private static double Distance(double x, double y) => Math.Sqrt(x * x + y * y);

    private sealed record Observation(UpperCapture Capture, GearOutline? Gear, HoleReading Hole,
        ColorFinding Color, double Sharpness, bool Interior)
    {
        internal int? ToothCount => Gear is { } gear &&
            Math.Min(gear.Bounds.Width, gear.Bounds.Height) >= 0.8 * Math.Max(gear.Bounds.Width, gear.Bounds.Height)
            ? gear.Teeth?.Count : null;
    }
}
