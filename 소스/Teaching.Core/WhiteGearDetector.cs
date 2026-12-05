using System.Buffers;

namespace Teaching.Core;

public static class WhiteGearDetector
{
    public const int MaxRegionPixels = 4 * 1024 * 1024;

    public static IReadOnlyList<DetectedCircle> Detect(byte[] grayscale, int width, int height,
        PixelRegion region, int threshold, int minArea, int maxArea, CancellationToken cancellationToken = default) =>
        DetectComponents(grayscale, width, height, region, threshold, minArea, maxArea, cancellationToken, null);

    public static DetectedCircle? DetectAtPixel(byte[] grayscale, int width, int height, PixelRegion region,
        int threshold, int minArea, int maxArea, (int X, int Y) hitPixel)
    {
        var matches = DetectComponents(grayscale, width, height, region, threshold, minArea, maxArea, default, hitPixel);
        return matches.Count == 1 ? matches[0] : null;
    }

    private static IReadOnlyList<DetectedCircle> DetectComponents(byte[] grayscale, int width, int height,
        PixelRegion region, int threshold, int minArea, int maxArea, CancellationToken cancellationToken, (int X, int Y)? hitPixel)
    {
        if (grayscale is null || width is < 1 or > 8192 || height is < 1 or > 8192 || grayscale.Length != width * height
            || region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0
            || region.X > width - region.Width || region.Y > height - region.Height)
            throw new TeachingException("INPUT", "영상 크기와 검출 영역을 확인하세요.");
        if (threshold is < 0 or > 255 || minArea < 1 || maxArea < minArea)
            throw new TeachingException("INPUT", "밝기 임계값은 0~255로, 흰색 면적의 최소값과 최대값은 1px 이상으로 설정하세요.");

        cancellationToken.ThrowIfCancellationRequested();
        var regionPixels = region.Width * region.Height;
        if (regionPixels > MaxRegionPixels)
            throw new TeachingException("INPUT", "흰색 기어를 찾기 위한 영상이 너무 큽니다. 검출 영역을 줄이세요.");

        // For a click, start the same component search at that exact sensor pixel.
        // The full foreground mask is still needed to measure the entire connected object.
        if (hitPixel is { } point && (point.X < region.X || point.X >= region.X + region.Width
            || point.Y < region.Y || point.Y >= region.Y + region.Height || grayscale[point.Y * width + point.X] < threshold))
            return [];
        var startX = hitPixel.HasValue ? hitPixel.Value.X - region.X : 0;
        var startY = hitPixel.HasValue ? hitPixel.Value.Y - region.Y : 0;
        var endX = hitPixel.HasValue ? startX + 1 : region.Width;
        var endY = hitPixel.HasValue ? startY + 1 : region.Height;
        var foreground = ArrayPool<byte>.Shared.Rent(regionPixels);
        var queue = ArrayPool<int>.Shared.Rent(regionPixels);
        try
        {
            for (var y = 0; y < region.Height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = (y + region.Y) * width + region.X;
                var destination = y * region.Width;
                for (var x = 0; x < region.Width; x++)
                    foreground[destination + x] = grayscale[source + x] >= threshold ? (byte)1 : (byte)0;
            }

            var detections = new List<DetectedCircle>();
            for (var y = startY; y < endY; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var x = startX; x < endX; x++)
                {
                    var index = y * region.Width + x;
                    if (foreground[index] == 0) continue;
                    var (area, left, top, right, bottom) = ReadComponent(foreground, queue, index,
                        region.Width, region.Height, cancellationToken);
                    if (area < minArea || area > maxArea || left == 0 || top == 0
                        || right == region.Width - 1 || bottom == region.Height - 1)
                        continue;

                    var componentWidth = right - left + 1;
                    var componentHeight = bottom - top + 1;
                    var fill = (double)area / (componentWidth * componentHeight);
                    if (fill is < 0.35 or > 0.90) continue;
                    var aspect = MeasureAspect(queue, area, region.Width, right - left, bottom - top, cancellationToken);
                    if (aspect < 0.72) continue;

                    // Outer bounds keep the center independent of the dark hub hole.
                    var centerX = region.X + (left + right + 1) / 2;
                    var centerY = region.Y + (top + bottom + 1) / 2;
                    var radius = (componentWidth + componentHeight) / 4;
                    detections.Add(new(centerX, centerY, radius, aspect * fill));
                }
            }
            return detections;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(queue);
            ArrayPool<byte>.Shared.Return(foreground);
        }
    }

    private static (int Area, int Left, int Top, int Right, int Bottom) ReadComponent(byte[] foreground, int[] queue,
        int start, int width, int height, CancellationToken cancellationToken)
    {
        foreground[start] = 0;
        queue[0] = start;
        var count = 1;
        var left = width;
        var top = height;
        var right = 0;
        var bottom = 0;
        for (var next = 0; next < count; next++)
        {
            if ((next & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var y = Math.DivRem(queue[next], width, out var x);
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x);
            bottom = Math.Max(bottom, y);

            for (var ny = Math.Max(y - 1, 0); ny <= Math.Min(y + 1, height - 1); ny++)
                for (var nx = Math.Max(x - 1, 0); nx <= Math.Min(x + 1, width - 1); nx++)
                {
                    var neighbor = ny * width + nx;
                    if (foreground[neighbor] == 0) continue;
                    foreground[neighbor] = 0;
                    queue[count++] = neighbor;
                }
        }
        return (count, left, top, right, bottom);
    }

    private static double MeasureAspect(int[] component, int area, int width, int horizontalSpan, int verticalSpan,
        CancellationToken cancellationToken)
    {
        // Project onto both diagonals so reflections at an angle cannot hide their elongation in the bounding box.
        var minSum = int.MaxValue;
        var maxSum = int.MinValue;
        var minDifference = int.MaxValue;
        var maxDifference = int.MinValue;
        for (var i = 0; i < area; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            var y = Math.DivRem(component[i], width, out var x);
            minSum = Math.Min(minSum, x + y);
            maxSum = Math.Max(maxSum, x + y);
            minDifference = Math.Min(minDifference, x - y);
            maxDifference = Math.Max(maxDifference, x - y);
        }

        var diagonalSpan = (maxSum - minSum) / Math.Sqrt(2);
        var otherDiagonalSpan = (maxDifference - minDifference) / Math.Sqrt(2);
        var shortest = Math.Min(Math.Min(horizontalSpan, verticalSpan), Math.Min(diagonalSpan, otherDiagonalSpan));
        var longest = Math.Max(Math.Max(horizontalSpan, verticalSpan), Math.Max(diagonalSpan, otherDiagonalSpan));
        return shortest / longest;
    }
}
