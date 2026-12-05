using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

public sealed record GearHole(Point2d Center, double Diameter, double[] EllipseAxes, double Circularity, Point[] Contour);

public sealed record GearOutline(Point[] Contour, Point2f Center, float Radius, Rect Bounds,
    IReadOnlyList<GearHole> Holes, ToothDetection? Teeth, double Threshold);

public sealed record ToothDetection(int? Count, int? CandidateCount, string Status, string Reason,
    int[]? Counts = null, Point2d? Center = null, Point2d[]? Tips = null,
    int? RawCount = null, int[]? RawCounts = null, Point2d[]? RejectedTips = null);

public static class UpperGearGeometry
{
    public static (GearOutline? Outline, string Error) Measure(
        Mat frame, Rect? roi = null, bool presenceOnly = false, bool filterToothValleys = false)
    {
        using var crop = roi is { } region ? new Mat(frame, region) : null;
        using var gray = new Mat();
        Cv2.CvtColor(crop ?? frame, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.GaussianBlur(gray, gray, new Size(5, 5), 0);
        using var binary = new Mat();
        double threshold = Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        Cv2.FindContours(binary, out Point[][] contours, out HierarchyIndex[] hierarchy,
            RetrievalModes.CComp, ContourApproximationModes.ApproxNone);
        if (hierarchy.Length == 0)
            return (null, "외곽을 찾지 못했습니다.");

        int selected = -1;
        double largest = 0;
        bool clipped = false;
        for (int i = 0; i < contours.Length; i++)
        {
            if (hierarchy[i].Parent != -1)
                continue;
            double area = Cv2.ContourArea(contours[i]);
            if (area < 1000)
                continue;
            var bounds = Cv2.BoundingRect(contours[i]);
            if (roi is not null && bounds.Width >= gray.Width - 2 && bounds.Height >= gray.Height - 2)
                continue;
            if (bounds.X <= 1 || bounds.Y <= 1 || bounds.Right >= gray.Width - 1 || bounds.Bottom >= gray.Height - 1)
            {
                clipped = true;
                continue;
            }
            if (Math.Min(bounds.Width, bounds.Height) >= 40 && area > largest)
            {
                largest = area;
                selected = i;
            }
        }
        if (selected < 0)
            return (null, clipped ? "외곽이 화면 경계에 닿았거나 물체와 배경이 연결됐습니다." : "유효한 기어 외곽이 없습니다.");

        var offset = roi?.Location ?? new Point();
        var contour = Shift(contours[selected], offset);
        var box = Cv2.BoundingRect(contour);
        Cv2.MinEnclosingCircle(contour, out var center, out float radius);
        if (presenceOnly)
            return (new GearOutline(contour, center, radius, box, [], null, threshold), "");

        var holes = new List<GearHole>();
        for (int child = hierarchy[selected].Child; child >= 0; child = hierarchy[child].Next)
        {
            var hole = Shift(contours[child], offset);
            double area = Cv2.ContourArea(hole);
            double perimeter = Cv2.ArcLength(hole, true);
            double circularity = perimeter > 0 ? Math.Min(1, 4 * Math.PI * area / (perimeter * perimeter)) : 0;
            var moments = Cv2.Moments(hole);
            if (area < 80 || circularity < 0.5 || moments.M00 == 0)
                continue;
            double x = moments.M10 / moments.M00;
            double y = moments.M01 / moments.M00;
            if (Distance(x - center.X, y - center.Y) >= radius * 0.3)
                continue;
            var axes = hole.Length >= 5 ? Cv2.FitEllipse(hole).Size : new Size2f();
            holes.Add(new GearHole(new Point2d(Math.Round(x, 2), Math.Round(y, 2)),
                Math.Round(((double)axes.Width + axes.Height) / 2, 2),
                [Math.Round(Math.Min(axes.Width, axes.Height), 2), Math.Round(Math.Max(axes.Width, axes.Height), 2)],
                Math.Round(circularity, 3), hole));
        }
        return (new GearOutline(contour, center, radius, box, holes, CountTeeth(contour, filterToothValleys), threshold), "");
    }

    public static ToothDetection CountTeeth(Point[] contour, bool filterValleys)
    {
        const int length = 2048;
        var unavailable = new ToothDetection(null, null, "UNAVAILABLE", "not_circular_gear");
        var bounds = Cv2.BoundingRect(contour);
        var moments = Cv2.Moments(contour);
        if (moments.M00 == 0 || (double)Math.Min(bounds.Width, bounds.Height) / Math.Max(bounds.Width, bounds.Height) < 0.85)
            return unavailable;
        double x = moments.M10 / moments.M00;
        double y = moments.M01 / moments.M00;
        double[] signal = RadialSignal(contour, x, y, length);
        double radius = Statistics.Median(signal);
        using var input = new Mat(1, length, MatType.CV_64FC1);
        double mean = signal.Average();
        input.SetArray(signal.Select(value => value - mean).ToArray());
        using var spectrum = new Mat();
        Cv2.Dft(input, spectrum, DftFlags.ComplexOutput);
        double[] powers = Enumerable.Range(0, 121).Select(i =>
        {
            var vector = spectrum.At<Vec2d>(0, i);
            return Distance(vector.Item0, vector.Item1);
        }).ToArray();
        int dominant = Enumerable.Range(6, 115).MaxBy(i => powers[i]);
        if (powers[dominant] < Math.Max(0.4 * powers.Skip(1).Take(5).Max(), radius * length * 0.001))
            return unavailable;

        double pitch = (double)length / dominant;
        int[] counts = new int[3];
        int[] rawCounts = new int[3];
        int[] selected = [];
        var rejected = new SortedSet<int>();
        double[] smoothing = [0.035, 0.06, 0.09];
        for (int i = 0; i < smoothing.Length; i++)
        {
            selected = FindPeaks(signal, pitch, smoothing[i], radius);
            rawCounts[i] = selected.Length;
            if (filterValleys)
                selected = RejectValleys(selected, signal, rejected);
            counts[i] = selected.Length;
        }

        Point2d Tip(int i)
        {
            double angle = i * (2 * Math.PI) / length;
            return new Point2d(Math.Round(x + signal[i] * Math.Cos(angle), 2),
                Math.Round(y + signal[i] * Math.Sin(angle), 2));
        }

        bool stable = IsStable(counts);
        return new ToothDetection(stable ? counts[0] : null, counts[^1], stable ? "EXPERIMENTAL" : "UNSTABLE",
            "requires_real_gear_validation", counts, new Point2d(Math.Round(x, 2), Math.Round(y, 2)),
            selected.Select(Tip).ToArray(), filterValleys && IsStable(rawCounts) ? rawCounts[0] : null,
            filterValleys ? rawCounts : null, filterValleys ? rejected.Select(Tip).ToArray() : null);
    }

    private static double[] RadialSignal(Point[] contour, double centerX, double centerY, int length)
    {
        const double period = 2 * Math.PI;
        var outer = new SortedDictionary<double, double>();
        foreach (var point in contour)
        {
            double x = point.X - centerX;
            double y = point.Y - centerY;
            double theta = Math.Atan2(y, x);
            if (theta < 0)
                theta += period;
            outer[theta] = Math.Max(outer.GetValueOrDefault(theta), Distance(x, y));
        }
        var samples = outer.ToArray();
        var signal = new double[length];
        int next = 0;
        for (int i = 0; i < length; i++)
        {
            double angle = i * period / length;
            while (next < samples.Length && samples[next].Key < angle)
                next++;
            var previousSample = next == 0 ? samples[^1] : samples[next - 1];
            var nextSample = next == samples.Length ? samples[0] : samples[next];
            double previousAngle = previousSample.Key - (next == 0 ? period : 0);
            double nextAngle = nextSample.Key + (next == samples.Length ? period : 0);
            double fraction = (angle - previousAngle) / (nextAngle - previousAngle);
            signal[i] = previousSample.Value + (nextSample.Value - previousSample.Value) * fraction;
        }
        return signal;
    }

    private static int[] FindPeaks(double[] signal, double pitch, double factor, double radius)
    {
        int length = signal.Length;
        int kernel = Math.Max(3, (int)(pitch * factor) | 1);
        int span = Math.Max(2, (int)Math.Round(pitch * 0.40));
        var smooth = new double[length];
        for (int i = 0; i < length; i++)
        {
            for (int step = -kernel / 2; step <= kernel / 2; step++)
                smooth[i] += signal[(i + step + length) % length] / kernel;
        }
        var peaks = new List<(int Index, double Prominence)>();
        for (int i = 0; i < length; i++)
        {
            if (smooth[i] < smooth[(i + length - 1) % length] || smooth[i] <= smooth[(i + 1) % length])
                continue;
            double left = smooth[i];
            double right = smooth[i];
            for (int step = 1; step <= span; step++)
            {
                left = Math.Min(left, smooth[(i - step + length) % length]);
                right = Math.Min(right, smooth[(i + step) % length]);
            }
            double prominence = smooth[i] - Math.Max(left, right);
            if (prominence >= Math.Max(1.5, radius * 0.012))
                peaks.Add((i, prominence));
        }
        var accepted = new List<int>();
        foreach (var peak in peaks.OrderByDescending(item => item.Prominence))
        {
            if (accepted.All(i => Math.Min(Math.Abs(peak.Index - i), length - Math.Abs(peak.Index - i)) >= pitch * 0.45))
                accepted.Add(peak.Index);
        }
        accepted.Sort();
        return accepted.ToArray();
    }

    private static int[] RejectValleys(int[] peaks, double[] signal, SortedSet<int> rejected)
    {
        if (peaks.Length < 7)
            return peaks;
        double radius = Statistics.Median(peaks.Select(i => signal[i]));
        var gaps = peaks.Select((peak, i) => i + 1 < peaks.Length ? peaks[i + 1] - peak : peaks[0] + signal.Length - peak).ToArray();
        double pitch = Statistics.Median(gaps.Select(gap => (double)gap));
        var removed = new HashSet<int>();
        for (int i = 0; i < peaks.Length; i++)
        {
            int before = gaps[(i + gaps.Length - 1) % gaps.Length];
            int after = gaps[i];
            if (signal[peaks[i]] < 0.90 * radius && before < 0.75 * pitch && after < 0.75 * pitch &&
                before + after >= 0.75 * pitch && before + after <= 1.25 * pitch)
                removed.Add(peaks[i]);
        }
        if (peaks.Length - removed.Count < 6)
            return peaks;
        rejected.UnionWith(removed);
        return peaks.Where(peak => !removed.Contains(peak)).ToArray();
    }

    private static bool IsStable(int[] counts) => counts[0] is >= 6 and <= 120 && counts.All(count => count == counts[0]);
    private static Point[] Shift(Point[] contour, Point offset) => contour.Select(point => new Point(point.X + offset.X, point.Y + offset.Y)).ToArray();
    private static double Distance(double x, double y) => Math.Sqrt(x * x + y * y);
}
