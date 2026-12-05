using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

internal sealed record SideGearBody(int Left, int Right, int Top)
{
    private const int ContrastFloor = 12;
    private const int MergeGap = 24;

    internal bool IsCentered(Rect roi, double centerTolerance = 0.15) =>
        Left > roi.Left + 6 && Right < roi.Right - 7 &&
        Right - Left >= 0.30 * roi.Width &&
        Math.Abs((Left + Right) / 2.0 - (roi.Left + roi.Width / 2.0)) <= centerTolerance * roi.Width;

    internal static SideGearBody? Find(byte[] pixels, int stride, int height, Rect roi, double hint)
    {
        int top = (int)Math.Round(hint);
        var profile = new double[roi.Width];
        SideGearBody? best = null;
        double bestScore = 0;
        foreach (int delta in new[] { 0, -8, 8, -16, 16 })
        {
            int y = top + delta;
            if (y < Math.Max(12, roi.Top + 2) || y + 16 > Math.Min(height, roi.Bottom))
                continue;
            for (int x = 0; x < profile.Length; x++)
            {
                int column = roi.Left + x;
                profile[x] = Mean(pixels, stride, column, y + 6, 10) - Mean(pixels, stride, column, y - 12, 8);
            }

            int start = -1, end = -1, count = 0;
            double strength = 0;
            for (int x = 0; x < profile.Length; x++)
            {
                double total = 0;
                int lo = Math.Max(0, x - 4), hi = Math.Min(profile.Length - 1, x + 4);
                for (int i = lo; i <= hi; i++)
                    total += profile[i];
                double contrast = total / (hi - lo + 1);
                if (contrast < ContrastFloor)
                    continue;
                if (end >= 0 && x - end > MergeGap)
                {
                    Consider();
                    start = -1;
                    count = 0;
                    strength = 0;
                }
                if (start < 0)
                    start = x;
                end = x;
                count++;
                strength += contrast;
            }
            Consider();

            void Consider()
            {
                int span = end - start + 1;
                if (start < 0 || span < 0.16 * roi.Width || span > 0.84 * roi.Width || count < 0.55 * span)
                    return;
                double score = strength / (1 + 0.025 * Math.Abs(delta));
                if (score <= bestScore)
                    return;
                bestScore = score;
                best = new SideGearBody(roi.Left + start, roi.Left + end, y);
            }
        }
        return best;
    }

    internal bool Supports(byte[] pixels, int stride, Rect roi, SideEdgePair pair)
    {
        int[] outside = new[] { Left - 24, Right + 24 }
            .Where(column => column >= roi.Left + 2 && column < roi.Right - 2).ToArray();
        if (outside.Length == 0)
            return false;

        int valid = 0;
        foreach (var edge in pair.Edges)
        {
            if (Math.Abs(edge.Top - Top) > 22)
                continue;
            // The gear must still occupy its own columns near the measured lower edge.
            int inside = edge.Bottom - Math.Clamp((edge.Bottom - edge.Top) / 5, 6, 14);
            double body = Mean(pixels, stride, edge.Column, inside - 2, 5);
            double beside = outside.Average(column => Mean(pixels, stride, column, inside - 2, 5));
            if (body - beside >= ContrastFloor)
                valid++;
        }
        return valid >= 7 && valid >= 0.60 * pair.Edges.Count;
    }

    private static double Mean(byte[] pixels, int stride, int column, int row, int rows)
    {
        int sum = 0;
        for (int y = row; y < row + rows; y++)
            sum += pixels[y * stride + column];
        return (double)sum / rows;
    }
}
