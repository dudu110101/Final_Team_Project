using System.Diagnostics;
using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

internal sealed class UpperQrFallback(QRCodeDetector decoder, Func<Mat, string> readPrinted)
{
    private const int FinderScale = 3;
    private const int FrameLimit = 2;
    private const int RegionLimit = 16;
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(1200);
    private readonly long _started = Stopwatch.GetTimestamp();
    private bool HasTime => Stopwatch.GetElapsedTime(_started) < Limit;

    internal (QrCapture Capture, QrCode Code)? Read(QrCapture[] frames, Rect? roi, long? preferredSequence)
    {
        foreach (var frame in frames.OrderByDescending(frame => frame.Sequence == preferredSequence).Take(FrameLimit))
        {
            if (!HasTime)
                break;
            using var crop = new Mat(frame.Frame, frame.Gear);
            using var gray = new Mat();
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
            using var mask = new Mat(gray.Size(), MatType.CV_8UC1, Scalar.White);
            if (frame.Contour is { Length: > 2 } contour)
            {
                mask.SetTo(Scalar.Black);
                var local = Array.ConvertAll(contour, point => point - frame.Gear.Location);
                Cv2.DrawContours(mask, [local], -1, Scalar.White, -1);
            }

            var patterns = FindPatterns(gray, mask);
            var bright = BrightRegions(gray, mask);
            var located = FinderRegions(patterns);
            var regions = patterns.Count switch
            {
                1 => bright.Concat(located),
                // Try other complete labels before the guesses based on one corner.
                2 => located.Where(region => region.Corners is not null).Concat(bright)
                    .Concat(located.Where(region => region.Corners is null)),
                _ => located.Concat(bright)
            };
            foreach (var region in regions.Take(RegionLimit))
            {
                if (!HasTime)
                    break;
                try
                {
                    if (ReadRegion(gray, frame, roi, region) is { } code)
                        return (frame, code);
                }
                catch (OpenCVException)
                {
                    // A failed optional attempt leaves the existing inspection result in place.
                }
            }
        }

        return null;
    }

    private QrCode? ReadRegion(Mat gray, QrCapture frame, Rect? roi, Region region)
    {
        var clipped = region.Bounds & new Rect(0, 0, gray.Width, gray.Height);
        if (clipped.Width < 8 || clipped.Height < 8)
            return null;
        using var crop = new Mat(gray, clipped);
        foreach (int scale in new[] { 2, 3 })
        {
            if (!HasTime)
                return null;
            int margin = 12 * scale;
            using var resized = new Mat();
            using var padded = new Mat();
            using var binary = new Mat();
            using var paddedBinary = new Mat();
            Cv2.Resize(crop, resized, new Size(0, 0), scale, scale, InterpolationFlags.Cubic);
            Cv2.CopyMakeBorder(resized, padded, margin, margin, margin, margin, BorderTypes.Constant, Scalar.White);
            Cv2.Threshold(padded, paddedBinary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
            Cv2.Threshold(resized, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
            using var legacyOrder = new Mat();
            Cv2.CopyMakeBorder(binary, legacyOrder, margin, margin, margin, margin, BorderTypes.Constant, Scalar.White);
            var origin = frame.Gear.Location + clipped.Location;
            Point2f Convert(Point2f point) => new(origin.X + (point.X - margin) / scale, origin.Y + (point.Y - margin) / scale);
            var box = region.Corners ?? Corners(clipped);
            if (ReadTile(padded, "finder_gray", Convert, box, frame, roi) is { } grayQr)
                return grayQr;
            if (ReadTile(paddedBinary, "finder_otsu", Convert, box, frame, roi) is { } binQr)
                return binQr;
            if (ReadTile(legacyOrder, "finder_otsu", Convert, box, frame, roi) is { } contrastQr)
                return contrastQr;
        }

        if (HasTime && region.Corners is { Length: 4 } corners)
        {
            Point2f[] target = [new(30, 30), new(161, 30), new(161, 161), new(30, 161)];
            using var transform = Cv2.GetPerspectiveTransform(corners, target);
            using var square = new Mat();
            using var inverse = new Mat();
            Cv2.WarpPerspective(gray, square, transform, new Size(192, 192), InterpolationFlags.Cubic,
                BorderTypes.Constant, Scalar.White);
            foreach (var border in new Rect[] { new(0, 0, 192, 30), new(0, 162, 192, 30),
                new(0, 30, 30, 132), new(162, 30, 30, 132) })
            {
                using var edge = new Mat(square, border);
                edge.SetTo(Scalar.White);
            }
            Cv2.Invert(transform, inverse);
            Point2f Convert(Point2f point)
            {
                var mapped = Cv2.PerspectiveTransform([point], inverse)[0];
                return new Point2f(mapped.X + frame.Gear.X, mapped.Y + frame.Gear.Y);
            }
            return ReadTile(square, "finder_rectified", Convert, corners, frame, roi);
        }

        return null;
    }

    private QrCode? ReadTile(Mat tile, string method, Func<Point2f, Point2f> convert,
        Point2f[] estimate, QrCapture frame, Rect? roi)
    {
        if (!HasTime)
            return null;
        string text = readPrinted(tile);
        int? number = UpperQrReader.RegisteredNumber(text);
        Point2f[] points = [];
        if (number is not (>= 1 and <= 15))
        {
            if (!HasTime)
                return null;
            text = decoder.DetectAndDecode(tile, out points);
            number = UpperQrReader.RegisteredNumber(text);
            if (number is not (>= 1 and <= 15))
                return null;
        }
        else if (HasTime)
        {
            decoder.Detect(tile, out points);
        }

        var bounds = roi ?? new Rect(0, 0, frame.Frame.Width, frame.Frame.Height);
        var polygon = Array.ConvertAll(points, point => convert(point));
        if (!Valid(polygon))
            polygon = Array.ConvertAll(estimate, point => new Point2f(point.X + frame.Gear.X, point.Y + frame.Gear.Y));
        return Valid(polygon) ? new QrCode(text, number, "REGISTERED", polygon, method) : null;

        bool Valid(Point2f[] quad)
        {
            var relative = Array.ConvertAll(quad, point => new Point2f(point.X - bounds.X, point.Y - bounds.Y));
            if (!UpperQrReader.ValidPolygon(relative, bounds.Width, bounds.Height))
                return false;
            var center = new Point2f(quad.Average(point => point.X), quad.Average(point => point.Y));
            return frame.Contour is { Length: > 2 } contour
                ? Cv2.PointPolygonTest(contour, center, false) >= 0
                : center.X >= frame.Gear.Left && center.X < frame.Gear.Right &&
                    center.Y >= frame.Gear.Top && center.Y < frame.Gear.Bottom;
        }
    }

    private List<Finder> FindPatterns(Mat gray, Mat mask)
    {
        using var scaled = new Mat();
        using var allowed = new Mat();
        using var forbidden = new Mat();
        using var binary = new Mat();
        Cv2.Resize(gray, scaled, new Size(0, 0), FinderScale, FinderScale, InterpolationFlags.Cubic);
        Cv2.Resize(mask, allowed, scaled.Size(), interpolation: InterpolationFlags.Nearest);
        Cv2.BitwiseNot(allowed, forbidden);
        var found = new List<Finder>();
        foreach (int contrast in new[] { 4, 8, 13 })
        {
            foreach (int window in new[] { 21, 35, 49 })
            {
                if (!HasTime)
                    return Deduplicate(found);
                Cv2.AdaptiveThreshold(scaled, binary, 255, AdaptiveThresholdTypes.GaussianC,
                    ThresholdTypes.BinaryInv, window, contrast);
                binary.SetTo(Scalar.Black, forbidden);
                Cv2.FindContours(binary, out Point[][] contours, out HierarchyIndex[] tree,
                    RetrievalModes.Tree, ContourApproximationModes.ApproxSimple);
                for (int i = 0; i < tree.Length; i++)
                {
                    int inner = tree[i].Child;
                    if (inner < 0 || tree[inner].Child is < 0)
                        continue;
                    var outer = Cv2.MinAreaRect(contours[i]);
                    double side = Math.Min(outer.Size.Width, outer.Size.Height);
                    if (side is < 14 or > 73 || Math.Max(outer.Size.Width, outer.Size.Height) > 1.48 * side)
                        continue;
                    var ring = Cv2.MinAreaRect(contours[inner]);
                    var core = Cv2.MinAreaRect(contours[tree[inner].Child]);
                    double offset = Norm(outer.Center - core.Center);
                    if (Norm(outer.Center - ring.Center) > 0.18 * side || offset > 0.18 * side)
                        continue;
                    double outerArea = Area(outer.Size);
                    double ringRatio = Area(ring.Size) / outerArea;
                    double coreRatio = Area(core.Size) / outerArea;
                    if (ringRatio is < 0.22 or > 0.83 || coreRatio is < 0.055 or > 0.48)
                        continue;
                    double score = Math.Abs(ringRatio - 0.51) + Math.Abs(coreRatio - 0.18) + offset / side;
                    found.Add(new Finder(outer.Center * (1f / FinderScale),
                        (outer.Size.Width + outer.Size.Height) / (2 * FinderScale), score));
                }
            }
        }
        return Deduplicate(found);
    }

    private static List<Finder> Deduplicate(IEnumerable<Finder> found)
    {
        var distinct = new List<Finder>();
        foreach (var possible in found.OrderBy(item => item.Score))
        {
            if (distinct.Any(item => Norm(item.Center - possible.Center) <= 0.4 * Math.Min(item.Side, possible.Side)))
                continue;
            distinct.Add(possible);
            if (distinct.Count == 24)
                break;
        }
        return distinct;
    }

    private static IEnumerable<Region> FinderRegions(List<Finder> points)
    {
        var regions = new List<Region>();
        for (int i = 0; i < points.Count; i++)
        {
            var a = points[i];
            for (int j = i + 1; j < points.Count; j++)
            {
                var b = points[j];
                var u = b.Center - a.Center;
                double length = Norm(u);
                double side = (a.Side + b.Side) / 2;
                if (Math.Max(a.Side, b.Side) <= 1.45 * Math.Min(a.Side, b.Side) && length >= 1.65 * side && length <= 3.5 * side)
                {
                    regions.Add(FromFinders(a.Center, u, new Point2f(-u.Y, u.X), side, 0.9 + a.Score + b.Score));
                    regions.Add(FromFinders(a.Center, u, new Point2f(u.Y, -u.X), side, 0.9 + a.Score + b.Score));
                }
                for (int k = j + 1; k < points.Count; k++)
                {
                    var c = points[k];
                    TryTriangle(a, b, c);
                    TryTriangle(b, a, c);
                    TryTriangle(c, a, b);
                }
            }
            float radius = (float)(a.Side * 3.1);
            var corner = new Point2f(radius, radius);
            regions.Add(new Region(Bounds([a.Center - corner, a.Center + corner]), null, 2 + a.Score));
        }

        var distinct = new List<Region>();
        foreach (var possible in regions.OrderBy(region => region.Score))
        {
            var box = possible.Bounds;
            if (distinct.Any(item => Norm(new Point2f(box.X - item.Bounds.X, box.Y - item.Bounds.Y)) < 6 &&
                Norm(new Point2f(box.Right - item.Bounds.Right, box.Bottom - item.Bounds.Bottom)) < 6))
                continue;
            distinct.Add(possible);
            if (distinct.Count == 12)
                break;
        }
        return distinct;

        void TryTriangle(Finder a, Finder b, Finder c)
        {
            double minimum = Math.Min(a.Side, Math.Min(b.Side, c.Side));
            if (Math.Max(a.Side, Math.Max(b.Side, c.Side)) > 1.6 * minimum)
                return;
            double side = (a.Side + b.Side + c.Side) / 3;
            var u = b.Center - a.Center;
            var v = c.Center - a.Center;
            double ul = Norm(u), vl = Norm(v);
            if (Math.Min(ul, vl) < 1.45 * side || Math.Max(ul, vl) > 4.4 * side ||
                Math.Max(ul, vl) > 1.39 * Math.Min(ul, vl))
                return;
            double angle = Math.Abs(u.X * v.X + u.Y * v.Y) / (ul * vl);
            if (angle <= 0.28)
                regions.Add(FromFinders(a.Center, u, v, side,
                    (a.Score + b.Score + c.Score) / 3 + angle + 0.4 * Math.Abs(ul / vl - 1)));
        }
    }

    private static Region FromFinders(Point2f anchor, Point2f u, Point2f v, double side, double score)
    {
        var scan = Bounds([anchor, anchor + u, anchor + v, anchor + u + v], side);
        var du = u * (float)(0.60 * side / Norm(u));
        var dv = v * (float)(0.60 * side / Norm(v));
        Point2f[] corners = [anchor - du - dv, anchor + u + du - dv,
            anchor + u + v + du + dv, anchor + v - du + dv];
        if (u.X * v.Y - u.Y * v.X < 0)
            Array.Reverse(corners);
        return new Region(scan, corners, score);
    }

    private IEnumerable<Region> BrightRegions(Mat gray, Mat mask)
    {
        gray.GetArray(out byte[] shades);
        mask.GetArray(out byte[] included);
        var histogram = new int[256];
        for (int i = 0; i < shades.Length; i++)
            if (included[i] != 0)
                histogram[shades[i]]++;
        int total = histogram.Sum();
        if (total == 0)
            return [];

        int size = Math.Min(gray.Width, gray.Height);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        using var binary = new Mat();
        var possible = new List<(RotatedRect Shape, double Score)>();
        var thresholds = new[] { 0.64, 0.72, 0.80, 0.86, 0.90, 0.94, 0.97, 0.985 }
            .Select(rank => Math.Clamp(Percentile(histogram, total, rank) + 4, 75, 245)).Distinct();
        foreach (int threshold in thresholds)
        {
            if (!HasTime)
                break;
            Cv2.Threshold(gray, binary, threshold, 255, ThresholdTypes.Binary);
            Cv2.BitwiseAnd(binary, mask, binary);
            Cv2.MorphologyEx(binary, binary, MorphTypes.Close, kernel);
            Cv2.FindContours(binary, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var contour in contours)
            {
                var shape = Cv2.MinAreaRect(contour);
                var min = Math.Min(shape.Size.Width, shape.Size.Height);
                var max = Math.Max(shape.Size.Width, shape.Size.Height);
                if (min < 0.075 * size || max > 0.32 * size || min < 0.65 * max ||
                    Cv2.ContourArea(contour) < 0.35 * min * max)
                    continue;
                double radius = 0.14 * (min + max);
                var middle = Bounds([shape.Center], radius) & new Rect(0, 0, gray.Width, gray.Height);
                using var patch = new Mat(gray, middle);
                using var pixels = patch.Clone();
                pixels.GetArray(out byte[] values);
                Array.Sort(values);
                double contrast = values[(int)(0.86 * (values.Length - 1))] - values[(int)(0.14 * (values.Length - 1))];
                if (contrast >= 28)
                    possible.Add((shape, contrast * Math.Sqrt(min) * min / max));
            }
        }

        var regions = new List<Region>();
        var centers = new List<Point2f>();
        foreach (var candidate in possible.OrderByDescending(item => item.Score))
        {
            if (centers.Any(center => Norm(candidate.Shape.Center - center) < 12))
                continue;
            centers.Add(candidate.Shape.Center);
            var corners = candidate.Shape.Points();
            var box = Bounds(corners);
            int margin = Math.Max(8, (int)(0.23 * Math.Max(box.Width, box.Height)));
            regions.Add(new Region(Bounds(corners, Math.Max(3, margin - 8)), corners, 0));
            regions.Add(new Region(Bounds(corners, margin), corners, 0));
            if (centers.Count == 2)
                break;
        }
        return regions;
    }

    private static int Percentile(int[] histogram, int total, double rank)
    {
        int index = (int)((total - 1) * rank);
        for (int i = 0; i < histogram.Length; i++)
        {
            index -= histogram[i];
            if (index < 0)
                return i;
        }
        return 255;
    }

    private static double Norm(Point2f point) => Math.Sqrt(point.X * point.X + point.Y * point.Y);
    private static double Area(Size2f size) => size.Width * size.Height;

    private static Rect Bounds(Point2f[] points, double margin = 0)
    {
        int x = (int)Math.Floor(points.Min(point => point.X) - margin);
        int y = (int)Math.Floor(points.Min(point => point.Y) - margin);
        int right = (int)Math.Ceiling(points.Max(point => point.X) + margin);
        int bottom = (int)Math.Ceiling(points.Max(point => point.Y) + margin);
        return new Rect(x, y, right - x, bottom - y);
    }

    private static Point2f[] Corners(Rect bounds) =>
        [new(bounds.Left, bounds.Top), new(bounds.Right - 1, bounds.Top),
            new(bounds.Right - 1, bounds.Bottom - 1), new(bounds.Left, bounds.Bottom - 1)];

    private sealed record Finder(Point2f Center, double Side, double Score);
    private sealed record Region(Rect Bounds, Point2f[]? Corners, double Score);
}
