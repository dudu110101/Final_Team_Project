using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using Point = System.Windows.Point;
using Size = OpenCvSharp.Size;

namespace VisionCell.Supply;

internal readonly record struct StickerRegion(Point Center, double Radius);

internal sealed record AlignedWorkbench(BitmapSource Image, Point[] ObservedStickerCenters, StickerRegion[] StickerRegions);

internal static class CameraCalibrationVision
{
    private const int MinimumStickerAreaAt640x480 = 100;
    private sealed record StickerMeasurement(Point Center, OpenCvSharp.Point[] Outline);
    private static readonly Point[] StickerGuide = [new(.125, .125), new(.875, .125), new(.875, .875), new(.125, .875)];
    private static StickerMeasurement[] MeasureStickers(BitmapSource raw)
    {
        var width = raw.PixelWidth;
        var height = raw.PixelHeight;
        using var bgr = CopyToMat(raw, PixelFormats.Bgr24, MatType.CV_8UC3);
        using var hsv = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        using var upperRed = new Mat();
        // Reflections on the red workbench stickers produce pale orange across part of the disc.
        Cv2.InRange(hsv, new Scalar(0, 55, 65), new Scalar(26, 255, 255), mask);
        Cv2.InRange(hsv, new Scalar(170, 55, 65), new Scalar(179, 255, 255), upperRed);
        Cv2.BitwiseOr(mask, upperRed, mask);
        using var gap = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, gap);
        var measured = new StickerMeasurement?[4];
        var areaScale = width * (double)height / (640 * 480);
        foreach (var contour in Cv2.FindContoursAsArray(mask, RetrievalModes.External, ContourApproximationModes.ApproxSimple))
        {
            var area = Cv2.ContourArea(contour);
            // Discard small red marks on gears before checking for duplicate sticker candidates.
            if (area < Math.Max(6, MinimumStickerAreaAt640x480 * areaScale) || area > 2800 * areaScale) continue;
            var box = Cv2.BoundingRect(contour);
            if (box.X == 0 || box.Y == 0 || box.Right >= width || box.Bottom >= height
                || (double)box.Width / box.Height is < .55 or > 1.8 || area / (box.Width * (double)box.Height) < .45) continue;
            // Glare can cut a notch into the colour mask. Check the disc outline and how
            // much of its interior is actually coloured before using its geometric centre.
            var outline = Cv2.ConvexHull(contour);
            var outlineArea = Cv2.ContourArea(outline);
            var perimeter = Cv2.ArcLength(outline, true);
            if (area < .70 * outlineArea || 4 * Math.PI * outlineArea / (perimeter * perimeter) < .80) continue;
            var m = Cv2.Moments(outline);
            var center = new Point(m.M10 / m.M00, m.M01 / m.M00);
            var slot = Array.FindIndex(StickerGuide, p => Math.Abs(center.X / width - p.X) <= .14 && Math.Abs(center.Y / height - p.Y) <= .14);
            if (slot < 0) continue;
            if (measured[slot] is not null) return [];
            measured[slot] = new(center, outline);
        }
        if (measured.Any(sticker => sticker is null)) return [];
        var result = measured.Select(sticker => sticker!).ToArray();
        return ValidMarkerLayout(result.Select(sticker => sticker.Center).ToArray(), width, height) ? result : [];
    }

    internal static AlignedWorkbench? Align(BitmapSource raw, Point[] reference)
    {
        var width = raw.PixelWidth;
        var height = raw.PixelHeight;
        if (!ValidMarkerLayout(reference, width, height))
            throw new ArgumentException("A(왼쪽 위), B, C, D 순서의 유효한 네 스티커 중심이 필요합니다.");
        var measured = MeasureStickers(raw);
        if (measured.Length != 4) return null;
        var current = measured.Select(sticker => sticker.Center).ToArray();
        using var transform = Cv2.GetPerspectiveTransform(current.Select(ToCvPoint), reference.Select(ToCvPoint));
        var regions = new StickerRegion[measured.Length];
        for (var i = 0; i < measured.Length; i++)
        {
            var outline = measured[i].Outline.Select(point => new Point2f(point.X, point.Y));
            var alignedOutline = Cv2.PerspectiveTransform(outline, transform);
            Cv2.MinEnclosingCircle(alignedOutline, out var center, out var radius);
            // Cover the disc and the interpolated pixels along its edge.
            regions[i] = new(new Point(center.X, center.Y), radius + Math.Max(1, width / 320.0));
        }
        return new(WarpImage(raw, transform), current, regions);
    }

    internal static BitmapSource AlignPreview(BitmapSource raw, Point[] observed, Point[] reference)
    {
        using var transform = Cv2.GetPerspectiveTransform(observed.Select(ToCvPoint), reference.Select(ToCvPoint));
        return WarpImage(raw, transform);
    }

    private static BitmapSource WarpImage(BitmapSource raw, Mat transform)
    {
        using var source = CopyToMat(raw, PixelFormats.Bgr24, MatType.CV_8UC3);
        using var aligned = new Mat();
        Cv2.WarpPerspective(source, aligned, transform, source.Size(), InterpolationFlags.Linear);
        return ToBitmap(aligned, raw);
    }

    internal static bool ValidMarkerLayout(Point[] points, int width, int height)
    {
        if (points is not { Length: 4 }) return false;
        for (var i = 0; i < 4; i++)
        {
            var p = points[i];
            if (!InImage(p, width, height) || Math.Abs(p.X / width - StickerGuide[i].X) > .15
                || Math.Abs(p.Y / height - StickerGuide[i].Y) > .15) return false;
            var a = points[(i + 1) % 4] - p;
            var b = points[(i + 2) % 4] - p;
            if (Vector.CrossProduct(a, b) < .18 * width * height) return false;
        }
        return true;
    }

    private static bool InImage(Point p, int width, int height) => p.X >= 0 && p.X < width && p.Y >= 0 && p.Y < height;
    private static Point2f ToCvPoint(Point p) => new((float)p.X, (float)p.Y);

    private static Mat CopyToMat(BitmapSource image, PixelFormat format, MatType type)
    {
        var source = image.Format == format ? image : new FormatConvertedBitmap(image, format, null, 0);
        var stride = checked(source.PixelWidth * (format.BitsPerPixel / 8));
        var mat = new Mat(source.PixelHeight, source.PixelWidth, type);
        try
        {
            source.CopyPixels(Int32Rect.Empty, mat.Data, checked(stride * source.PixelHeight), stride);
            return mat;
        }
        catch { mat.Dispose(); throw; }
    }

    private static BitmapSource ToBitmap(Mat bgr, BitmapSource source)
    {
        var stride = checked((int)bgr.Step());
        var bitmap = BitmapSource.Create(bgr.Width, bgr.Height, source.DpiX, source.DpiY, PixelFormats.Bgr24, null,
            bgr.Data, checked(stride * bgr.Height), stride);
        bitmap.Freeze();
        return bitmap;
    }
}
