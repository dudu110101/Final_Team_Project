namespace VisionCell.Wpf.Models;

public sealed record Camera(int Index, string Name)
{
    public string Channel => $"CAM {Index + 1}";
}
