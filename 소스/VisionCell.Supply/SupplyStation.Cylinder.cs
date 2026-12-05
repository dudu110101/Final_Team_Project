using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Teaching.Core;

namespace VisionCell.Supply;

public sealed partial class SupplyStation
{
    private static string CylinderPhase(int phase) => phase switch
    {
        0 => "대기", 1 => "전진", 2 => "전환 대기", 3 => "후진", 4 => "왕복 시간 종료", _ => "중단·원점 확인",
    };

    private (TaughtPose Lift, TaughtPose Home) PrepareCylinderReturn(List<PlaybackStep> steps)
    {
        var initial = activeMotion.Limits.Select(l => l.InitialUs).ToArray();
        // A previously taught return at the end is reused through the same two return groups.
        if (steps.Count > 0 && steps[^1].Pose.Name.Replace(" ", "") == "초기자세")
        {
            if (!steps[^1].Pose.PositionUs.SequenceEqual(initial))
                throw new TeachingException("INPUT", "저장된 초기 자세와 연결 설정의 초기 펄스가 다릅니다. 복귀 목표를 확인하세요.");
            steps.RemoveAt(steps.Count - 1);
        }
        if (steps.Count == 0 || steps[^1].Pose.PositionUs[5] != settings.Gripper.OpenUs)
            throw new TeachingException("INPUT", "내려놓기 마지막 자세에 연결 설정의 집게 열기 펄스를 저장하세요.");
        var liftTarget = (int[])initial.Clone();
        liftTarget[0] = steps[^1].Pose.PositionUs[0];
        var lift = new TaughtPose { Name = "복귀 M2~M6", PositionUs = liftTarget,
            MotorGroups = [new([2, 3, 4, 5, 6], activeMotion.InitMs, 0)] };
        var turn = new TaughtPose { Name = "복귀 M1", PositionUs = initial,
            MotorGroups = [new([1], activeMotion.InitMs, 0)] };
        steps.Add(new(lift, "실린더 연동 복귀", 1, false, "복귀 중"));
        steps.Add(new(turn, "실린더 연동 복귀", 2, false, "복귀 중"));
        return (lift, turn);
    }

    private async Task<bool> RunPreparedCylinderAsync(List<PlaybackStep> steps, (TaughtPose Lift, TaughtPose Home) returns,
        CancellationToken externalToken, bool allowBatch, Action? onCylinderStart = null)
    {
        int? cycle = null;
        var strokeClock = new System.Diagnostics.Stopwatch();
        var completed = false;
        bool handedToReturn = false;
        async Task TryStartStrokeAsync(CancellationToken token)
        {
            if (allowBatch)
            {
                await WaitForSupplyResumeAsync(token);
                // During a main-line delivery the local pause can wait for the stroke and arm return.
                supplyStopAction = mainRunning ? SupplyStopAction.FinishCylinder : SupplyStopAction.Abort;
            }
            cycle = await motors.TryStartDetectedCylinderAsync(token);
            if (cycle.HasValue)
            {
                strokeClock.Start();
                onCylinderStart?.Invoke();
            }
            else if (allowBatch) supplyStopAction = SupplyStopAction.Hold;
        }

        try
        {
            var result = await PlaySequenceAsync(steps, "실린더 연동 보간 시험", null, async (step, token) =>
            {
                if (ReferenceEquals(step.Pose, returns.Lift))
                {
                    await TryStartStrokeAsync(token);
                    return;
                }
                if (!ReferenceEquals(step.Pose, returns.Home)) return;

                if (!cycle.HasValue)
                {
                    playbackMessage = "투입구 감지 대기";
                    if (allowBatch) supplyActivity = playbackMessage;
                    UpdateScreen();
                    while (!cycle.HasValue)
                    {
                        await TryStartStrokeAsync(token);
                        if (!cycle.HasValue) await Task.Delay(30, token);
                    }
                }
                playbackMessage = "실린더 왕복 중";
                if (allowBatch) supplyActivity = playbackMessage;
                UpdateScreen();
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var state = motors.Cylinder ?? throw new TeachingException("LINK", "실린더 상태 응답이 끊겼습니다.");
                    if (state.Cycle == cycle && state.Phase == 4) break;
                    if (state.Phase == 5) throw new TeachingException("CYLINDER_ABORTED", "실린더가 중단됐습니다. 원점을 확인하세요.");
                    if (strokeClock.Elapsed >= TimeSpan.FromSeconds(8))
                        throw new TeachingException("TIMEOUT", "실린더 시작 후 왕복 종료 응답을 8초 안에 받지 못했습니다.");
                    await Task.Delay(30, token);
                }
                completed = true;
            }, externalToken, allowBatch);
            if (!completed)
            {
                if (allowBatch) throw new TeachingException("STATE", result);
                Feedback(result, warning: true);
            }
        }
        catch (CameraReturnRequested)
        {
            // This route relinquishes an idle controller to the main run. The owner
            // has drained its monitor before it may dispatch the separate return.
            handedToReturn = true;
            throw;
        }
        catch (OperationCanceledException)
        {
            if (allowBatch) throw;
            var reason = externalToken.IsCancellationRequested || stopping ? "실린더 연동 시험을 중단했습니다."
                : cycle.HasValue ? "실린더 연동 복귀를 중단했습니다."
                : "실린더 시작 전에 공급을 중단했습니다.";
            Feedback(reason, warning: true);
        }
        finally
        {
            if (!completed && !handedToReturn && motors.Snapshot.CanStop)
                await motors.StopAsync();

        }
        return completed;
    }
}
