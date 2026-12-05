using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

public sealed record SideEdge(int Column, int Top, int Bottom);

public sealed record SideEdgePair(double ThicknessPixels, double CenterX, IReadOnlyList<SideEdge> Edges)
{
    public static SideEdgePair? Measure(Mat gray, Rect roi, int beltY, double topHint, double left, double right,
        Func<int, double>? exposedBeltEdge = null)
    {
        const int count = 13;
        double inset = (right - left) * 0.2;
        int[] columns = Enumerable.Range(0, count)
            .Select(i => (int)Math.Round(left + inset + i * (right - left - 2 * inset) / (count - 1))).ToArray();
        if (roi.Height < 5 || columns[0] < roi.Left + 2 || columns[^1] >= roi.Right - 2)
            return null;

        using var profiles = new Mat(roi.Height, count, MatType.CV_32FC1);
        var values = new float[roi.Height * count];
        for (int y = 0; y < roi.Height; y++)
        {
            for (int i = 0; i < count; i++)
            {
                int sum = 0;
                for (int dx = -2; dx <= 2; dx++)
                    sum += gray.At<byte>(roi.Top + y, columns[i] + dx);
                values[y * count + i] = sum / 5f;
            }
        }
        profiles.SetArray(values);
        Cv2.GaussianBlur(profiles, profiles, new Size(1, 7), 1.2);
        profiles.GetArray(out values);

        int rows = roi.Height - 4;
        int firstRow = roi.Top + 2;
        bool[] topWindow = Enumerable.Range(firstRow, rows).Select(y => Math.Abs(y - topHint) <= 22).ToArray();
        if (!topWindow.Contains(true))
            return null;

        var change = new float[rows, count];
        var peaks = new bool[rows, count];
        var support = new int[rows];
        for (int i = 0; i < count; i++)
        {
            float strongest = float.NegativeInfinity;
            for (int y = 0; y < rows; y++)
            {
                change[y, i] = values[(y + 4) * count + i] - values[y * count + i];
                if (topWindow[y])
                    strongest = Math.Max(strongest, change[y, i]);
            }
            double limit = Math.Max(8, 0.33 * strongest);
            var covered = new bool[rows];
            for (int y = 0; y < rows; y++)
            {
                float difference = change[y, i];
                if (!topWindow[y] || difference < limit ||
                    difference < change[(y + rows - 1) % rows, i] || difference <= change[(y + 1) % rows, i])
                    continue;
                peaks[y, i] = true;
                for (int near = Math.Max(0, y - 4); near <= Math.Min(rows - 1, y + 4); near++)
                    covered[near] = true;
            }
            for (int y = 0; y < rows; y++)
                if (covered[y])
                    support[y]++;
        }

        int anchor = Array.FindIndex(support, value => value >= 7);
        if (anchor < 0)
            return null;
        for (int y = anchor + 1; y < rows && support[y] >= 7; y++)
            if (support[y] > support[anchor])
                anchor = y;

        var pairs = new List<SideEdge>();
        for (int i = 0; i < count; i++)
        {
            int top = -1;
            for (int y = Math.Max(0, anchor - 4); y <= Math.Min(rows - 1, anchor + 4); y++)
            {
                if (!peaks[y, i])
                    continue;
                top = y;
                break;
            }
            if (top < 0)
                continue;

            int bottom = -1;
            float strongestDrop = float.PositiveInfinity;
            int belt = exposedBeltEdge is null ? beltY : Math.Min(beltY, (int)Math.Floor(exposedBeltEdge(columns[i])));
            int limit = Math.Min(rows - 1, Math.Min(top + 170, belt - 4 - firstRow));
            for (int y = top + 26; y <= limit; y++)
            {
                if (change[y, i] >= strongestDrop)
                    continue;
                bottom = y;
                strongestDrop = change[y, i];
            }
            if (bottom >= 0 && strongestDrop <= -8)
                pairs.Add(new SideEdge(columns[i], top + firstRow, bottom + firstRow));
        }

        if (pairs.Count < 7)
            return null;
        double medianTop = Statistics.Median(pairs.Select(pair => (double)pair.Top));
        double medianBottom = Statistics.Median(pairs.Select(pair => (double)pair.Bottom));
        var matching = pairs.Where(pair => Math.Abs(pair.Top - medianTop) <= 5 && Math.Abs(pair.Bottom - medianBottom) <= 5).ToArray();
        if (matching.Length < 7 || matching[^1].Column - matching[0].Column < (columns[^1] - columns[0]) / 2.0)
            return null;
        return new SideEdgePair(Statistics.Median(matching.Select(pair => (double)(pair.Bottom - pair.Top))), (left + right) / 2, matching);
    }
}
