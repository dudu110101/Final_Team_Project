using System.ComponentModel;

namespace VisionCell.Wpf;

// UI-thread observations only. Device control and inspection keep their own deadlines.
public sealed class ConnectionDisplay : INotifyPropertyChanged
{
    private const int MissLimit = 9;
    private bool monitoring, received;
    private int misses;
    public string Status { get; private set; } = "미연결";
    public bool IsLost => Status == "연결 끊김";
    public bool IsOnline => Status == "연결 정상";
    public DateTimeOffset? LastResponse { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Begin()
    {
        monitoring = true;
        received = false;
        misses = 0;
        LastResponse = null;
        SetStatus("연결 확인 중");
    }

    internal void End()
    {
        monitoring = received = false;
        misses = 0;
        LastResponse = null;
        SetStatus("미연결");
    }

    internal void Received()
    {
        if (!monitoring) return;
        received = true;
        misses = 0;
        LastResponse = DateTimeOffset.Now;
        SetStatus("연결 정상");
    }

    // Called once per second, regardless of how many frame or command requests ran.
    internal void Check()
    {
        if (!monitoring) return;
        if (!received)
        {
            misses = Math.Min(misses + 1, MissLimit);
            SetStatus(misses == MissLimit ? "연결 끊김" : "재확인 중");
        }
        received = false;
    }

    private void SetStatus(string status)
    {
        if (Status == status) return;
        Status = status;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    internal static string Combined(ConnectionDisplay top, ConnectionDisplay side)
    {
        if (top.IsLost || side.IsLost) return "연결 끊김";
        if (top.IsOnline && side.IsOnline) return "연결 정상";
        if (top.Status == "재확인 중" || side.Status == "재확인 중") return "재확인 중";
        return top.Status == "미연결" && side.Status == "미연결" ? "미연결" : "연결 확인 중";
    }
}
