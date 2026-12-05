using System.Windows.Media;
using System.Windows.Media.Imaging;
using Teaching.Core;

namespace VisionCell.Supply;

internal sealed record PickupPriority(DetectedCircle Gear, string Epoch, long Continuity, int Width, int Height)
{
    internal PickupPriority(DetectedCircle gear, CameraFrame frame)
        : this(gear, frame.Epoch, frame.Continuity, frame.Image.PixelWidth, frame.Image.PixelHeight) { }

    internal bool SameCamera(CameraFrame frame) => Epoch == frame.Epoch && Continuity == frame.Continuity
        && Width == frame.Image.PixelWidth && Height == frame.Image.PixelHeight;

    internal bool Matches(DetectedCircle candidate) => SupplyVision.Near(Gear, candidate);
}

internal static class SupplyVision
{
    internal static byte[] CopyGrayscalePixels(CameraFrame frame)
    {
        var gray = new FormatConvertedBitmap(frame.Image, PixelFormats.Gray8, null, 0);
        var pixels = new byte[gray.PixelWidth * gray.PixelHeight];
        gray.CopyPixels(pixels, gray.PixelWidth, 0);
        return pixels;
    }

    internal static void MaskStickerPixels(byte[] pixels, int width, int height, IReadOnlyList<StickerRegion> regions)
    {
        foreach (var region in regions)
        {
            var top = Math.Max(0, (int)Math.Ceiling(region.Center.Y - region.Radius));
            var bottom = Math.Min(height - 1, (int)Math.Floor(region.Center.Y + region.Radius));
            for (var y = top; y <= bottom; y++)
            {
                var offset = y - region.Center.Y;
                var span = Math.Sqrt(Math.Max(0, region.Radius * region.Radius - offset * offset));
                var left = Math.Max(0, (int)Math.Ceiling(region.Center.X - span));
                var right = Math.Min(width - 1, (int)Math.Floor(region.Center.X + span));
                if (left <= right) Array.Clear(pixels, y * width + left, right - left + 1);
            }
        }
    }

    internal static DetectedCircle? GearAtPixel(CameraFrame frame, VisionOptions options, int x, int y,
        IReadOnlyList<DetectedCircle> objects, TeachingProject project, CameraProfile profile, GearPoint origin)
    {
        var width = frame.Image.PixelWidth;
        var height = frame.Image.PixelHeight;
        if (objects.Count == 0 || x < 0 || y < 0 || x >= width || y >= height) return null;
        var region = options.RegionFor(width, height);
        if (region.Width * region.Height > WhiteGearDetector.MaxRegionPixels) return null;
        var pixels = CopyGrayscalePixels(frame);
        MaskStickerPixels(pixels, width, height, frame.StickerRegions);
        var threshold = options.DetectWhiteGear ? options.WhiteThreshold : 190;
        var minArea = options.DetectWhiteGear ? options.MinWhiteArea : options.MinRadius * options.MinRadius;
        var maxArea = options.DetectWhiteGear ? options.MaxWhiteArea : region.Width * region.Height;
        if (minArea > maxArea) return null;
        var hit = WhiteGearDetector.DetectAtPixel(pixels, width, height, region, threshold, minArea, maxArea, (x, y));
        if (hit is not { } silhouette) return null;
        return NearestGearSelector.Select(project, profile, origin, objects, eligible: gear => Near(silhouette, gear))?.Detection;
    }

    internal static bool Near(DetectedCircle a, DetectedCircle b) =>
        NearestGearSelector.Distance(a.X, a.Y, b.X, b.Y) <= 64 && Math.Abs(a.Radius - b.Radius) <= Math.Max(4, a.Radius / 5);

    internal static bool SameScene(IReadOnlyList<DetectedCircle> a, IReadOnlyList<DetectedCircle> b) =>
        a.Count == b.Count && a.All(x => b.Count(y => Near(x, y)) == 1) && b.All(y => a.Count(x => Near(x, y)) == 1);
}
