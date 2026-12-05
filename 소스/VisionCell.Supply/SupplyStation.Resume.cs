using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Teaching.Core;

namespace VisionCell.Supply;

public sealed partial class SupplyStation
{
    private sealed class SupplyHold(string reason, MotorSession.CylinderState? inlet, bool emergency)
    {
        public string Reason { get; } = reason;
        public bool Emergency { get; } = emergency;
        public bool ResetConfirmed { get; set; }
        public MotorSession.CylinderState? Inlet { get; } = inlet;
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int[]? HeldPulses { get; set; }
    }

    // Main Start authorizes a return from a camera-only pause in this controller session.
    private sealed record CameraPause(CameraFeed Feed, CameraFrame Initial, long Revision, int[] Position,
        int CylinderCycle, int CylinderPhase, bool Detected)
    {
        internal TaskCompletionSource<long> Approved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private CameraPause? cameraPause;
    private Func<Task>? waitForCameraBeforeCommand;

    private bool SameCameraPauseEquipment(CameraPause pause) =>
        batchRun is { IsCancellationRequested: false } && !transition && !stopping && !disconnecting && !disposed &&
        supplyHold is null && ReferenceEquals(cameraFeed, pause.Feed) &&
        motors.Snapshot is { CanMove: true, Fresh: true, PositionUs: { } current } &&
        current.AsSpan().SequenceEqual(pause.Position) &&
        motors.Cylinder is { } cylinder && cylinder.Cycle == pause.CylinderCycle &&
        cylinder.Phase == pause.CylinderPhase && cylinder.Detected == pause.Detected;

    public bool CanResumeMainCamera => cameraPause is { } pause && !pause.Approved.Task.IsCompleted && SameCameraPauseEquipment(pause) &&
        pause.Feed.Snapshot is { ReturnFrame: { } frame } update && update.ConfigurationRevision == pause.Revision &&
        SameCameraGeometry(frame, pause.Initial);

    public Func<bool>? PrepareMainCameraResume()
    {
        VerifyAccess();
        if (cameraPause is not { } pause || !CanResumeMainCamera) return null;
        long continuity = pause.Feed.Snapshot.Continuity;
        return () =>
        {
            VerifyAccess();
            if (!ReferenceEquals(cameraPause, pause) || !SameCameraPauseEquipment(pause)) return false;
            var update = pause.Feed.Snapshot;
            return update.Continuity == continuity && update.ConfigurationRevision == pause.Revision &&
                update.ReturnFrame is { } frame && SameCameraGeometry(frame, pause.Initial) &&
                pause.Approved.TrySetResult(continuity);
        };
    }

    private async Task<bool> ReturnFromCameraStopAsync(CancellationToken token)
    {
        var stopped = motors.CapturePositionUs();
        var initial = activeMotion.Limits.Select(axis => axis.InitialUs).ToArray();
        var open = (int[])stopped.Clone();
        open[5] = settings.Gripper.OpenUs;
        var lift = (int[])initial.Clone();
        lift[0] = stopped[0]; // Keep the last reported base output until the lift command completes.

        async Task MoveStage(int[] expected, int[] target, string activity)
        {
            await WaitForSupplyResumeAsync(token);
            token.ThrowIfCancellationRequested();
            if (!motors.CapturePositionUs().SequenceEqual(expected))
                throw new TeachingException("STATE", "복귀 전 관절 명령값이 바뀌었습니다.");
            supplyActivity = activity;
            UpdateScreen();
            await motors.MoveAsync(target, activeMotion.InitMs, token);
            token.ThrowIfCancellationRequested();
            if (!motors.CapturePositionUs().SequenceEqual(target))
                throw new TeachingException("STATE", "복귀 단계 완료 응답을 확인할 수 없습니다.");
        }

        await MoveStage(stopped, open, "복귀 · 집게 열기");
        await MoveStage(open, lift, "복귀 · 팔 먼저 들어 올리기");
        await MoveStage(lift, initial, "복귀 · 받침대 초기 위치로");
        return true;
    }

    private enum SupplyStopAction { Abort, Hold, FinishCylinder }

    private SupplyHold? supplyHold;
    private TeachingException? runFailure;
    private Action? checkSupplyCamera;
    private SupplyStopAction supplyStopAction;
    private bool pauseAfterCylinder;
    private bool mainHold;

    public bool CanPauseMainLine => mainRunning && batchRun is { IsCancellationRequested: false } &&
        !transition && !stopping && !disconnecting && !disposed && faultCode is null && cameraPause is null &&
        supplyStopAction != SupplyStopAction.Abort;

    // A stroke in flight cannot be resumed from its elapsed time after the outputs are stopped.
    public bool CanHoldOnEmergency => CanPauseMainLine && supplyStopAction == SupplyStopAction.Hold &&
        !pauseAfterCylinder && motors.Snapshot is { Fresh: true, PositionUs.Length: 6 } &&
        motors.Cylinder is { Phase: 0 or 4 } && cameraFeed?.Snapshot.LiveFrame is not null;

    public async Task PauseMainLineAsync(bool emergency = false)
    {
        VerifyAccess();
        if (!CanPauseMainLine || (emergency && !CanHoldOnEmergency)) { await AbortAsync(requireStopReply: true); return; }
        mainHold = true;
        if (supplyStopAction == SupplyStopAction.FinishCylinder)
        {
            pauseAfterCylinder = true;
            UpdateScreen();
            return;
        }
        try
        {
            await HoldSupplyAsync("메인 시작을 누르면 멈춘 작업을 이어갑니다.", emergency);
            UpdateScreen();
        }
        catch
        {
            await AbortAsync(requireStopReply: true);
            throw;
        }
    }

    public Func<bool>? PrepareEmergencyReset()
    {
        VerifyAccess();
        if (supplyHold is not { Emergency: true } hold || !motors.Snapshot.CanRecover || !MainHoldMatches(hold))
            return null;
        return () =>
        {
            VerifyAccess();
            if (!motors.Snapshot.CanRecover || !MainHoldMatches(hold)) return false;
            hold.ResetConfirmed = true;
            return true;
        };
    }

    public async Task<Func<bool>?> PrepareMainHoldResumeAsync()
    {
        VerifyAccess();
        var hold = supplyHold;
        if (!mainHold || hold is null || (hold.Emergency && !hold.ResetConfirmed) || !MainHoldMatches(hold)) return null;
        checkSupplyCamera?.Invoke();
        if (motors.Snapshot.CanRecover) await motors.RecoverAsync();
        if (!MainHoldMatches(hold) || !motors.Snapshot.CanMove) return null;
        return () =>
        {
            VerifyAccess();
            if (!MainHoldMatches(hold) || !motors.Snapshot.CanMove) return false;
            return ReleaseSupplyHold(hold);
        };
    }

    public bool PalletHoldConfirmed => supplyHold is { Emergency: false } hold &&
        motors.Snapshot.CanRecover && MainHoldMatches(hold);

    public bool CanReleaseMainHold => supplyHold is { } hold && (!hold.Emergency || hold.ResetConfirmed) &&
        MainHoldMatches(hold) && motors.Snapshot.CanMove;

    private bool MainHoldMatches(SupplyHold hold)
    {
        var state = motors.Snapshot;
        return mainHold && ReferenceEquals(supplyHold, hold) && CanPauseMainLine &&
            (state.CanMove || state.CanRecover) && SameHeldEquipment(state) &&
            SameInlet(hold) && cameraFeed?.Snapshot is { LiveFrame: not null, MissedReads: 0 };
    }

    private bool SameInlet(SupplyHold hold) => hold.Inlet is { } before && motors.Cylinder is { } now &&
        now.Cycle == before.Cycle && now.Phase == before.Phase && now.Detected == before.Detected;

    private int supplyResumeGeneration;
    private string supplyActivity = "대기 중";
    private string? supplyResult;

    private async Task StopOrHoldSupplyAsync()
    {
        if (batchRun is null || supplyStopAction == SupplyStopAction.Abort || supplyHold is not null || cameraPause is not null)
        {
            await AbortAsync();
            return;
        }
        if (supplyStopAction == SupplyStopAction.FinishCylinder)
        {
            pauseAfterCylinder = true;
            UpdateScreen();
            return;
        }
        try { await HoldSupplyAsync("집게와 작업 경로를 확인하세요."); }
        catch (TeachingException ex)
        {
            runFailure = ex;
            batchRun?.Cancel();
            Feedback(ex.Message, warning: true);
        }
    }

    private async Task HoldSupplyAsync(string reason, bool emergency = false)
    {
        var previous = supplyHold;
        if (previous is not null && !emergency) return;
        var hold = new SupplyHold(reason, previous?.Inlet ?? motors.Cylinder, emergency);
        supplyHold = hold; // A new e-stop invalidates even an approval prepared for the same position.
        var stopped = motors.StopAsync();
        UpdateScreen();
        await stopped;
        if (!ReferenceEquals(supplyHold, hold)) return;
        var state = motors.Snapshot;
        if (emergency)
        {
            checkSupplyCamera?.Invoke();
            if (hold.Inlet is not { Phase: 0 or 4 } || !SameInlet(hold) ||
                (previous?.HeldPulses is { } prior && !prior.AsSpan().SequenceEqual(state.PositionUs)))
                throw new TeachingException("STATE", "비상정지 전후의 팔 또는 실린더 상태가 달라졌습니다.");
        }
        if (!state.Fresh || !state.CanRecover || state.PositionUs is not { Length: 6 })
            throw new TeachingException("STATE", "정지 위치 응답을 확인할 수 없습니다.");
        hold.HeldPulses = (int[])state.PositionUs.Clone();
        UpdateScreen();
    }

    private async Task WaitForSupplyResumeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (waitForCameraBeforeCommand is { } wait) await wait();
        if (supplyHold is null) return;
        while (supplyHold is { } hold)
        {
            checkSupplyCamera?.Invoke();
            await Task.WhenAny(hold.Released.Task, Task.Delay(150, token));
            token.ThrowIfCancellationRequested();
        }
        if (waitForCameraBeforeCommand is { } recheck) await recheck();
    }

    private bool CanContinueSupply(MotorSnapshot state) => !mainHold && state.CanMove && SameHeldEquipment(state);

    private bool SameHeldEquipment(MotorSnapshot state) =>
        supplyHold is { HeldPulses: { Length: 6 } pulses, Inlet: { Cycle: int cycle } } && batchRun is { IsCancellationRequested: false } &&
        !transition && !stopping && !disconnecting && !disposed && state.Fresh &&
        state.PositionUs is { } current && pulses.AsSpan().SequenceEqual(current) &&
        cameraFeed?.Snapshot.LiveFrame is not null
        && motors.Cylinder is { Phase: 0 or 4 } cylinder && cylinder.Cycle == cycle;

    public void Resume()
    {
        VerifyAccess();
        if (supplyHold is not { } hold || !CanContinueSupply(motors.Snapshot)) throw new InvalidOperationException("현재 상태에서 이어서 공급할 수 없습니다.");
        ReleaseSupplyHold(hold);
    }

    private bool ReleaseSupplyHold(SupplyHold hold)
    {
        try { checkSupplyCamera?.Invoke(); }
        catch (TeachingException ex)
        {
            runFailure = ex;
            batchRun?.Cancel();
            Feedback(ex.Message, warning: true);
            return false;
        }
        mainHold = false;
        supplyHold = null;
        supplyResumeGeneration++;
        hold.Released.TrySetResult();
        UpdateScreen();
        if (hold.Emergency && !IsSimulation) Recovered?.Invoke();
        return true;
    }
}
