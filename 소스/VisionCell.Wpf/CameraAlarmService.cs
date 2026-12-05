using System.Collections.Specialized;
using VisionCell.InspectionAdmin.Models;
using VisionCell.InspectionAdmin.Services;
using ConnectionAlarm = VisionCell.Wpf.Models.ConnectionAlarm;

namespace VisionCell.Wpf;

internal sealed class CameraAlarmService : RealInspectionService
{
    private readonly StationViewModel _station;
    private ConnectionAlarm? _selected;
    private InspectionAlarm? _selectedSnapshot;

    public CameraAlarmService(StationViewModel station)
    {
        _station = station;
        station.AlarmHistory.CollectionChanged += OnHistoryChanged;
        station.PropertyChanged += OnStationChanged;
    }

    public override event Action? SnapshotChanged;
    public override int ActiveAlarmCount => _station.ActiveAlarmCount;
    public override string CameraStatus(int channel) => _station.CameraVideoStatus(channel);

    public override IReadOnlyList<InspectionAlarm> Alarms
    {
        get
        {
            var history = _station.AlarmHistory;
            var alarms = history.Where(alarm => !alarm.Recovered).Select(alarm => _selectedSnapshot is { } selected && selected.Id == alarm.Id
                ? selected : ToInspectionAlarm(alarm)).ToList();
            if (_selectedSnapshot is { } selected && !alarms.Any(alarm => alarm.Id == selected.Id))
                alarms.Insert(0, selected);
            return alarms;
        }
    }

    public InspectionAlarm Select(ConnectionAlarm alarm)
    {
        _selected = alarm;
        return _selectedSnapshot = ToInspectionAlarm(alarm);
    }

    private InspectionAlarm ToInspectionAlarm(ConnectionAlarm alarm)
    {
        var history = _station.AlarmHistory;
        var recovery = history.LastOrDefault(item => item.Id > alarm.Id &&
            item.Camera.Index == alarm.Camera.Index && item.Recovered);
        var resolvedAt = alarm.Recovered ? alarm.OccurredAt : recovery?.OccurredAt;
        return new InspectionAlarm(alarm.Id, "CAMERA_VIDEO_LOST", $"{alarm.Channel} · {alarm.Detail}",
            alarm.OccurredAt, resolvedAt is null, ResolvedAt: resolvedAt);
    }

    private void OnHistoryChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_selected is { } selected && _selectedSnapshot?.ResolvedAt is null)
            _selectedSnapshot = ToInspectionAlarm(selected);
    }

    private void OnStationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "") SnapshotChanged?.Invoke();
    }

    public override void Dispose()
    {
        _station.AlarmHistory.CollectionChanged -= OnHistoryChanged;
        _station.PropertyChanged -= OnStationChanged;
    }
}
