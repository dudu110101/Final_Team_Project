using System.Diagnostics;

namespace Teaching.Core;

public enum JogOutcome { Released, Limit, Interrupted }

public sealed class JogHandle
{
    private readonly Action renew;
    private readonly Func<Task> end;
    public Task<JogOutcome> Completion { get; }

    internal JogHandle(Task<JogOutcome> completion, Action renew, Func<Task> end)
    {
        Completion = completion;
        this.renew = renew;
        this.end = end;
    }

    public void Renew() => renew();
    public Task EndAsync() => end();
}

public sealed partial class MotorSession
{
    private const int HoldObservationMs = 100;
    private const int KeepIntervalMs = 50;

    public Task<JogHandle> StartJogAsync(int axis, int direction, int speedUsPerSecond)
    {
        if (axis is < 0 or > 5 || direction is not (-1 or 1) ||
            speedUsPerSecond is < 1 or > MotionSettings.MaxSpeedUsPerSecond)
            throw new TeachingException("INVALID", "조그의 모터 번호, 펄스 증감 방향과 µs/초 속도를 확인하세요.");
        lock (gate)
        {
            var link = RequireReadyLocked(allowOff: false);
            var positions = link.State!.PositionUs!;
            var limit = link.Settings.Limits[axis];
            var boundaryUs = direction > 0 ? limit.MaxUs : limit.MinUs;
            if (positions[axis] == boundaryUs)
                throw new TeachingException("LIMIT", $"M{axis + 1} {boundaryUs}µs 한계에 도달했습니다.");

            var jog = new JogRun(NextCommandIdLocked(link), axis, direction, boundaryUs, positions.ToArray(), link.LastPing + 1);
            link.Jog = jog;
            link.IdleMessage = null;
            var speed = Math.Min(speedUsPerSecond, limit.MaxUsPerSecond);
            var data = $"axis={Number(axis + 1)},direction={(direction > 0 ? "+" : "-")},speed_us_per_s={Number(speed)}";
            SendLocked(link, Frame(link, "JSTART", jog.Id, data), jog.Id, "JSTART", data);
            return Task.FromResult(new JogHandle(jog.Completion.Task, () => ObserveJog(link, jog),
                () => RequestJogEnd(link, jog)));
        }
    }

    private void ObserveJog(Link link, JogRun jog)
    {
        lock (gate)
        {
            if (!ReferenceEquals(current, link) || !ReferenceEquals(link.Jog, jog)
                || link.Stop is not null || link.Disconnecting || jog.End is not null || jog.Result is not null)
                return;
            if (ObservationExpired(jog))
            {
                EndJogLocked(link, jog);
                return;
            }
            jog.LastObservation = Stopwatch.GetTimestamp();
            // Permit a short hold to reach the device as soon as JSTART is acknowledged.
            TryKeepJogLocked(link, jog);
        }
    }

    private Task RequestJogEnd(Link link, JogRun jog)
    {
        lock (gate)
        {
            if (ReferenceEquals(current, link) && ReferenceEquals(link.Jog, jog)
                && link.Stop is null && !link.Disconnecting && jog.Result is null)
                EndJogLocked(link, jog);
            return jog.Completion.Task;
        }
    }

    private void EndJogLocked(Link link, JogRun jog)
    {
        if (jog.End is not null) return;
        var ending = new Pending(NextCommandIdLocked(link), "JEND", null, null, 0);
        jog.End = ending;
        var data = Number(jog.Id);
        SendLocked(link, Frame(link, "JEND", ending.Id, data), ending.Id, "JEND", data);
    }

    private Task? MaintainJogLocked(Link link)
    {
        if (link.Jog is not { End: null, Result: null } jog || link.Stop is not null || link.Disconnecting)
            return null;
        if (ObservationExpired(jog))
        {
            EndJogLocked(link, jog);
            return link.WriteTail;
        }
        return TryKeepJogLocked(link, jog);
    }

    private Task? TryKeepJogLocked(Link link, JogRun jog)
    {
        var now = Stopwatch.GetTimestamp();
        if (!jog.Acknowledged || jog.LastObservation == 0 || !link.WriteTail.IsCompleted
            || Stopwatch.GetElapsedTime(jog.LastObservation, now).TotalMilliseconds >= HoldObservationMs
            || Stopwatch.GetElapsedTime(jog.LastKeep, now).TotalMilliseconds < KeepIntervalMs)
            return null;
        if (jog.KeepSequence == int.MaxValue)
        {
            EndJogLocked(link, jog);
            return link.WriteTail;
        }
        jog.LastKeep = now;
        var sequence = ++jog.KeepSequence;
        return SendLocked(link, Frame(link, "JKEEP", jog.Id, Number(sequence)), jog.Id, "JKEEP", Number(sequence));
    }

    private static bool ObservationExpired(JogRun jog) =>
        Stopwatch.GetElapsedTime(jog.LastObservation == 0 ? jog.Created : jog.LastObservation).TotalMilliseconds >= HoldObservationMs;

    private static bool JogTimedOut(JogRun? jog)
    {
        if (jog is null) return false;
        if (jog.End is { } end) return Expired(end);
        if (jog.Result is not null) return Stopwatch.GetElapsedTime(jog.ResultAt).TotalMilliseconds >= StateMs;
        return !jog.Acknowledged && Stopwatch.GetElapsedTime(jog.Created).TotalMilliseconds >= AckMs;
    }

    private bool ProcessJogReplyLocked(Link link, string kind, int id, string value)
    {
        if (link.Jog is not { } jog) return false;
        if (jog.End is { } ending && ending.Id == id)
        {
            if (link.Stop is not null) return true;
            if (kind == "ACK") ProcessAckLocked(ending, value);
            else if (kind == "DONE") ProcessDoneLocked(link, ending, value);
            else if (kind == "ERR" && ending.Phase == ReplyPhase.Ack)
                RecoverLocked(link, new("JOG_END", "조그 종료를 확인할 수 없습니다. 실제 상태를 확인한 뒤 다시 연결하세요."));
            return true;
        }
        if (jog.Id != id) return false;

        switch (kind)
        {
            case "ACK" when !jog.Acknowledged && jog.Result is null
                && Stopwatch.GetElapsedTime(jog.Created).TotalMilliseconds < AckMs
                && ParseAppliedMs(value, out var appliedMs) && appliedMs == 0:
                jog.Acknowledged = true;
                AddLog("수신", jog.Id, "ACK", value);
                if (jog.End is null && link.Stop is null && !ObservationExpired(jog))
                    TryKeepJogLocked(link, jog);
                break;
            case "DONE" when jog.Result is null &&
                (value is "EXPIRED" or "STOPPED" || jog.Acknowledged && value is "RELEASED" or "LIMIT"):
                AddLog("수신", jog.Id, "DONE", value);
                jog.Result = value;
                jog.ResultAt = Stopwatch.GetTimestamp();
                jog.FirstUsableState = link.LastPing + 1;
                if (value is "EXPIRED" or "STOPPED")
                {
                    needsRecovery = true;
                    link.HaltMessage = value == "EXPIRED"
                        ? "조그 유지 신호가 끊겨 정지했습니다. 출력과 작업대를 확인한 뒤 복구를 누르세요."
                        : "조그가 중단되었습니다. 출력과 작업대를 확인한 뒤 복구를 누르세요.";
                }
                break;
            case "ERR" when !jog.Acknowledged && jog.Result is null:
                // An already-requested higher-ID end intentionally fences a late start.
                // The end still needs its own acknowledgement and a fresh state.
                if (value == "DUP" && jog.End is not null)
                {
                    AddLog("수신", jog.Id, "ERR", value);
                    break;
                }
                if (value is "LIMIT" or "INVALID" or "BUSY" or "OFF" or "CONFIG" or "HALTED" or "DUP" or "SESSION")
                {
                    AddLog("수신", jog.Id, "ERR", value);
                    if (link.Stop is not null) break;
                    if (value is "DUP" or "SESSION")
                    {
                        RecoverLocked(link, new(value, "조그 명령 번호 또는 세션이 바뀌었습니다. 다시 연결하세요."));
                        break;
                    }
                    jog.Failure = new(value, value == "LIMIT"
                        ? $"M{jog.Axis + 1} 펄스 한계에 도달했습니다."
                        : "Mega가 조그 시작을 거절했습니다. 최신 출력과 조그 설정을 확인하세요.");
                    jog.Result = "REJECTED";
                    jog.ResultAt = Stopwatch.GetTimestamp();
                    jog.FirstUsableState = link.LastPing + 1;
                    if (value == "HALTED") needsRecovery = true;
                }
                break;
        }
        return true;
    }

    private void ConfirmJogLocked(Link link, int sequence, MotorMode mode, int[]? positionUs)
    {
        if (link.Jog is not { } jog || link.Stop is not null) return;
        if (sequence < jog.FirstUsableState ||
            jog.End is { } end && (end.Phase != ReplyPhase.State || sequence < end.FirstUsableState))
            return;

        if (jog.Result == "REJECTED")
        {
            FinishJogLocked(link, jog, JogOutcome.Interrupted, jog.Failure);
            return;
        }
        if (mode == MotorMode.Halted)
        {
            link.HaltMessage ??= "조그가 중단되었습니다. 출력과 작업대를 확인한 뒤 복구를 누르세요.";
            FinishJogLocked(link, jog, JogOutcome.Interrupted);
            return;
        }
        if (mode != MotorMode.Idle || positionUs is null || jog.Result is "EXPIRED" or "STOPPED")
            return;
        var atLimit = positionUs[jog.Axis] == jog.BoundaryUs;
        if (jog.Result == "LIMIT" && !atLimit) return;
        // An acknowledged higher-ID end fences the start, even when the optional
        // terminal reply for that start was lost or the end arrived first.
        if (jog.End is null && !atLimit) return;
        if (atLimit)
            link.IdleMessage = $"M{jog.Axis + 1} {(jog.Direction > 0 ? "최대" : "최소")} 펄스 {jog.BoundaryUs}µs 도달";
        FinishJogLocked(link, jog, atLimit ? JogOutcome.Limit : JogOutcome.Released);
    }

    private static void FinishJogLocked(Link link, JogRun jog, JogOutcome outcome, TeachingException? failure = null)
    {
        link.Jog = null;
        if (failure is not null) jog.Completion.TrySetException(failure);
        else jog.Completion.TrySetResult(outcome);
    }

    private sealed class JogRun(int id, int axis, int direction, int boundaryUs, int[] startUs, int firstUsableState)
    {
        public int Id { get; } = id;
        public int Axis { get; } = axis;
        public int Direction { get; } = direction;
        public int BoundaryUs { get; } = boundaryUs;
        public int[] StartUs { get; } = startUs;
        public long Created { get; } = Stopwatch.GetTimestamp();
        public long LastObservation { get; set; }
        public long LastKeep { get; set; }
        public int KeepSequence { get; set; }
        public bool Acknowledged { get; set; }
        public Pending? End { get; set; }
        public string? Result { get; set; }
        public long ResultAt { get; set; }
        public int FirstUsableState { get; set; } = firstUsableState;
        public TeachingException? Failure { get; set; }
        public TaskCompletionSource<JogOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
