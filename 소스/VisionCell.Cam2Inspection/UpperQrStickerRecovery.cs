using System.Diagnostics;
using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

internal sealed class UpperQrStickerRecovery(QRCodeDetector decoder, Func<Mat, string> readPrinted)
{
    private const int FrameLimit = 2;
    private const int PatchLimit = 10;
    private const int PatchSize = 240;
    private const int Padding = 25;
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(800);
    private const int NearCorner = Padding + 1;
    private const int FarCorner = PatchSize - Padding - 2;
    private static readonly Point2f[] Target = [new(NearCorner, NearCorner), new(FarCorner, NearCorner),
        new(FarCorner, FarCorner), new(NearCorner, FarCorner)];
    private static readonly Rect[] Borders = [new(0, 0, PatchSize, Padding),
        new(0, PatchSize - Padding, PatchSize, Padding), new(0, Padding, Padding, PatchSize - 2 * Padding),
        new(PatchSize - Padding, Padding, Padding, PatchSize - 2 * Padding)];

    internal (QrCapture Capture, QrCode Code)? Read(QrCapture[] scans, Rect? roi, long? preferredSequence)
    {
        long start = Stopwatch.GetTimestamp();
        foreach (var scan in scans.OrderByDescending(scan => scan.Sequence == preferredSequence).Take(FrameLimit))
        {
            if (Stopwatch.GetElapsedTime(start) >= Limit)
                break;
            if (scan.Contour is not { Length: >= 3 } contour)
                continue;
            using var gear = new Mat(scan.Frame, scan.Gear);
            using var gray = gear.CvtColor(ColorConversionCodes.BGR2GRAY);
            using var mask = new Mat(gray.Size(), MatType.CV_8UC1, Scalar.Black);
            Cv2.DrawContours(mask, [Array.ConvertAll(contour, point => point - scan.Gear.Location)], -1, Scalar.White, -1);
            using var inset = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(11, 11));
            Cv2.Erode(mask, mask, inset);
            var bounds = roi ?? new Rect(0, 0, scan.Frame.Width, scan.Frame.Height);
            var candidates = FindStickers(gray, mask, start);
            foreach (var (corners, interpolation, threshold) in StickerAttempts(candidates))
            {
                if (Stopwatch.GetElapsedTime(start) >= Limit)
                    break;
                var global = Array.ConvertAll(corners, point => new Point2f(point.X + scan.Gear.X, point.Y + scan.Gear.Y));
                var local = Array.ConvertAll(global, point => new Point2f(point.X - bounds.X, point.Y - bounds.Y));
                if (!UpperQrReader.ValidPolygon(local, bounds.Width, bounds.Height))
                    continue;
                var center = new Point2f(global.Average(point => point.X), global.Average(point => point.Y));
                if (Cv2.PointPolygonTest(contour, center, false) < 0)
                    continue;
                if (DecodeSticker(gray, corners, interpolation, threshold) is { } decoded)
                    return (scan, new QrCode(decoded.Text, decoded.Number, "REGISTERED", global, "sticker_rectified"));
            }
        }
        return null;
    }

    private static IReadOnlyList<Point2f[]> FindStickers(Mat gray, Mat mask, long start)
    {
        var shapes = new List<(Point2f Center, Point2f[] Corners, double Score)>();
        using var binary = new Mat();
        using var clean = new Mat();
        foreach (int threshold in new[] { 160, 175, 190, 205, 220 })
        {
            if (Stopwatch.GetElapsedTime(start) >= Limit)
                break;
            Cv2.Threshold(gray, binary, threshold, 255, ThresholdTypes.Binary);
            Cv2.BitwiseAnd(binary, mask, binary);
            foreach (int width in new[] { 5, 7, 9 })
            {
                using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(width, width));
                Cv2.MorphologyEx(binary, clean, MorphTypes.Close, kernel);
                Cv2.FindContours(clean, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
                foreach (var contour in contours)
                {
                    var shape = Cv2.MinAreaRect(contour);
                    double min = Math.Min(shape.Size.Width, shape.Size.Height);
                    double max = Math.Max(shape.Size.Width, shape.Size.Height);
                    double area = Cv2.ContourArea(contour);
                    if (min < 0.09 * gray.Width || max > 0.27 * gray.Width || min < 0.70 * max || area < 0.48 * min * max)
                        continue;
                    var quad = Cv2.ApproxPolyDP(Cv2.ConvexHull(contour), 0.025 * Cv2.ArcLength(contour, true), true);
                    double score = area * min / max;
                    if (quad.Length == 4)
                        shapes.Add((shape.Center, Array.ConvertAll(quad, point => new Point2f(point.X, point.Y)), score * 1.02));
                    shapes.Add((shape.Center, shape.Points(), score));
                }
            }
        }

        var selected = new List<Point2f[]>();
        foreach (var shape in shapes.OrderByDescending(item => item.Score))
        {
            var quad = shape.Corners.OrderBy(point => Math.Atan2(point.Y - shape.Center.Y, point.X - shape.Center.X)).ToArray();
            if (selected.Any(other => quad.Zip(other).All(pair =>
                    Math.Abs(pair.First.X - pair.Second.X) < 1.2 && Math.Abs(pair.First.Y - pair.Second.Y) < 1.2)))
                continue;
            selected.Add(quad);
            if (selected.Count == PatchLimit)
                break;
        }
        return selected;
    }

    private static IEnumerable<(Point2f[] Corners, InterpolationFlags Interpolation, int Threshold)> StickerAttempts(
        IReadOnlyList<Point2f[]> candidates)
    {
        // First try a high cut-off to distinguish the light paper from faint dark modules.
        foreach (var corners in candidates)
        {
            yield return (corners, InterpolationFlags.Linear, 200);
            yield return (corners, InterpolationFlags.Cubic, 200);
        }
        foreach (int threshold in new[] { -1, 0, 160 })
            foreach (var corners in candidates)
                yield return (corners, InterpolationFlags.Cubic, threshold);
    }

    private (string Text, int Number)? DecodeSticker(Mat gray, Point2f[] corners, InterpolationFlags interpolation, int threshold)
    {
        using var transform = Cv2.GetPerspectiveTransform(corners, Target);
        using var patch = new Mat();
        using var binary = new Mat();
        Cv2.WarpPerspective(gray, patch, transform, new Size(PatchSize, PatchSize), interpolation, BorderTypes.Constant, Scalar.White);
        foreach (var border in Borders)
        {
            using var edge = new Mat(patch, border);
            edge.SetTo(Scalar.White);
        }
        if (threshold >= 0)
            Cv2.Threshold(patch, binary, threshold, 255, threshold == 0 ? ThresholdTypes.Binary | ThresholdTypes.Otsu : ThresholdTypes.Binary);
        var image = threshold < 0 ? patch : binary;
        string text = readPrinted(image);
        if (threshold < 0 && text.Length == 0)
            text = decoder.DetectAndDecode(image, out _);
        return UpperQrReader.RegisteredNumber(text) is int number and >= 1 and <= 15 ? (text, number) : null;
    }
}
