namespace VisionCell.Wpf.Models;

public enum DriveState { Running, Stopped }

public sealed class InspectionLine
{
    public static readonly Camera[] Cameras =
    [
        new(0, "공급부"),
        new(1, "외관 높이 검사"),
        new(2, "적재부")
    ];

    public DriveState Drive { get; private set; } = DriveState.Stopped;
    public string DriveLabel => Drive == DriveState.Running ? "가동 중" : "정지";
    public void SetDrive(DriveState state) => Drive = state;
}
