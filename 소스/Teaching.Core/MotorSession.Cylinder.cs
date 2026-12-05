using System.Diagnostics;

namespace Teaching.Core;

public sealed partial class MotorSession
{
    public Task EnableCylinderAsync()
    {
        lock (gate)
        {
            var link = RequireReadyLocked(allowOff: true);
            return IssueLocked(link, "CYLIO", target: link.State?.PositionUs);
        }
    }
    public sealed record CylinderState(bool Detected, int Phase, int Cycle, long ReceivedAt);
    public CylinderState? Cylinder
    {
        get
        {
            lock (gate) return current?.Cylinder is { } state &&
                Stopwatch.GetElapsedTime(state.ReceivedAt).TotalMilliseconds < 1000 ? state : null;
        }
    }

    public async Task StartCylinderAsync(CancellationToken cancellationToken)
    {
        if (await TryStartDetectedCylinderAsync(cancellationToken).ConfigureAwait(false) is null)
            throw new TeachingException("INPUT", "최신 센서 감지와 실린더 대기 상태를 확인하세요.");
    }

    // A healthy but empty inlet sends no command. The returned ID identifies this stroke in CSTATE.
    public async Task<int?> TryStartDetectedCylinderAsync(CancellationToken cancellationToken)
    {
        int id;
        Task accepted;
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var link = RequireReadyLocked(allowOff: false);
            var inlet = Cylinder ?? throw new TeachingException("LINK", "실린더 센서 응답이 끊겼습니다.");
            if (inlet.Phase is not (0 or 4))
                throw new TeachingException("STATE", "실린더 대기 상태와 원점을 확인하세요.");
            if (!inlet.Detected) return null;
            accepted = IssueLocked(link, "CYL", target: link.State!.PositionUs);
            id = link.CommandId;
        }
        await accepted.ConfigureAwait(false);
        return id;
    }

    public async Task<int> StartManualCylinderAsync(CancellationToken token)
    {
        int id;
        Task accepted;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            var link = RequireReadyLocked(allowOff: false);
            if (Cylinder is not { Phase: 0 or 4 } ||
                !link.State!.PositionUs!.Take(5).SequenceEqual(link.Settings.Limits.Take(5).Select(l => l.InitialUs)))
                throw new TeachingException("INPUT", "실린더 대기 상태와 M1~M5 초기 자세를 확인하세요.");
            accepted = IssueLocked(link, "CYLMAN", target: link.State.PositionUs);
            id = link.CommandId;
        }
        await accepted.ConfigureAwait(false);
        return id;
    }
}
