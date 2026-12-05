using System.IO;
using System.Text.Json;
using Teaching.Core;

namespace VisionCell.Supply;

public sealed record Cam1Settings(string Host, int ControlPort, int CameraPort, string CalibrationSource,
    MotionSettings Motion, VisionOptions Vision, GripperSettings Gripper)
{
    public static Cam1Settings Load(string path)
    {
        var settings = JsonSerializer.Deserialize<Cam1Settings>(File.ReadAllText(path))
            ?? throw new InvalidDataException("CAM1 설정을 읽을 수 없습니다.");
        settings.Validate();
        return settings;
    }

    public void Save(string path)
    {
        Validate();
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    internal void Validate()
    {
        if (Uri.CheckHostName(Host) == UriHostNameType.Unknown || ControlPort is < 1 or > 65535 ||
            CameraPort is < 1 or > 65535 || ControlPort == CameraPort)
            throw new InvalidDataException("공급부 Pi 주소와 서로 다른 제어·영상 포트를 확인하세요.");
        if (new CameraProfile(CalibrationSource, Vision?.CameraSetup ?? "") is not { IsValid: true } ||
            Motion is null || Vision is null || Gripper is null)
            throw new InvalidDataException("티칭 카메라 프로필과 동작 설정을 확인하세요.");
        if (string.Equals(CalibrationSource.Trim(), "simulation", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("실장비 CAM1의 카메라 보정 프로필을 선택하세요.");
        Motion.CheckedCopy();
        Vision.Validate();
        if (!Vision.DetectWhiteGear && !Vision.InterpolateCircles)
            throw new InvalidDataException("이 공급 모듈에는 흰색 기어 또는 원 보간 검출 설정이 필요합니다.");
        Motion.CheckTarget([.. Motion.Limits.Take(5).Select(limit => limit.InitialUs), Gripper.OpenUs]);
        Motion.CheckTarget([.. Motion.Limits.Take(5).Select(limit => limit.InitialUs), Gripper.CloseUs]);
    }
}
