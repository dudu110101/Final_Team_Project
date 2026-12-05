namespace VisionCell.Wpf.Models;

public sealed record ConnectionAlarm(DateTime OccurredAt, Camera Camera, bool Recovered)
{
    public long Id { get; init; }
    public string Time => OccurredAt.ToString("MM-dd HH:mm:ss");
    public string Channel => $"{Camera.Channel} · {Camera.Name}";
    public string Event => Recovered ? "연결 복구" : "연결 끊김";
    public string Detail => "카메라" + (Recovered ? " · 영상 수신 복구" : " · 영상 수신 끊김");
}
