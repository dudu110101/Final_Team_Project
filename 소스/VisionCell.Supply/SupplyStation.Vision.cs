using Teaching.Core;

namespace VisionCell.Supply;

public sealed partial class SupplyStation
{
    private static bool SameCameraGeometry(CameraFrame left, CameraFrame right) => left.Epoch == right.Epoch
        && left.Image.PixelWidth == right.Image.PixelWidth && left.Image.PixelHeight == right.Image.PixelHeight;

    private static IReadOnlyList<DetectedCircle> Detect(CameraFrame frame, VisionOptions options, CancellationToken stop)
    {
        var width = frame.Image.PixelWidth;
        var height = frame.Image.PixelHeight;
        var region = options.RegionFor(width, height);
        var pixels = SupplyVision.CopyGrayscalePixels(frame);
        SupplyVision.MaskStickerPixels(pixels, width, height, frame.StickerRegions);
        if (options.DetectWhiteGear)
            return WhiteGearDetector.Detect(pixels, width, height, region, options.WhiteThreshold, options.MinWhiteArea, options.MaxWhiteArea, stop);
        return options.InterpolateCircles
            ? CircleDetector.DetectWithBrightOutline(pixels, width, height, region, options.MinRadius, options.MaxRadius, stop)
            : CircleDetector.Detect(pixels, width, height, region, options.MinRadius, options.MaxRadius, stop);
    }

    private static GearPoint? Cam1Origin(CameraFrame frame)
    {
        var w = frame.Image.PixelWidth;
        var h = frame.Image.PixelHeight;
        return (long)w * 480 == (long)h * 640
            ? new((int)Math.Round(529.0 * w / 640), (int)Math.Round(105.0 * h / 480), w, h) : null;
    }
}
