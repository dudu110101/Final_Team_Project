using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin.Services;

/// <summary>검사 내부의 유효 전이만 허용합니다. 전체 라인 공정을 제어하지 않습니다.</summary>
public sealed class InspectionStateMachine
{
    private readonly object _sync = new();
    private readonly List<InspectionTransition> _history = [];
    private InspectionState _state = InspectionState.IDLE;

    public InspectionState State { get { lock (_sync) return _state; } }
    public IReadOnlyList<InspectionTransition> History { get { lock (_sync) return _history.ToArray(); } }
    public event Action<InspectionTransition>? StateChanged;

    public bool TryTransition(InspectionState next, string reason)
    {
        InspectionTransition transition;
        lock (_sync)
        {
            bool allowed = (_state, next) switch
            {
                (InspectionState.IDLE, InspectionState.READY) => true,
                (InspectionState.READY, InspectionState.CAPTURING) => true,
                (InspectionState.CAPTURING, InspectionState.INSPECTING) => true,
                (InspectionState.CAPTURING, InspectionState.READY) => true,
                (InspectionState.INSPECTING, InspectionState.REPORTING) => true,
                (InspectionState.REPORTING, InspectionState.COMPLETE) => true,
                (InspectionState.COMPLETE, InspectionState.READY) => true,
                (InspectionState.ERROR, InspectionState.IDLE) => true,
                (InspectionState.READY or InspectionState.CAPTURING or InspectionState.INSPECTING
                    or InspectionState.REPORTING or InspectionState.COMPLETE, InspectionState.IDLE) => true,
                (InspectionState.IDLE or InspectionState.READY or InspectionState.CAPTURING or InspectionState.INSPECTING
                    or InspectionState.REPORTING or InspectionState.COMPLETE, InspectionState.ERROR) => true,
                _ => false
            };
            if (!allowed) return false;
            transition = new(DateTimeOffset.Now, _state, next, reason);
            _state = next;
            _history.Add(transition);
            if (_history.Count > 100) _history.RemoveAt(0);
        }
        StateChanged?.Invoke(transition);
        return true;
    }
}
