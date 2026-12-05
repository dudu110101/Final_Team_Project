using System.Windows;
using System.Windows.Media.Imaging;

namespace VisionCell.Wpf.PalletArm;

// The six cell rims stay visible when gears cover the centres.
internal sealed record PalletDockReference(string Geometry, byte[][]? Absent, byte[][]? Seated)
{
    internal static byte[][] SampleRims(BitmapSource frame, PalletQuad quad)
    {
        const int side = 32;
        var pallet = quad.Warp(frame, 2 * side, 3 * side);
        var rims = new byte[6][];
        var cell = new byte[side * side * 4];
        for (int i = 0; i < rims.Length; i++)
        {
            pallet.CopyPixels(new Int32Rect(i % 2 * side, i / 2 * side, side, side), cell, side * 4, 0);
            rims[i] = DescribeRim(cell);
        }
        return rims;
    }

    internal static byte[] DescribeRim(byte[] cell)
    {
        const int side = 32;
        if (cell.Length != side * side * 4) throw new ArgumentException("CAM3 표본 크기 오류");
        var rim = new byte[4 * 8 * 2 * 3];
        for (int edge = 0; edge < 4; edge++)
            for (int segment = 0; segment < 8; segment++)
                for (int band = 0; band < 2; band++)
                    for (int channel = 0; channel < 3; channel++)
                    {
                        int sum = 0;
                        for (int along = segment * 4; along < segment * 4 + 4; along++)
                            for (int depth = band * 2; depth < band * 2 + 2; depth++)
                            {
                                var (x, y) = edge switch
                                {
                                    0 => (along, depth),
                                    1 => (side - 1 - depth, along),
                                    2 => (along, side - 1 - depth),
                                    _ => (depth, along)
                                };
                                sum += cell[(y * side + x) * 4 + channel];
                            }
                        rim[((edge * 8 + segment) * 2 + band) * 3 + channel] = (byte)(sum / 8);
                    }
        return rim;
    }

    private static bool Valid(byte[][]? cells) => cells is { Length: 6 } && cells.All(c => c is { Length: 192 });

    private static double Distance(byte[] a, byte[] b)
    {
        double sum = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int diff = a[i] - b[i];
            sum += diff * diff;
        }
        return Math.Sqrt(sum / a.Length);
    }

    internal static bool Stable(byte[][] first, byte[][] second) =>
        Valid(first) && Valid(second) && Enumerable.Range(0, 6).All(i => Distance(first[i], second[i]) <= 6);

    internal bool Distinguishable => Valid(Absent) && Valid(Seated) &&
        Enumerable.Range(0, 6).All(i => Distance(Absent![i], Seated![i]) >= 18);

    internal bool Matches(string geometry, byte[][] frame) => Geometry == geometry && Distinguishable &&
        Valid(frame) && Enumerable.Range(0, 6).All(i =>
        {
            double separation = Distance(Absent![i], Seated![i]);
            double error = Distance(Seated[i], frame[i]);
            return error <= Math.Min(14, separation * .35) && Distance(Absent[i], frame[i]) >= separation * .65;
        });
}

// Compare three different, consecutive frames against the first one to avoid learning a moving scene.
internal sealed class PalletDockCapture
{
    private object? _lastFrame;
    private long _lastTick;
    private int _count;
    internal string? Geometry { get; private set; }
    internal byte[][]? Samples { get; private set; }

    internal bool Observe(string geometry, object frame, byte[][] samples)
    {
        if (ReferenceEquals(frame, _lastFrame)) return false;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        bool continuous = _count > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_lastTick, now) < TimeSpan.FromSeconds(1.5);
        _lastFrame = frame;
        _lastTick = now;
        if (!continuous || Geometry != geometry || Samples is null || !PalletDockReference.Stable(Samples, samples))
        {
            Geometry = geometry;
            Samples = samples;
            _count = 1;
            return false;
        }
        return ++_count >= 3;
    }
}
