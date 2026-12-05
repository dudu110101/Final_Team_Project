namespace VisionCell.Cam2Inspection;

public sealed class ThicknessVerdict
{
    private const double AgreementTolerancePixels = 4;
    private readonly (decimal Pixels, decimal Millimeters)[] _points;
    private readonly decimal _lower;
    private readonly decimal _upper;

    public ThicknessVerdict(IEnumerable<(decimal Pixels, decimal Millimeters)> points, decimal lower, decimal upper)
    {
        _points = points.ToArray();
        _lower = lower;
        _upper = upper;
        if (_points is not [var first, var middle, var last])
            throw new ArgumentException("유효한 두께 보정점 3개와 높이 판정 기준이 필요합니다.", nameof(points));
        if (!(0 < first.Pixels && first.Pixels < middle.Pixels && middle.Pixels < last.Pixels &&
              0 < first.Millimeters && first.Millimeters < lower && lower < middle.Millimeters &&
              middle.Millimeters < upper && upper < last.Millimeters))
            throw new ArgumentException("두께 보정점과 판정 기준을 오름차순으로 설정하세요.", nameof(points));
    }

    public (double? Millimeters, string Label) Evaluate(double? pixels)
    {
        if (pixels is null)
            return (null, "FAIL");
        // Python converts the shortest round-trip representation to Decimal before interpolation.
        decimal value = decimal.Parse(pixels.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
        var (x0, y0) = value <= _points[1].Pixels ? _points[0] : _points[1];
        var (x1, y1) = value <= _points[1].Pixels ? _points[1] : _points[2];
        decimal mm = y0 + (value - x0) * (y1 - y0) / (x1 - x0);
        return ((double)mm, mm <= _lower ? "THIN" : mm > _upper ? "THICK" : "NORMAL");
    }

    public static (double? Pixels, int Agreement) Summarize(IReadOnlyList<double> values)
    {
        if (values.Count < 3)
            return (null, values.Count);
        double center = Statistics.Median(values);
        var agreeing = values.Where(value => Math.Abs(value - center) <= AgreementTolerancePixels).ToArray();
        return agreeing.Length < Math.Max(3, 0.6 * values.Count)
            ? (null, agreeing.Length)
            : (Statistics.Median(agreeing), agreeing.Length);
    }

    internal static (double? Pixels, int Agreement, ThicknessSampleSource Source) SummarizePass(
        IReadOnlyList<double> samples, IReadOnlyList<double> centered, IReadOnlyList<double> nearCenter)
    {
        var centralResult = Summarize(centered);
        if (centralResult.Pixels is not null)
            return (centralResult.Pixels, centralResult.Agreement, ThicknessSampleSource.Center);

        var overall = Summarize(samples);
        if (overall.Pixels is null && centered.Count is 1 or 2)
        {
            var recovery = Summarize(nearCenter);
            if (recovery.Pixels is double pixels && centered.All(value => Math.Abs(pixels - value) <= AgreementTolerancePixels))
                return (pixels, recovery.Agreement, ThicknessSampleSource.NearCenter);
        }
        return (overall.Pixels, overall.Agreement, ThicknessSampleSource.All);
    }
}

internal enum ThicknessSampleSource { All, Center, NearCenter }

public sealed record SidePass(double StartedAt, double EndedAt, int Frames, double? HeightPixels);

public sealed class ConveyorPassTracker(int left, int width)
{
    private readonly List<(double Height, int Columns, bool Preferred)> _samples = [];
    private double _lastSeen;
    private double? _lastCenter;
    private int _absent;
    public bool Active => _samples.Count > 0;
    public double? ActiveSince { get; private set; }

    public bool EndsBeforeEntry(double? center, double now) =>
        Active && center is { } x && _lastCenter is { } previous &&
        ((x <= left + 0.25 * width && previous - x >= 0.18 * width) ||
            (_absent > 0 && now - _lastSeen >= 1.65));

    public SidePass? Update(double? height, int columns, double now, bool preferred, double? center)
    {
        if (height is { } pixels)
        {
            ActiveSince ??= now;
            _lastSeen = now;
            _lastCenter = center;
            _absent = 0;
            _samples.Add((pixels, columns, preferred));
            return null;
        }
        if (!Active)
            return null;
        _absent++;
        if (_lastCenter < left + 0.80 * width && now - _lastSeen < 1.65)
            return null;
        return _absent >= 4 ? Finish() : null;
    }

    public SidePass Finish()
    {
        if (ActiveSince is not { } start)
            throw new InvalidOperationException("There is no active pass.");
        double? height = null;
        if (_samples.Count >= 3)
        {
            var preferred = _samples.Where(sample => sample.Preferred).Select(sample => sample.Height).ToArray();
            if (preferred.Length >= 3)
                height = Statistics.Median(preferred);
            else
            {
                double cutoff = 0.8 * _samples.Max(sample => sample.Columns);
                height = Statistics.Median(_samples.Where(sample => sample.Columns >= cutoff).Select(sample => sample.Height));
            }
        }
        var pass = new SidePass(start, _lastSeen, _samples.Count, height);
        _samples.Clear();
        ActiveSince = null;
        _absent = 0;
        _lastCenter = null;
        return pass;
    }
}

internal static class Statistics
{
    internal static double Median(IEnumerable<double> values)
    {
        var sorted = values.ToArray();
        Array.Sort(sorted);
        return PercentileOfSorted(sorted, 0.5);
    }

    internal static double PercentileOfSorted(ReadOnlySpan<double> sorted, double fraction)
    {
        double index = fraction * (sorted.Length - 1);
        int lower = (int)index;
        int upper = (int)Math.Ceiling(index);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (index - lower);
    }
}
