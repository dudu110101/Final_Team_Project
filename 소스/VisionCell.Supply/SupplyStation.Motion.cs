using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Teaching.Core;

namespace VisionCell.Supply;

public sealed partial class SupplyStation
{
    private sealed record PlaybackStep(TaughtPose Pose, string ListName, int Number, bool Transit, string? SupplyActivity = null);

    private static IEnumerable<PlaybackStep> PlaybackSteps(IReadOnlyList<TaughtPose> poses, string name, bool transit = false) =>
        poses.Select((pose, index) => new PlaybackStep(pose, name, index + 1, transit));

    private async Task<string> PlaySequenceAsync(IReadOnlyList<PlaybackStep> steps, string name, MotorGroup? trialGroup,
        Func<PlaybackStep, CancellationToken, Task>? afterStep, CancellationToken externalToken = default, bool allowBatch = false)
    {
        if (allowBatch) await WaitForSupplyResumeAsync(externalToken);
        var state = motors.Snapshot;
        if (!state.CanMove)
        {
            var reason = state.Message;
            Feedback(reason, warning: true);
            return reason;
        }
        try
        {
            ValidatePlayback(steps, motors.CapturePositionUs(), trialGroup);
        }
        catch (TeachingException ex)
        {
            if (allowBatch) throw;
            Feedback(ex.Message, warning: true);
            return ex.Message;
        }

        // Between motor groups the arm is briefly IDLE: keep the prompt STOP instead of the idle grace.
        using var activeOperation = motors.RequireFreshStateDuringOperation();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(motors.ConnectionLost, externalToken);
        var cancellationToken = cancellation.Token;
        int? transitGrip = null;
        UpdateScreen();
        try
        {
            foreach (var step in steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (allowBatch)
                {
                    await WaitForSupplyResumeAsync(cancellationToken);
                    if (step.SupplyActivity is { } activity) supplyActivity = activity;
                }
                var pose = step.Pose;
                var startUs = motors.CapturePositionUs();
                if (step.Transit) transitGrip ??= startUs[5];
                var label = $"{step.ListName} / {step.Number}번째 · {pose.Name}";
                var groups = trialGroup is null ? pose.MotorGroups : [trialGroup];
                if (groups.Count == 0)
                {
                    var target = (int[])pose.PositionUs.Clone();
                    if (step.Transit)
                    {
                        if (startUs[5] != transitGrip)
                            throw new TeachingException("STATE", "경유 중 M6 명령값이 변경됐습니다. 현재 출력을 확인하세요.");
                        target[5] = startUs[5];
                    }
                    await MoveAndWaitAsync(target, pose.MoveMs, pose.WaitMs, label, cancellationToken);
                    if (afterStep is not null) await afterStep(step, cancellationToken);
                    continue;
                }

                if (trialGroup is null)
                    MotorGroup.ValidateCoverage(groups, pose, step.Transit, startUs);
                for (var index = 0; index < groups.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var group = groups[index];
                    var target = motors.CapturePositionUs();
                    foreach (var motor in group.Motors)
                        target[motor - 1] = pose.PositionUs[motor - 1];
                    if (step.Transit && target[5] != transitGrip)
                        throw new TeachingException("STATE", "경유 중 M6 명령값이 변경됐습니다. 현재 출력을 확인하세요.");
                    var groupLabel = trialGroup is null ? $"{label} · 그룹 {index + 1}/{groups.Count}" : label;
                    await MoveAndWaitAsync(target, group.MoveMs, group.WaitMs,
                        $"{groupLabel} {MotorGroup.FormatMotors(group.Motors)}", cancellationToken);
                }
                if (afterStep is not null) await afterStep(step, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var result = $"{name} 완료 · 명령 출력 기준";
            Feedback(result);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (allowBatch) throw;
            return "시험을 중단했습니다. 연결과 현재 명령 출력을 확인하세요.";
        }
        catch (TeachingException ex)
        {
            if (allowBatch) throw;
            if (ex.Code != "STOPPED" && !cancellationToken.IsCancellationRequested)
                Feedback(ex.Message, warning: true);
            return ex.Message;
        }
        finally
        {
            playbackMessage = null;
            UpdateScreen();
        }
    }

    private void ValidatePlayback(IReadOnlyList<PlaybackStep> steps, int[] startUs, MotorGroup? trialGroup)
    {
        foreach (var step in steps)
        {
            var pose = step.Pose;
            var groups = trialGroup is null ? pose.MotorGroups : [trialGroup];
            MotorGroup.ValidateOrder(groups, pose.Name, step.Transit);
            if (trialGroup is null)
                MotorGroup.ValidateCoverage(groups, pose, step.Transit, startUs);
            var axes = trialGroup?.Motors ?? Enumerable.Range(1, step.Transit ? 5 : 6).ToArray();
            foreach (var motor in axes)
            {
                var limit = activeMotion.Limits[motor - 1];
                if (pose.PositionUs[motor - 1] < limit.MinUs || pose.PositionUs[motor - 1] > limit.MaxUs)
                    throw new TeachingException("LIMIT", $"{step.ListName} / {step.Number}번째 ‘{pose.Name}’의 M{motor}이 펄스 제한 밖입니다.");
            }
            if (trialGroup is null)
            {
                var endUs = (int[])pose.PositionUs.Clone();
                if (step.Transit) endUs[5] = startUs[5];
                startUs = endUs;
            }
        }
    }

    private async Task MoveAndWaitAsync(int[] target, int moveMs, int waitMs, string label, CancellationToken cancellationToken)
    {
        playbackMessage = $"{label} 이동 중";
        UpdateScreen();
        while (true)
        {
            await WaitForSupplyResumeAsync(cancellationToken);
            var generation = supplyResumeGeneration;
            try { await motors.MoveAsync(target, moveMs, cancellationToken); break; }
            catch (TeachingException ex) when (ex.Code == "STOPPED" && !cancellationToken.IsCancellationRequested
                && (supplyHold is not null || generation != supplyResumeGeneration))
            {
                // Resume only this interrupted absolute target. Completed groups stay completed.
                await WaitForSupplyResumeAsync(cancellationToken);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (waitMs > 0)
        {
            playbackMessage = $"{label} 대기 중";
            UpdateScreen();
            await Task.Delay(waitMs, cancellationToken);
        }
        await WaitForSupplyResumeAsync(cancellationToken);
    }
}
