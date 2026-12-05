using System.Collections.ObjectModel;

namespace VisionCell.Wpf.Models;

public sealed partial class AgvVehicle
{
    private Agv1LiveMonitor? _agv1;
    public bool IsAgv1Paused => _agv1?.Snapshot?.State == "paused";
    public string Agv1StartLabel => IsAgv1Paused ? "▶  AGV 1 재개" : "▶  AGV 1 시작";
    public string Agv1Task => _agv1 is { Online: true } ? _agv1.Task : "—";
    public bool ShowAgv1Marker => _agv1 is { Online: true, Snapshot.Marker: 4 };

    internal void EnableAgv1Live(bool reset)
    {
        if (_agv1 is null || reset)
        {
            _agv1 = new();
            LastLiveResponse = null;
        }
        IsLive = true;
        Notify();
    }

    internal void ApplyAgv1(Agv1Snapshot snapshot)
    {
        LastLiveResponse = DateTimeOffset.Now;
        _agv1!.Apply(snapshot);
        Notify();
    }

    internal void LoseAgv1Connection()
    {
        if (_agv1 is null) return;
        _agv1.Online = false;
        Notify();
    }

    private sealed class Agv1LiveMonitor
    {
        internal bool Online { get; set; }
        internal Agv1Snapshot? Snapshot { get; private set; }
        internal int Delivered { get; private set; }
        internal string LastUpdate { get; private set; } = "—";
        internal ObservableCollection<AgvEvent> History { get; } = [];

        internal int Marker => Snapshot?.Marker ?? 0;
        internal double Progress => Marker / 4d;
        internal string Connection => Online ? "AGV 1 실차 연결" : "AGV 1 ESP-01 응답 대기";
        internal string State => !Online ? "연결 확인 중" : Snapshot!.State switch
        {
            "starting" => "시작 요청 처리 중",
            "running" => Stage,
            "paused" => "일시정지",
            "completed" => "복귀 완료",
            "fault" => Snapshot.Fault == "line_lost" ? "라인 이탈 · 오류 정지" : "운행 오류",
            _ => "출발 대기",
        };

        internal string Position => Snapshot switch
        {
            null or { State: "idle" } => "—",
            { Marker: 4 } => "설비",
            _ => Marker switch { 0 => "정상 팔레트 적재로", 1 => "빈 팔레트 하역로", _ => "설비 복귀로" },
        };

        internal string Target => Snapshot is null ? "—" : Marker switch
        {
            0 => "정상 팔레트 적재대",
            1 => "빈 팔레트 하역대",
            _ => "설비",
        };

        internal string Stage => Marker switch
        {
            0 => "정상 팔레트 적재로 운행 중",
            1 => "빈 팔레트 하역로 운행 중",
            _ => "설비로 복귀 중",
        };

        internal string Job => Snapshot?.State is "running" or "paused" ?
            (Marker >= 2 ? "빈 팔레트" : "정상 팔레트") : "—";

        internal string Task => Snapshot is { State: "running" or "paused" } snapshot
            ? $"{(snapshot.State == "paused" ? "일시정지" : Stage)} · {ActionText(snapshot.Action)}"
            : State;

        private static string ActionText(string action) => action switch
        {
            "reverse" => "후진",
            "turn_left" => "좌회전",
            "turn_right" => "우회전",
            "follow" => "라인 주행",
            "fork" => "지게 동작",
            _ => "대기",
        };

        internal void Apply(Agv1Snapshot snapshot)
        {
            var previous = Snapshot;
            Snapshot = snapshot;
            Online = true;
            LastUpdate = DateTime.Now.ToString("HH:mm:ss");
            if (previous?.State == snapshot.State && previous.Marker == snapshot.Marker) return;
            if (previous is { State: "starting" or "running" or "paused" } && snapshot.State == "completed") Delivered++;
            if (snapshot.State is "idle" or "starting") return;
            History.Insert(0, new(LastUpdate, State, Position, Job));
            if (History.Count > 4) History.RemoveAt(4);
        }
    }
}
