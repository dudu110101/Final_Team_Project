namespace VisionCell.Wpf.PalletArm;

internal enum PalletOccupancy { Unknown, Empty, Occupied }

internal sealed record PalletObject(bool[] Shape, double Area, double Aspect)
{
    internal const int SampleSize = 32;
    private static readonly (int X, int Y)[] Neighbors = [(-1, 0), (1, 0), (0, -1), (0, 1)];

    internal bool Valid => Shape is { Length: SampleSize * SampleSize } &&
        double.IsFinite(Area) && Area > 0 && double.IsFinite(Aspect) && Aspect > 0;

    internal static PalletObject? Extract(byte[] pixels, double width, double height)
    {
        bool[] bright = BrightMask(pixels);
        return Extract(bright, width, height);
    }

    internal PalletOccupancy Classify(byte[] pixels, double width, double height)
    {
        bool[] bright = BrightMask(pixels);
        PalletObject? found = Extract(bright, width, height);
        if (found is not null)
            return Matches(found) ? PalletOccupancy.Occupied : PalletOccupancy.Unknown;
        return bright.Count(sample => sample) <= bright.Length * .03
            ? PalletOccupancy.Empty : PalletOccupancy.Unknown;
    }

    private static bool[] BrightMask(byte[] pixels) =>
        Enumerable.Range(0, SampleSize * SampleSize).Select(i =>
            pixels[i * 3] >= 200 && pixels[i * 3 + 1] >= 200 && pixels[i * 3 + 2] >= 200).ToArray();

    private static PalletObject? Extract(bool[] bright, double width, double height)
    {
        var visited = new bool[bright.Length];
        var largest = new List<int>();
        for (int index = 0; index < bright.Length; index++)
        {
            if (!bright[index] || visited[index]) continue;
            var component = new List<int>();
            var pending = new Queue<int>();
            pending.Enqueue(index);
            visited[index] = true;
            while (pending.TryDequeue(out int pixel))
            {
                component.Add(pixel);
                foreach (var (dx, dy) in Neighbors)
                {
                    int x = pixel % SampleSize + dx;
                    int y = pixel / SampleSize + dy;
                    if (x is < 0 or >= SampleSize || y is < 0 or >= SampleSize) continue;
                    int next = y * SampleSize + x;
                    if (!bright[next] || visited[next]) continue;
                    visited[next] = true;
                    pending.Enqueue(next);
                }
            }
            if (component.Count > largest.Count) largest = component;
        }
        if (largest.Count < 40) return null;

        int left = largest.Min(i => i % SampleSize);
        int top = largest.Min(i => i / SampleSize);
        int columns = largest.Max(i => i % SampleSize) - left + 1;
        int rows = largest.Max(i => i / SampleSize) - top + 1;
        var shape = new bool[bright.Length];
        var componentPixels = largest.ToHashSet();
        for (int y = 0; y < SampleSize; y++)
        for (int x = 0; x < SampleSize; x++)
            shape[y * SampleSize + x] = componentPixels.Contains(
                (top + y * rows / SampleSize) * SampleSize + left + x * columns / SampleSize);

        return new PalletObject(shape, (double)largest.Count / bright.Length * width * height,
            columns * width / (rows * height));
    }

    private bool Matches(PalletObject candidate)
    {
        if (!Valid || candidate.Area / Area is < .65 or > 1.5 ||
            candidate.Aspect / Aspect is < .75 or > 1.33) return false;
        int shared = 0;
        int union = 0;
        for (int i = 0; i < Shape.Length; i++)
        {
            if (Shape[i] && candidate.Shape[i]) shared++;
            if (Shape[i] || candidate.Shape[i]) union++;
        }
        return union > 0 && (double)shared / union >= .65;
    }
}
