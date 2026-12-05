using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

public sealed record SideTopEdge(double Top, double Height, int Columns, double Spread, double Contrast,
    int TouchTop, int Left, int Right, string BaselineMode, Point BaselineLeft, Point BaselineRight, bool BackgroundUsed)
{
    public double Center => (Left + Right) / 2.0;
    public bool Preferred => Center is >= 550 and <= 780 && Right - Left >= 160 && Spread <= 5;
    internal (int Left, int Right) ObjectBounds { get; init; }
}

public sealed record SidePassResult(SidePass Observation, double? ThicknessPixels, int AgreementFrames,
    double? HeightMillimeters, string? Label, IReadOnlyList<double> ThicknessSamples)
{
    internal IReadOnlyList<double> CenteredThicknessSamples { get; init; } = [];
    internal IReadOnlyList<double> NearCenterThicknessSamples { get; init; } = [];
    internal ThicknessSampleSource SampleSource { get; init; }
}

public sealed record SideFrameResult(SideTopEdge? Top, SideEdgePair? Edges, SidePassResult? CompletedPass, double? ActiveSince)
{
    // A detection that was set aside as not being a gear, and why ("belt_line" or "right_edge_slice").
    public SideTopEdge? IgnoredTop { get; init; }
    public string? IgnoredReason { get; init; }
}

public sealed class SideInspection
{
    private const double NearCenterTolerance = 0.22;
    private const double RightEdgeSliceStart = 0.85;
    private readonly SideCalibration _calibration;
    private readonly ConveyorPassTracker _tracker;
    private readonly BeltContactLine _belt;
    private readonly Rect _region;
    private readonly List<double> _thickness = [];
    private readonly List<double> _centeredThickness = [];
    private readonly List<double> _nearCenterThickness = [];
    private double? _topHint;

    public SideInspection(SideCalibration calibration)
    {
        _calibration = calibration;
        _tracker = new ConveyorPassTracker(calibration.Roi.Left, calibration.Roi.Width);
        _belt = calibration.Contact ?? new BeltContactLine(calibration.Roi, calibration.Height, calibration.BaselineY);
        int bottom = Math.Min(calibration.BaselineY, calibration.Roi.Bottom);
        _region = new Rect(calibration.Roi.Left, calibration.Roi.Top, calibration.Roi.Width, bottom - calibration.Roi.Top);
    }

    public SideFrameResult Inspect(Mat gray, double monotonicTime)
    {
        var pixels = ReadGray(gray);
        var detected = Detect(gray, pixels);
        string? ignored = detected is null ? null : IgnoreReason(detected);
        // An ignored frame counts as an empty frame for pass tracking and is not measured.
        var sample = ignored is null ? detected : null;
        SidePassResult? completed = _tracker.EndsBeforeEntry(sample?.Center, monotonicTime) ? Publish(_tracker.Finish()) : null;
        var pass = _tracker.Update(sample?.Height, sample?.Columns ?? 0, monotonicTime, sample?.Preferred == true, sample?.Center);
        var measurement = _tracker.Active && ignored is null ? MeasureCurrentGear(gray, pixels, sample) : null;
        if (measurement is { } accepted)
        {
            _thickness.Add(accepted.Pair.ThicknessPixels);
            if (accepted.Body.IsCentered(_calibration.Roi))
                _centeredThickness.Add(accepted.Pair.ThicknessPixels);
            if (accepted.Body.IsCentered(_calibration.Roi, NearCenterTolerance))
                _nearCenterThickness.Add(accepted.Pair.ThicknessPixels);
        }
        if (pass is not null)
            completed = Publish(pass);
        return new SideFrameResult(sample, measurement?.Pair, completed, _tracker.ActiveSince)
        {
            IgnoredTop = ignored is null ? null : detected,
            IgnoredReason = ignored
        };
    }

    // The belt's far edge can show up as a wide, low line when its brightness is uneven, and a gear that has
    // already passed leaves a narrow slice at the right border. Neither is a gear entering the view.
    internal string? IgnoreReason(SideTopEdge top)
    {
        if (top.Height < _calibration.MinimumGearHeightPixels)
            return "belt_line";
        if (top.Left >= _calibration.Roi.Left + RightEdgeSliceStart * _calibration.Roi.Width)
            return "right_edge_slice";
        return null;
    }

    private (SideEdgePair Pair, SideGearBody Body)? MeasureCurrentGear(Mat gray, byte[] pixels, SideTopEdge? sample)
    {
        var roi = _calibration.Roi;
        double? top = sample?.Top ?? _topHint;
        if (_topHint is { } last && top is { } next && Math.Abs(next - last) > 22)
            top = last;
        if (top is not double hint)
            return null;

        var body = SideGearBody.Find(pixels, gray.Width, gray.Height, roi, hint);
        if (body is null)
            return null;

        double left = body.Left, right = body.Right;
        if (sample is not null && Math.Abs(sample.Top - hint) <= 12)
        {
            double inset = 0.20 * (sample.Right - sample.Left);
            int innerLeft = Math.Max(sample.Left, body.Left);
            int innerRight = Math.Min(sample.Right, body.Right);
            if (sample.Right - sample.Left >= 0.19 * roi.Width &&
                sample.Left + inset >= body.Left && sample.Right - inset <= body.Right)
            {
                left = sample.Left;
                right = sample.Right;
            }
            else if (innerRight - innerLeft >= 0.19 * roi.Width)
            {
                left = innerLeft;
                right = innerRight;
            }
        }
        // Allow a clipped gear to contribute when its visible interior is still wide enough.
        left = Math.Max(left, roi.Left + 2);
        right = Math.Min(right, roi.Right - 3);
        var beltEdge = _belt.FindExposedEdge(pixels, gray.Width, body.Left, body.Right);
        if (beltEdge is null || right - left < 0.16 * roi.Width)
            return null;

        var pair = SideEdgePair.Measure(gray, roi, _calibration.BaselineY, hint, left, right, beltEdge);
        if (pair is null || !body.Supports(pixels, gray.Width, roi, pair))
            return null;
        _topHint = Statistics.Median(pair.Edges.Select(edge => (double)edge.Top));
        return (pair, body);
    }

    public SideTopEdge? Detect(Mat gray) => Detect(gray, ReadGray(gray));

    private byte[] ReadGray(Mat gray)
    {
        if (gray.Width != _calibration.Width || gray.Height != _calibration.Height || gray.Type() != MatType.CV_8UC1)
            throw new ArgumentException($"측면 보정 해상도 {_calibration.Width}×{_calibration.Height}의 흑백 영상이 필요합니다.", nameof(gray));
        gray.GetArray(out byte[] pixels);
        return pixels;
    }

    private SideTopEdge? Detect(Mat gray, byte[] pixels)
    {
        int width = _region.Width;
        int height = _region.Height;
        using var raw = new Mat(gray, _region);
        using var floatImage = new Mat();
        raw.ConvertTo(floatImage, MatType.CV_32FC1);
        using var smoothed = new Mat();
        Cv2.GaussianBlur(floatImage, smoothed, new Size(0, 0), 1.2);
        smoothed.GetArray(out float[] blurred);

        bool useReference = _calibration.Reference is { } reference && HasMatchingLighting(pixels, reference, gray.Width, gray.Height);
        var background = useReference ? _calibration.Background : null;
        var residual = new double[blurred.Length];
        if (background is { } bounds)
        {
            for (int i = 0; i < residual.Length; i++)
                residual[i] = Math.Max(0, Math.Max(bounds.Low[i] - blurred[i], blurred[i] - bounds.High[i]));
        }
        else if (useReference)
        {
            using var referenceCrop = new Mat(height, width, MatType.CV_32FC1);
            var referenceValues = new float[width * height];
            for (int row = 0; row < height; row++)
                Array.Copy(_calibration.Reference!, (row + _region.Top) * gray.Width + _region.Left, referenceValues, row * width, width);
            referenceCrop.SetArray(referenceValues);
            Cv2.GaussianBlur(referenceCrop, referenceCrop, new Size(0, 0), 1.2);
            referenceCrop.GetArray(out referenceValues);
            for (int i = 0; i < residual.Length; i++)
                residual[i] = Math.Abs(blurred[i] - referenceValues[i]);
        }
        else
        {
            var line = new double[width];
            for (int row = 0; row < height; row++)
            {
                int start = row * width;
                for (int column = 0; column < width; column++)
                    line[column] = blurred[start + column];
                Array.Sort(line);
                double baseline = Statistics.PercentileOfSorted(line, 0.10);
                for (int column = 0; column < width; column++)
                    residual[start + column] = Math.Max(0, blurred[start + column] - baseline);
            }
        }
        // NumPy's 99.5th percentile uses linear interpolation.
        var sorted = (double[])residual.Clone();
        Array.Sort(sorted);
        if (Statistics.PercentileOfSorted(sorted, 0.995) < 15)
            return null;

        using var residual8 = new Mat(height, width, MatType.CV_8UC1);
        residual8.SetArray(residual.Select(value => (byte)Math.Clamp(value, 0, 255)).ToArray());
        using var mask = new Mat();
        double threshold = Cv2.Threshold(residual8, mask, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        if (threshold < 9)
            Cv2.Threshold(residual8, mask, 9, 255, ThresholdTypes.Binary);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel);
        mask.GetArray(out byte[] foreground);
        int[] first = FirstSolidRows(foreground, width, height);
        int[] columns = Enumerable.Range(0, first.Length).Where(column => first[column] >= 0).ToArray();
        if (columns.Length < 10)
            return null;
        int span = columns[^1] - columns[0];
        int low = (int)(columns[0] + span * (1 - 0.6) / 2);
        int high = (int)(columns[^1] - span * (1 - 0.6) / 2);

        var edges = new List<double>();
        var measuredColumns = new List<int>();
        var contrasts = new List<double>();
        int touches = 0;
        for (int column = low; column <= high; column++)
        {
            int y = first[column];
            if (y < 0)
                continue;
            if (y < 2)
            {
                touches++;
                continue;
            }
            var crossing = FindCrossing(pixels, gray.Width, column, y);
            if (crossing is not { } edge)
                continue;
            edges.Add(edge.Y);
            measuredColumns.Add(_region.Left + column);
            contrasts.Add(edge.Contrast);
        }
        if (edges.Count < 20 || touches > 5)
            return null;

        double top = Statistics.Median(edges);
        double measuredHeight = _calibration.BaselineY - top;
        int left = _region.Left + low;
        int right = _region.Left + high;
        var baselineLeft = new Point(left, _calibration.BaselineY);
        var baselineRight = new Point(right, _calibration.BaselineY);
        string baselineMode = "fixed";
        if (_calibration.Contact is { } contact)
        {
            var baseline = contact.Sample(pixels, gray.Width, _region.Left + columns[0], _region.Left + columns[^1],
                measuredColumns.Append(left).Append(right));
            if (baseline.Mode == "live" || useReference)
            {
                measuredHeight = Statistics.Median(edges.Select((edge, index) => baseline.Line[index] - edge));
                baselineMode = baseline.Mode;
                baselineLeft.Y = (int)Math.Round(baseline.Line[^2]);
                baselineRight.Y = (int)Math.Round(baseline.Line[^1]);
            }
        }
        if (!_calibration.HasObject(measuredHeight))
            return null;
        return new SideTopEdge(top, measuredHeight, edges.Count, Statistics.Median(edges.Select(edge => Math.Abs(edge - top))) * 1.4826,
            Statistics.Median(contrasts), touches, left, right, baselineMode, baselineLeft, baselineRight, background is not null)
        {
            ObjectBounds = (_region.Left + columns[0], _region.Left + columns[^1])
        };
    }

    private SidePassResult Publish(SidePass pass)
    {
        var samples = _thickness.ToArray();
        var centeredSamples = _centeredThickness.ToArray();
        var nearCenterSamples = _nearCenterThickness.ToArray();
        var (pixels, agreement, source) = ThicknessVerdict.SummarizePass(samples, centeredSamples, nearCenterSamples);
        var (mm, label) = _calibration.Thickness.Evaluate(pixels);
        _thickness.Clear();
        _centeredThickness.Clear();
        _nearCenterThickness.Clear();
        _topHint = null;
        return new SidePassResult(pass, pixels, agreement, mm, pass.HeightPixels is null && pixels is null ? null : label, samples)
        {
            CenteredThicknessSamples = centeredSamples,
            NearCenterThicknessSamples = nearCenterSamples,
            SampleSource = source
        };
    }

    private (double Y, double Contrast)? FindCrossing(byte[] pixels, int width, int column, int firstRow)
    {
        int start = Math.Max(0, firstRow - 10);
        int end = Math.Min(_region.Height, firstRow + 11);
        int firstColumn = Math.Max(0, column - 2);
        int lastColumn = Math.Min(_region.Width - 1, column + 2);
        var profile = new double[end - start];
        for (int i = 0; i < profile.Length; i++)
        {
            int offset = (_region.Top + start + i) * width + _region.Left;
            int total = 0;
            for (int x = firstColumn; x <= lastColumn; x++)
                total += pixels[offset + x];
            profile[i] = (float)total / (lastColumn - firstColumn + 1);
        }
        int count = Math.Max(2, profile.Length / 4);
        float background = (float)Statistics.Median(profile.Take(count));
        float foreground = (float)Statistics.Median(profile.TakeLast(count));
        float contrast = Math.Abs(foreground - background);
        if (contrast < 15)
            return null;
        float midpoint = (background + foreground) / 2;
        int polarity = Math.Sign(foreground - background);
        float previous = ((float)profile[0] - midpoint) * polarity;
        if (previous >= 0)
            return null;
        for (int i = 1; i < profile.Length; i++)
        {
            float next = ((float)profile[i] - midpoint) * polarity;
            if (next >= 0)
                return (_region.Top + start + i - 1 + (double)(-previous / (next - previous)), contrast);
            previous = next;
        }
        return null;
    }

    private static int[] FirstSolidRows(byte[] mask, int width, int height)
    {
        int window = Math.Clamp(height - 1, 3, 15);
        int minimum = (int)Math.Ceiling(window * 0.8);
        var rows = Enumerable.Repeat(-1, width).ToArray();
        for (int column = 0; column < width; column++)
        {
            int filled = 0;
            for (int y = 0; y < height; y++)
            {
                if (mask[y * width + column] != 0)
                    filled++;
                if (y >= window && mask[(y - window) * width + column] != 0)
                    filled--;
                if (y >= window - 1 && filled >= minimum)
                {
                    rows[column] = y - window + 1;
                    break;
                }
            }
        }
        return rows;
    }

    private static bool HasMatchingLighting(byte[] pixels, float[] reference, int width, int height)
    {
        var differences = new List<double>();
        for (int y = 0; y < height; y += 8)
            for (int x = 0; x < width; x += 8)
            {
                int offset = y * width + x;
                differences.Add(Math.Abs(pixels[offset] - reference[offset]));
            }
        return Statistics.Median(differences) <= 12;
    }
}
