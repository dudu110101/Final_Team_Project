using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin.Services;

public sealed class InspectionAlarmManager
{
    private readonly List<InspectionAlarm> _alarms = [];
    private long _sequence;
    public IReadOnlyList<InspectionAlarm> History => _alarms.AsEnumerable().Reverse().ToArray();
    public int UnresolvedCount => _alarms.Count(a => a.ResolvedAt == null);
    public bool CanRecover => _alarms.All(a => a.ResolvedAt != null || (!a.CauseActive && a.Acknowledged));
    public void SetCause(string code, bool active, string description)
    {
        int index = _alarms.FindLastIndex(a => a.Code == code && a.ResolvedAt == null);
        if (index >= 0)
        {
            var current = _alarms[index];
            _alarms[index] = current with { CauseActive = active, Acknowledged = active && !current.CauseActive ? false : current.Acknowledged };
        }
        else if (active)
        {
            _alarms.Add(new(++_sequence, code, description, DateTimeOffset.Now, true));
            if (_alarms.Count > 200)
            {
                int resolved = _alarms.FindIndex(a => a.ResolvedAt != null);
                if (resolved >= 0) _alarms.RemoveAt(resolved);
            }
        }
    }
    public void AcknowledgeAll()
    {
        for (int i = 0; i < _alarms.Count; i++)
            if (_alarms[i].ResolvedAt == null) _alarms[i] = _alarms[i] with { Acknowledged = true };
    }
    public bool Recover()
    {
        if (!CanRecover) return false;
        for (int i = 0; i < _alarms.Count; i++)
            if (_alarms[i].ResolvedAt == null) _alarms[i] = _alarms[i] with { ResolvedAt = DateTimeOffset.Now };
        return true;
    }
}
