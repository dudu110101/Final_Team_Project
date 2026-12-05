namespace Teaching.Core;

public readonly record struct ImageFit(double Left, double Top, double Width, double Height, int PixelWidth, int PixelHeight)
{
    public static ImageFit Within(double viewWidth, double viewHeight, int pixelWidth, int pixelHeight)
    {
        if (!double.IsFinite(viewWidth) || !double.IsFinite(viewHeight) ||
            viewWidth <= 0 || viewHeight <= 0 || pixelWidth <= 0 || pixelHeight <= 0)
            return default;
        var scale = Math.Min(viewWidth / pixelWidth, viewHeight / pixelHeight);
        var width = pixelWidth * scale;
        var height = pixelHeight * scale;
        return new((viewWidth - width) / 2, (viewHeight - height) / 2, width, height, pixelWidth, pixelHeight);
    }

    public bool TryPixel(double viewX, double viewY, out int pixelX, out int pixelY)
    {
        pixelX = pixelY = -1;
        if (Width <= 0 || Height <= 0 || !double.IsFinite(viewX) || !double.IsFinite(viewY)
            || viewX < Left || viewY < Top || viewX >= Left + Width || viewY >= Top + Height)
            return false;
        pixelX = Math.Min(PixelWidth - 1, (int)((viewX - Left) * PixelWidth / Width));
        pixelY = Math.Min(PixelHeight - 1, (int)((viewY - Top) * PixelHeight / Height));
        return true;
    }

    public (double X, double Y) ToView(double x, double y) =>
        (Left + (x + 0.5) * Width / PixelWidth, Top + (y + 0.5) * Height / PixelHeight);
}

public readonly record struct PixelRegion(int X, int Y, int Width, int Height);
public readonly record struct DetectedCircle(int X, int Y, int Radius, double Score);

public static class CircleDetector
{
    private const int MaxEdges = 24000;
    private const int MaxCandidates = 64;
    private const int WorkImageSide = 768;
    private const int MaxWorkPixels = 4 * 1024 * 1024;
    private const int ArcSamples = 72;
    private const int BrightOutlineThreshold = 190;
    private const double MinimumRoundOutlineScore = 0.67;
    private readonly record struct Edge(int X, int Y, float Dx, float Dy);
    private static readonly (double X, double Y)[] UnitCircle = Enumerable.Range(0, ArcSamples)
        .Select(i => (Math.Cos(i * Math.Tau / ArcSamples), Math.Sin(i * Math.Tau / ArcSamples))).ToArray();

    public static IReadOnlyList<DetectedCircle> Detect(byte[] grayscale, int width, int height,
        PixelRegion region, int minRadius, int maxRadius, CancellationToken cancellationToken = default)
    {
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || grayscale.Length != width * height
            || region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0
            || region.X > width - region.Width || region.Y > height - region.Height)
            throw new TeachingException("INPUT", "영상 크기와 검출 영역을 확인하세요.");
        if (minRadius < 4 || maxRadius < minRadius || maxRadius > Math.Min(width, height) / 2)
            throw new TeachingException("INPUT", "원 반지름은 4px 이상이며 영상 짧은 변의 절반 이하여야 합니다.");

        cancellationToken.ThrowIfCancellationRequested();
        var stride = Math.Max(1, (Math.Max(region.Width, region.Height) + WorkImageSide - 1) / WorkImageSide);
        // Preserve small circles and a searchable integer radius even for a narrow requested range.
        stride = Math.Min(stride, Math.Max(1, minRadius / 3));
        while (stride > 1 && (minRadius + stride - 1) / stride > maxRadius / stride)
            stride--;
        var w = region.Width / stride;
        var h = region.Height / stride;
        if (w * h > MaxWorkPixels)
            throw new TeachingException("INPUT", "작은 원을 찾기 위한 영상이 너무 큽니다. 검출 영역을 줄이거나 최소 반지름을 키우세요.");
        var minR = Math.Max(3, (int)Math.Ceiling(minRadius / (double)stride));
        var maxR = Math.Min(Math.Min(w, h) / 2, maxRadius / stride);
        if (minR > maxR) return [];
        var pixels = Reduce(grayscale, width, region, stride, w, h, cancellationToken);
        var (edges, edgeMask) = FindEdges(Blur(pixels, w, h, cancellationToken), w, h, cancellationToken);
        if (edges.Count == 0) return [];
        var votes = VoteForCenters(edges, w, h, minR, maxR, cancellationToken);
        var centers = FindCenters(votes, w, h, minR, maxR, cancellationToken);
        return ScoreCircles(centers, edgeMask, w, h, minR, maxR, cancellationToken)
            .Select(circle => new DetectedCircle(region.X + circle.X * stride + stride / 2,
                region.Y + circle.Y * stride + stride / 2, circle.Radius * stride, circle.Score)).ToArray();
    }

    public static IReadOnlyList<DetectedCircle> DetectWithBrightOutline(byte[] grayscale, int width, int height,
        PixelRegion region, int minRadius, int maxRadius, CancellationToken cancellationToken = default)
    {
        var circles = Detect(grayscale, width, height, region, minRadius, maxRadius, cancellationToken);
        var regionArea = region.Width * region.Height;
        var minArea = minRadius * minRadius;
        if (circles.Count > 1 || regionArea > WhiteGearDetector.MaxRegionPixels || minArea > regionArea)
            return circles;

        var outlines = WhiteGearDetector.Detect(grayscale, width, height, region, BrightOutlineThreshold,
                minArea, regionArea, cancellationToken)
            .Where(outline => outline.Radius >= minRadius && outline.Radius <= maxRadius
                && outline.Score >= MinimumRoundOutlineScore).ToArray();
        if (circles.Count == 0)
            return outlines;
        if (outlines.Length == 0)
            return circles;

        // Prefer the silhouette center when both methods agree. Distinct candidates keep execution blocked.
        var circle = circles[0];
        return outlines.Any(outline => AgreesWithOutline(circle, outline)) ? outlines : [circle, .. outlines];
    }

    private static bool AgreesWithOutline(DetectedCircle circle, DetectedCircle outline)
    {
        var tolerance = Math.Max(2, Math.Min(circle.Radius, outline.Radius) / 5);
        var dx = circle.X - outline.X;
        var dy = circle.Y - outline.Y;
        return dx * dx + dy * dy <= tolerance * tolerance && Math.Abs(circle.Radius - outline.Radius) <= tolerance;
    }

    private static byte[] Blur(byte[] pixels, int w, int h, CancellationToken token)
    {
        int[] weights = [1, 4, 6, 4, 1];
        var horizontal = new int[pixels.Length];
        var result = new byte[pixels.Length];
        for (var y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < w; x++)
                for (var i = 0; i < weights.Length; i++)
                    horizontal[y * w + x] += weights[i] * pixels[y * w + Math.Clamp(x + i - 2, 0, w - 1)];
        }
        for (var y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < w; x++)
            {
                var sum = 0;
                for (var i = 0; i < weights.Length; i++)
                    sum += weights[i] * horizontal[Math.Clamp(y + i - 2, 0, h - 1) * w + x];
                result[y * w + x] = (byte)(sum / 256);
            }
        }
        return result;
    }

    private static byte[] Reduce(byte[] input, int width, PixelRegion roi, int stride, int w, int h,
        CancellationToken token)
    {
        var result = new byte[w * h];
        for (var y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < w; x++)
            {
                var sum = 0;
                for (var yy = 0; yy < stride; yy++)
                    for (var xx = 0; xx < stride; xx++)
                        sum += input[(roi.Y + y * stride + yy) * width + roi.X + x * stride + xx];
                result[y * w + x] = (byte)(sum / (stride * stride));
            }
        }
        return result;
    }

    private static (List<Edge> Edges, bool[] Mask) FindEdges(byte[] pixels, int w, int h, CancellationToken token)
    {
        var edges = new List<Edge>();
        var mask = new bool[pixels.Length];
        for (var y = 1; y < h - 1; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 1; x < w - 1; x++)
            {
                var i = y * w + x;
                var gx = pixels[i - w + 1] - pixels[i - w - 1]
                    + 2 * (pixels[i + 1] - pixels[i - 1]) + pixels[i + w + 1] - pixels[i + w - 1];
                var gy = pixels[i + w - 1] - pixels[i - w - 1]
                    + 2 * (pixels[i + w] - pixels[i - w]) + pixels[i + w + 1] - pixels[i - w + 1];
                var square = gx * gx + gy * gy;
                if (square < 110 * 110) continue;
                var magnitude = MathF.Sqrt(square);
                mask[i] = true;
                edges.Add(new(x, y, gx / magnitude, gy / magnitude));
            }
        }
        return (edges, mask);
    }

    private static int[] VoteForCenters(List<Edge> edges, int w, int h, int minR, int maxR, CancellationToken token)
    {
        var votes = new int[w * h];
        var edgeStep = Math.Max(1, (edges.Count + MaxEdges - 1) / MaxEdges);
        var radiusStep = Math.Max(1, (maxR - minR + 95) / 96);
        for (var i = 0; i < edges.Count; i += edgeStep)
        {
            if ((i / edgeStep & 255) == 0) token.ThrowIfCancellationRequested();
            var edge = edges[i];
            for (var r = minR; r <= maxR; r += radiusStep)
            {
                var dx = (int)MathF.Round(edge.Dx * r);
                var dy = (int)MathF.Round(edge.Dy * r);
                Vote(edge.X + dx, edge.Y + dy);
                Vote(edge.X - dx, edge.Y - dy);
            }
        }
        return votes;

        void Vote(int x, int y)
        {
            if (x >= minR && x < w - minR && y >= minR && y < h - minR)
                votes[y * w + x]++;
        }
    }

    private static List<(int X, int Y)> FindCenters(int[] votes, int w, int h, int minR, int maxR, CancellationToken token)
    {
        var centers = new List<(int X, int Y)>();
        var suppress = Math.Clamp(minR / 3, 4, 32);
        for (var count = 0; count < MaxCandidates; count++)
        {
            token.ThrowIfCancellationRequested();
            var best = -1;
            var bestVotes = Math.Max(3, 5 - (maxR - minR) / 50);
            for (var i = 0; i < votes.Length; i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                if (votes[i] <= bestVotes) continue;
                bestVotes = votes[i];
                best = i;
            }
            if (best < 0) break;
            var x = best % w;
            var y = best / w;
            centers.Add((x, y));
            for (var row = Math.Max(0, y - suppress); row <= Math.Min(h - 1, y + suppress); row++)
            {
                var left = Math.Max(0, x - suppress);
                var right = Math.Min(w - 1, x + suppress);
                Array.Clear(votes, row * w + left, right - left + 1);
            }
        }
        return centers;
    }

    private static IReadOnlyList<DetectedCircle> ScoreCircles(List<(int X, int Y)> centers, bool[] edges,
        int w, int h, int minR, int maxR, CancellationToken token)
    {
        var result = new List<DetectedCircle>();
        foreach (var (x, y) in centers)
        {
            token.ThrowIfCancellationRequested();
            DetectedCircle? best = null;
            var maxFit = Math.Min(maxR, Math.Min(Math.Min(x, w - 1 - x), Math.Min(y, h - 1 - y)));
            for (var r = minR; r <= maxFit; r++)
            {
                token.ThrowIfCancellationRequested();
                var hits = 0;
                foreach (var (dx, dy) in UnitCircle)
                {
                    var xx = (int)Math.Round(x + dx * r);
                    var yy = (int)Math.Round(y + dy * r);
                    if (edges[yy * w + xx]
                        || xx > 0 && edges[yy * w + xx - 1]
                        || xx + 1 < w && edges[yy * w + xx + 1]
                        || yy > 0 && edges[(yy - 1) * w + xx]
                        || yy + 1 < h && edges[(yy + 1) * w + xx])
                        hits++;
                }
                if (hits < ArcSamples * 0.55) continue;
                var score = hits / (double)ArcSamples + r / (double)maxR * 0.015;
                if (best is null || score > best.Value.Score) best = new(x, y, r, score);
            }
            if (best is { } circle) result.Add(circle);
        }
        var unique = new List<DetectedCircle>();
        foreach (var circle in result.OrderByDescending(c => c.Score))
        {
            // Multiple edge peaks from a single gear must not produce overlapping choices.
            if (unique.Any(accepted => SameGear(accepted, circle)))
                continue;
            unique.Add(circle);
        }
        return unique;
    }

    private static bool SameGear(DetectedCircle left, DetectedCircle right)
    {
        var dx = left.X - right.X;
        var dy = left.Y - right.Y;
        var separation = Math.Max(4, Math.Min(left.Radius, right.Radius) * 0.7);
        return dx * dx + dy * dy <= separation * separation;
    }
}
