using Teaching.Core;
using System.IO;
using System.Text.Json;
namespace VisionCell.Supply;

public sealed record VisionOptions(int MinRadius = 38, int MaxRadius = 75, int RoiX = 0, int RoiY = 0,
    int RoiWidth = 0, int RoiHeight = 0, string CameraSetup = "", int MatchTolerancePixels = 10,
    bool DetectWhiteGear = false, int WhiteThreshold = 190, int MinWhiteArea = 300, int MaxWhiteArea = 50000,
    bool InterpolateCircles = false)
{
    public const int MaximumWhiteArea = 4 * 1024 * 1024;

    public PixelRegion RegionFor(int width, int height)
    {
        if (RoiWidth == 0 && RoiHeight == 0)
            return new(0, 0, width, height);
        if (RoiX > width - RoiWidth || RoiY > height - RoiHeight)
            throw new TeachingException("ROI", $"검출 영역이 {width}×{height} 영상 범위를 벗어났습니다. 검출 설정에서 영역을 줄이거나 전체 영상을 선택하세요.");
        return new(RoiX, RoiY, RoiWidth, RoiHeight);
    }

    public void Validate()
    {
        if (MinRadius is < 4 or > 2048 || MaxRadius < MinRadius || MaxRadius > 2048)
            throw new TeachingException("VISION", "반지름은 4~2048px이며 최대값이 최소값 이상이어야 합니다.");
        if (RoiX is < 0 or > 4095 || RoiY is < 0 or > 4095 || RoiWidth is < 0 or > 4096
            || RoiHeight is < 0 or > 4096 || (RoiWidth == 0) != (RoiHeight == 0))
            throw new TeachingException("VISION", "검출 영역의 크기와 위치를 확인하세요.");
        if (CameraSetup is null || CameraSetup.Length > 80 || CameraSetup.Any(char.IsControl)
            || MatchTolerancePixels is < 0 or > CameraMatcher.MaximumTolerancePixels)
            throw new TeachingException("VISION", "카메라 프로필 이름과 매칭 허용 오차(0~100px)를 확인하세요.");
        if (WhiteThreshold is < 1 or > 255 || MinWhiteArea < 1 || MaxWhiteArea < MinWhiteArea || MaxWhiteArea > MaximumWhiteArea)
            throw new TeachingException("VISION", "흰색 검출의 밝기와 면적 범위를 확인하세요.");
    }
}

public sealed record GripperSettings(int OpenUs = 1050, int CloseUs = 1400);
