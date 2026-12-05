using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

internal sealed class BeltContactLine
{
    private const int BlockWidth = 24;
    private const int ExposedSearchRadius = 16;
    private const double ObjectGuard = BlockWidth / 2.0 + 8;
    private readonly int _left;
    private readonly double[] _centers;
    private readonly int _low;
    private readonly int _high;
    private readonly int _height;
    private readonly int _baseline;
    private readonly double _center;
    private double _intercept;
    private double _slope;

    internal BeltContactLine(Rect roi, int height, int baseline)
    {
        _left = roi.Left;
        int count = roi.Width / BlockWidth;
        _centers = Enumerable.Range(0, count).Select(i => _left + (i + 0.5) * BlockWidth).ToArray();
        _low = Math.Max(2, baseline - 10);
        _high = Math.Min(height - 3, baseline + 10);
        _height = height;
        _baseline = baseline;
        _center = _left + count * BlockWidth / 2.0;
        _intercept = baseline;
    }

    internal static BeltContactLine? Create(float[] reference, int width, int height, Rect roi, int baseline)
    {
        var model = new BeltContactLine(roi, height, baseline);
        if (model._centers.Length < 6 || model._high - model._low < 2)
            return null;
        var points = model.ReadEdges((x, y) => reference[y * width + x], null);
        int minimum = Math.Max(6, (model._centers.Length + 1) / 2);
        if (points.Count < minimum)
            return null;
        var slopes = new List<double>();
        for (int i = 0; i < points.Count; i++)
            for (int j = i + 1; j < points.Count; j++)
                if (points[j].X - points[i].X >= BlockWidth * 2)
                    slopes.Add((points[j].Y - points[i].Y) / (points[j].X - points[i].X));
        model._slope = Statistics.Median(slopes);
        model._intercept = Statistics.Median(points.Select(point => point.Y - model._slope * (point.X - model._center)));
        var inliers = points.Where(point => Math.Abs(point.Y - model.Expected(point.X)) <= 2.5).ToArray();
        return inliers.Length >= minimum && inliers[^1].X - inliers[0].X >= model._centers.Length * BlockWidth / 2.0 &&
            Math.Abs(model._slope) <= 0.04 ? model : null;
    }

    internal (double[] Line, string Mode) Sample(byte[] gray, int width, int objectLeft, int objectRight, IEnumerable<int> columns)
    {
        var points = ReadEdges((x, y) => gray[y * width + x], Expected);
        var left = points.Where(point => point.X + ObjectGuard < objectLeft).Select(point => point.Y - Expected(point.X)).ToArray();
        var right = points.Where(point => point.X - ObjectGuard > objectRight).Select(point => point.Y - Expected(point.X)).ToArray();
        string mode = "reference";
        double shift = 0;
        if (left.Length >= 3 && right.Length >= 3)
        {
            double lm = Statistics.Median(left);
            double rm = Statistics.Median(right);
            if (Math.Abs(lm - rm) <= 2 && Statistics.Median(left.Select(value => Math.Abs(value - lm))) <= 1.5 &&
                Statistics.Median(right.Select(value => Math.Abs(value - rm))) <= 1.5)
            {
                mode = "live";
                shift = (lm + rm) / 2;
            }
        }
        return (columns.Select(column => _baseline + _slope * (column - _center) + shift).ToArray(), mode);
    }

    internal Func<int, double>? FindExposedEdge(byte[] gray, int width, int objectLeft, int objectRight)
    {
        int low = Math.Max(2, (int)Math.Floor(Math.Min(Expected(_left), Expected(_left + _centers.Length * BlockWidth)))
            - ExposedSearchRadius);
        int high = Math.Min(_height - 3, (int)Math.Ceiling(Math.Max(Expected(_left), Expected(_left + _centers.Length * BlockWidth)))
            + ExposedSearchRadius);
        var points = ReadEdges((x, y) => gray[y * width + x], Expected, low, high, ExposedSearchRadius,
            x => x + ObjectGuard < objectLeft || x - ObjectGuard > objectRight);
        var left = SupportedSide(points.Where(point => point.X + ObjectGuard < objectLeft));
        var right = SupportedSide(points.Where(point => point.X - ObjectGuard > objectRight));
        if (left is { } a && right is { } b)
        {
            if (Math.Abs(b.Shift - a.Shift) > 6)
                return null;
            return column => Expected(column) + a.Shift +
                (b.Shift - a.Shift) * (column - a.X) / (b.X - a.X);
        }
        return (left ?? right) is { } side ? column => Expected(column) + side.Shift : null;
    }

    private (double X, double Shift)? SupportedSide(IEnumerable<(double X, double Y)> points)
    {
        var offsets = points.Select(point => (point.X, Shift: point.Y - Expected(point.X))).ToArray();
        if (offsets.Length < 3)
            return null;
        double center = Statistics.Median(offsets.Select(point => point.Shift));
        var inliers = offsets.Where(point => Math.Abs(point.Shift - center) <= 2).ToArray();
        return inliers.Length >= Math.Max(3, 0.6 * offsets.Length)
            ? (Statistics.Median(inliers.Select(point => point.X)), Statistics.Median(inliers.Select(point => point.Shift)))
            : null;
    }

    private double Expected(double x) => _intercept + _slope * (x - _center);

    private List<(double X, double Y)> ReadEdges(Func<int, int, float> pixel, Func<double, double>? expected,
        int? searchLow = null, int? searchHigh = null, int searchRadius = 5, Func<double, bool>? include = null)
    {
        int low = searchLow ?? _low;
        int high = searchHigh ?? _high;
        var edges = new List<(double X, double Y)>();
        if (high < low)
            return edges;
        var rows = new float[high - low + 5];
        Span<float> block = stackalloc float[BlockWidth];
        for (int i = 0; i < _centers.Length; i++)
        {
            double center = _centers[i];
            if (include is not null && !include(center))
                continue;
            int x = _left + BlockWidth * i;
            for (int j = 0; j < rows.Length; j++)
            {
                for (int k = 0; k < BlockWidth; k++)
                    block[k] = pixel(x + k, low - 2 + j);
                block.Sort();
                rows[j] = (block[BlockWidth / 2 - 1] + block[BlockWidth / 2]) * 0.5f;
            }
            double best = double.NegativeInfinity;
            int y = 0;
            for (int j = 0; j + 4 < rows.Length; j++)
            {
                if (expected is not null && Math.Abs(low + j - expected(center)) > searchRadius)
                    continue;
                float score = (rows[j] + rows[j + 1] - rows[j + 3] - rows[j + 4]) * 0.5f;
                if (score > best)
                {
                    best = score;
                    y = low + j;
                }
            }
            if (best >= 18)
                edges.Add((center, y));
        }
        return edges;
    }
}
