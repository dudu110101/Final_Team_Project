using System.Collections.ObjectModel;
using System.ComponentModel;

namespace VisionCell.Wpf.Models;

public sealed record AgvEvent(string Time, string State, string Position, string Job);

/// <summary>AGV 2 운행 1회의 4단계 중 한 칸(작업자 화면 표시용).</summary>
public sealed record AgvStageView(string Number, string Name, string Time, bool Done, bool Current);

/// <summary>실제 차량에서 수신한 상태와 운행 이력을 표시합니다.</summary>
public sealed partial class AgvVehicle(string name, string duty, string pickup, string drop, bool isRejectVehicle = false)
    : INotifyPropertyChanged
{
    private Agv2Snapshot? _live;
    private bool _online;
    private long _lastLiveSequence;
    private readonly Dictionary<string, double> _lastLegSeconds = new();
    private Agv2Event? _departure;
    private double _estimatedFraction;
    private readonly ObservableCollection<AgvEvent> _history = [];
    private int _delivered;
    private string _lastUpdate = "—";

    public string Name { get; } = name;
    public bool IsRejectVehicle { get; } = isRejectVehicle;
    public bool IsLive { get; private set; }
    public bool IsOnline => _agv1?.Online ?? _online;
    public bool IsRunning => _agv1?.Snapshot?.Active == true || _live?.Active == true;
    public string ConnectionText => _agv1?.Connection ??
        (!IsLive ? $"{Name} 미연결" : _online ? "AGV 2 실차 연결" : "AGV 2 라파 응답 대기");
    public string LiftText => IsOnline && (_agv1?.Snapshot?.ForkAngle ?? _live?.Angle) is int angle ? $"{angle}° 명령" : "—";
    public string Duty { get; } = duty;
    public string Pickup { get; } = pickup;
    public string Drop { get; } = drop;
    public string Job => IsOnline ? _agv1?.Job ?? JobLabel(_live?.JobId) : "—";
    public int Delivered => _agv1?.Delivered ?? _delivered;
    public string DeliveredText => LastLiveResponse.HasValue ? $"{Delivered} 건" : "—";
    public string LastUpdate => _agv1?.LastUpdate ?? _lastUpdate;
    internal DateTimeOffset? LastLiveResponse { get; private set; }
    internal Agv2Snapshot? LiveReading => _online ? _live : null;
    public ObservableCollection<AgvEvent> History => _agv1?.History ?? _history;
    // 4 stages of the current AGV 2 run (same events the server shows in its AGV work log)
    private readonly DateTimeOffset?[] _stageTimes = new DateTimeOffset?[4];
    private string? _stageJob;
    public bool HasStages => IsRejectVehicle && IsLive;
    public IReadOnlyList<AgvStageView> Stages
    {
        get
        {
            bool running = IsLive && _online && _live?.State == "running";
            int next = Array.FindIndex(_stageTimes, t => t is null);
            return Enumerable.Range(0, 4).Select(i => new AgvStageView((i + 1).ToString(), Agv2Stages.Names[i],
                _stageTimes[i]?.ToLocalTime().ToString("HH:mm:ss") ?? (running && i == next ? "진행 중" : "대기"),
                _stageTimes[i] is not null, running && i == next)).ToList();
        }
    }
    public string State => !IsLive ? "미연결" : _agv1?.State ?? LiveState;
    public string Position => IsOnline ? _agv1?.Position ?? Agv2Text.Position(_live?.Position) : "—";
    public string Target => IsOnline ? _agv1?.Target ?? Agv2Text.Target(_live?.Position) : "—";

    public string RouteLeg => _live?.Position switch
    {
        "to_pickup" or "pickup" => "empty-pallet",
        "return" or "home" => "return",
        _ => "delivery",
    };

    public bool HighlightRoute => _online && _live?.Position is ("outbound" or "to_pickup" or "return");
    public bool ShowRouteMarker => HighlightRoute || (_online && _live?.Position is ("equipment" or "unload" or "pickup" or "home"));
    public bool ShowOverviewMarker => _agv1 is null ? ShowRouteMarker : _agv1 is { Online: true, Snapshot.State: not "idle" };
    public string RouteCaption => _live is null ? "위치 수신 대기" :
        !_online ? $"마지막 수신 · {Agv2Text.Position(_live.Position)}" : HighlightRoute ? $"추정 위치 · {Position}" : Position;

    public double RouteFraction => HighlightRoute ? _estimatedFraction : _live?.Position is "unload" or "pickup" or "home" ? 1 : 0;
    private double OverviewProgress => _agv1?.Progress ?? _live?.Position switch
    {
        "outbound" or "unload" => RouteFraction / 3,
        "to_pickup" or "pickup" => (1 + RouteFraction) / 3,
        "return" or "home" => (2 + RouteFraction) / 3,
        _ => 0,
    };
    public double OverviewTrackWidth => ShowOverviewMarker ? 308 * OverviewProgress : 0;
    public double OverviewMarkerLeft => 26 + OverviewTrackWidth;
    public string OverviewProgressText => !IsOnline ? "위치 수신 대기" : _agv1 is not null
        ? $"정지선 통과  {_agv1.Marker}/4" : ShowRouteMarker ? $"추정 진행률  {Math.Floor(OverviewProgress * 100):0}%" : "위치 확인 전";

    private string LiveState => !_online ? "연결 끊김" : _live?.State switch
    {
        "running" => Agv2Text.Action(_live.Action, _live.Angle),
        "stopping" => "정지 요청 처리 중",
        "stopped" => "정지 명령 처리됨",
        "completed" => "복귀 완료",
        "fault" => _live.MotorStopped == true ? "운행 오류 · 정지 명령 처리됨" : "운행 오류 · 정지 확인 필요",
        _ => "출발 대기",
    };

    internal void ResetLive()
    {
        IsLive = true;
        _live = null;
        _online = false;
        _lastLiveSequence = 0;
        _departure = null;
        _estimatedFraction = 0;
        _lastLegSeconds.Clear();
        Array.Clear(_stageTimes);
        _stageJob = null;
        History.Clear();
        _delivered = 0;
        _lastUpdate = "—";
        LastLiveResponse = null;
        Notify();
    }

    internal void ApplyLive(Agv2Snapshot snapshot)
    {
        if (_live is not null && _live.JournalId != snapshot.JournalId) ResetLive();
        if (_live?.JobId != snapshot.JobId || _live?.Position != snapshot.Position) _estimatedFraction = 0;
        _live = snapshot;
        if (snapshot.JobId is { } currentJob && currentJob != _stageJob)
        {
            Array.Clear(_stageTimes);
            _stageJob = currentJob;
        }
        _online = true;
        _lastUpdate = DateTime.Now.ToString("HH:mm:ss");
        LastLiveResponse = DateTimeOffset.Now;
        foreach (var item in snapshot.Events)
        {
            if (item.Sequence <= _lastLiveSequence) continue;
            _lastLiveSequence = item.Sequence;
            RememberTravelTime(item);
            if (snapshot.JobId is null || item.JobId == snapshot.JobId) RememberStage(item);
            if (item.Kind == "completed") _delivered++;
            History.Insert(0, new AgvEvent(item.OccurredAt.ToLocalTime().ToString("HH:mm:ss"),
                item.Step > 0 ? Agv2Stages.Names[item.Step - 1] : Agv2Text.Action(item.Kind, item.Angle), Agv2Text.Position(item.Position), JobLabel(item.JobId)));
            if (History.Count > 4) History.RemoveAt(4);
        }
        Notify();
    }

    // Latest AGV 2 state for the central server; null while the Pi does not answer or this is not a real AGV 2 link.
    internal Agv2LiveReport? LiveReport() => HasStages && _online && _live is { } live
        ? new Agv2LiveReport(live.State, live.Position, Agv2Text.Position(live.Position), LiveState, live.Angle, live.JobId, true,
            Math.Round(OverviewProgress, 3))
        : null;

    private void RememberStage(Agv2Event item)
    {
        // a new run (new job, or the start of one) begins with all four stages open
        if (item.Kind == "started" || (item.Step > 0 && item.JobId != _stageJob))
        {
            Array.Clear(_stageTimes);
            _stageJob = item.JobId;
        }
        if (item.Step > 0) _stageTimes[item.Step - 1] ??= item.OccurredAt;
    }

    private void RememberTravelTime(Agv2Event item)
    {
        if (item.Kind == "moving") _departure = item;
        if (item.Kind != "marker_stop" || _departure is not { } departure ||
            item.JobId != departure.JobId) return;
        _departure = null;
        var seconds = (item.OccurredAt - departure.OccurredAt).TotalSeconds;
        if (seconds is >= 1 and <= 90)
            _lastLegSeconds[departure.Position] = seconds;
    }

    internal void AdvanceLiveMap(double seconds)
    {
        if (!_online || _live is not { State: "running" } live || !HighlightRoute) return;
        const double beforeStopLine = 0.94;
        var fallback = live.Position switch { "outbound" => 14.0, "to_pickup" => 11.0, _ => 9.0 };
        var fraction = Math.Min(beforeStopLine, _estimatedFraction + seconds / _lastLegSeconds.GetValueOrDefault(live.Position, fallback));
        if (fraction == _estimatedFraction) return;
        _estimatedFraction = fraction;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RouteFraction)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OverviewTrackWidth)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OverviewMarkerLeft)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OverviewProgressText)));
    }

    internal void LoseLiveConnection()
    {
        _online = false;
        Notify();
    }

    private static string JobLabel(string? job) => job is null ? "—" : job[..Math.Min(job.Length, 8)];

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
