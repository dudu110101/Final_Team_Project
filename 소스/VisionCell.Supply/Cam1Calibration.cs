using OpenCvSharp;
using Teaching.Core;
using Point = System.Windows.Point;

namespace VisionCell.Supply;

internal sealed class Cam1Calibration
{
    internal const int Width = 640;
    internal const int Height = 480;
    internal const string MarkersMissing = "기준점 확인 대기";
    internal static CameraProfile Profile { get; } = new("http://192.168.1.40:8776/frame.jpg",
        "CAM1-H-a1f7b8e866d941529b1da3e200f15956");

    internal static VisionOptions GearDetection { get; } = new(CameraSetup: Profile.Setup,
        DetectWhiteGear: true, WhiteThreshold: 190, MinWhiteArea: 300, MaxWhiteArea: 50000);

    private static readonly Point[] ReferenceCenters =
    [
        new(84.02355072463767, 57.60411338448422),
        new(558.1640395124001, 56.13072719630097),
        new(557.8823781375824, 415.66289728433134),
        new(81.95833333333333, 416.6289007092198),
    ];

    private Point[]? lastObservedCenters;
    private long transportContinuity = -1;
    private long calibrationContinuity;
    private bool wasAligned;

    internal CameraFrame Process(CameraFrame frame)
    {
        if (transportContinuity != frame.Continuity)
        {
            transportContinuity = frame.Continuity;
            lastObservedCenters = null;
            wasAligned = false;
        }

        if (frame.Image.PixelWidth != Width || frame.Image.PixelHeight != Height)
            return Preview(frame, "CAM1 보정 해상도 대기 · 640×480");

        try
        {
            var aligned = CameraCalibrationVision.Align(frame.Image, ReferenceCenters);
            if (aligned is not null)
            {
                lastObservedCenters = aligned.ObservedStickerCenters;
                wasAligned = true;
                return frame with { Image = aligned.Image, StickerRegions = aligned.StickerRegions,
                    CalibrationContinuity = calibrationContinuity };
            }

            var preview = lastObservedCenters is { } centers
                ? frame with { Image = CameraCalibrationVision.AlignPreview(frame.Image, centers, ReferenceCenters) }
                : frame;
            return Preview(preview, MarkersMissing);
        }
        catch (Exception ex) when (ex is OpenCVException or ArgumentException or InvalidOperationException
            or System.Runtime.InteropServices.COMException or TypeInitializationException or DllNotFoundException
            or BadImageFormatException or EntryPointNotFoundException)
        {
            return Preview(frame, "CAM1 보정 오류 · 영상과 보정 모듈을 확인하세요");
        }
    }

    private CameraFrame Preview(CameraFrame frame, string notice)
    {
        if (wasAligned) calibrationContinuity++;
        wasAligned = false;
        return frame with { CalibrationNotice = notice, CalibrationContinuity = calibrationContinuity };
    }
}
