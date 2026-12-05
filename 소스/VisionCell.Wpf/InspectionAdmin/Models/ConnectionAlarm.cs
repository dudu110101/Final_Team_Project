namespace VisionCell.InspectionAdmin.Models;

public sealed record ConnectionAlarm(DateTime OccurredAt, Camera Camera, bool Recovered)
{
    public string Time => OccurredAt.ToString("MM-dd HH:mm:ss");
    public string Channel => $"{Camera.Channel} · {Camera.Name}";
    public string Event => Recovered ? "연결 복구" : "연결 끊김";
    public string Detail => Recovered ? "실시간 영상을 다시 표시합니다." : "실시간 영상을 표시할 수 없습니다.";
}
