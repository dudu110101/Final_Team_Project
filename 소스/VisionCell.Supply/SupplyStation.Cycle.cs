using Teaching.Core;

namespace VisionCell.Supply;

public sealed partial class SupplyStation
{
    // Raised at the command gate after an operator-approved video recovery.
    // Both the route and its monitor unwind before the return path can issue a move.
    private sealed class CameraReturnRequested : Exception { }

    private async Task<SupplyResult> RunSupplyAsync(bool continuous, Func<bool>? linePermit, CancellationToken token)
    {
        var feed = cameraFeed!;
        var initialUpdate = feed.Snapshot;
        // Main Start may return home on a frame whose stickers are covered; gears are only picked
        // later from a fully calibrated frame requested after the return.
        var initialFrame = initialUpdate.PickupFrame ?? (linePermit is not null ? initialUpdate.ReturnFrame : null);
        if (initialFrame is null || Cam1Origin(initialFrame) is not { } origin)
        {
            ReportFault("CAMERA");
            throw new TeachingException("CAMERA", initialFrame is null ? "CAM1 최신 영상 대기" : "CAM1 4:3 영상이 필요합니다.");
        }
        var savedProject = project;
        var profile = profileForProject;
        var options = vision;
        var gearId = 0;
        var session = Guid.NewGuid();
        SupplyAttempt? record = null;
        // Between supply steps the arm is briefly IDLE: keep the prompt STOP instead of the idle grace.
        using var activeOperation = motors.RequireFreshStateDuringOperation();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(motors.ConnectionLost, token);
        var requestedGear = priorityGear;
        priorityGear = null;
        batchRun = run;
        supplyResult = null;
        supplyActivity = "대기 중";
        continuousSupply = continuous;
        finishAfterGear = false;
        supplyPhase = "공급 대상 확인 중";
        mainRunning = linePermit is not null;
        idlePreview = null;
        var normalEnd = false;
        var cycles = 0;
        var skipped = 0;
        var abandonRoute = false;
        long scanAfter = 0;
        int? returnCylinderCycle = null;
        string outcome = "완료";
        bool waitingForCandidate = false;
        string? interruption = null;
        string? errorCode = null;
        var lastFrame = initialFrame;
        UpdateScreen();
        long acceptedContinuity = initialUpdate.Continuity;

        void CheckSource(CameraUpdate update)
        {
            run.Token.ThrowIfCancellationRequested();
            if (returnCylinderCycle is int cycle &&
                (motors.Cylinder is not { Phase: 0 or 4 } cylinder || cylinder.Cycle != cycle))
                throw new TeachingException("STATE", "초기 자세 복귀 중 실린더 상태가 바뀌었습니다.");
            if (!ReferenceEquals(cameraFeed, feed) || update.ConfigurationRevision != initialUpdate.ConfigurationRevision ||
                (update.Frame is { } seen && !SameCameraGeometry(seen, initialFrame)))
                throw new TeachingException("CAMERA", update.LastBreak ?? "CAM1 영상 세션 또는 영상 크기가 바뀌었습니다.");
        }

        async Task<CameraFrame> CheckCameraAsync(bool beforeCommand = true)
        {
            while (true)
            {
                var update = feed.Snapshot;
                CheckSource(update);
                if (abandonRoute) throw new CameraReturnRequested();
                if (cameraPause is null && update.LiveFrame is { } frame && frame.Continuity == acceptedContinuity)
                {
                    if (!beforeCommand || update.MissedReads == 0) return frame;
                    await Task.Delay(35, run.Token);
                    continue;
                }

                if (cameraPause is null)
                {
                    var motor = motors.Snapshot;
                    var cylinder = motors.Cylinder;
                    var localStopRequested = supplyHold is not null || pauseAfterCylinder;
                    // An already dispatched motor command owns its target until its reply.
                    // No subsequent group or cylinder command can cross the command gate.
                    if (!beforeCommand && linePermit is not null && !localStopRequested &&
                        motor is { Fresh: true, Mode: MotorMode.Moving or MotorMode.Waiting } &&
                        cylinder is { Phase: 0 or 4 })
                    {
                        await Task.Delay(35, run.Token);
                        continue;
                    }
                    if (linePermit is null || localStopRequested || !motor.Fresh || !motor.CanMove ||
                        motor.PositionUs is not { Length: 6 } || cylinder is not { Phase: 0 or 4 })
                        throw new TeachingException("CAMERA", (update.LastBreak ?? update.Problem ?? "CAM1 최신 영상 수신 중단") +
                            " · 현재 동작과 장비 상태 확인 필요");
                    cameraPause = new CameraPause(feed, initialFrame, initialUpdate.ConfigurationRevision,
                        (int[])motor.PositionUs.Clone(), cylinder.Cycle, cylinder.Phase, cylinder.Detected);
                    UpdateScreen();
                }
                var pause = cameraPause;
                if (!SameCameraPauseEquipment(pause))
                    throw new TeachingException("STATE", "영상 대기 중 팔 또는 실린더 상태가 바뀌어 공급을 중단했습니다.");
                await Task.WhenAny(pause.Approved.Task, Task.Delay(60, run.Token));
                run.Token.ThrowIfCancellationRequested();
                if (!pause.Approved.Task.IsCompletedSuccessfully) continue;
                // All waiters for this checkpoint see the same approval. Never clear a later checkpoint.
                if (ReferenceEquals(cameraPause, pause))
                {
                    if (!SameCameraPauseEquipment(pause))
                        throw new TeachingException("STATE", "시작 확인 중 팔이나 실린더 상태가 바뀌었습니다.");
                    acceptedContinuity = await pause.Approved.Task;
                    abandonRoute = true;
                    cameraPause = null;
                    UpdateScreen();
                }
            }
        }
        bool ScanInterrupted(int resumeGeneration) =>
            supplyHold is not null || supplyResumeGeneration != resumeGeneration;

        async Task<SupplyScene?> Scene(int resumeGeneration)
        {
            await WaitForSupplyResumeAsync(run.Token);
            var phaseBeforeScan = supplyPhase;
            while (!finishAfterGear && !ScanInterrupted(resumeGeneration))
            {
                await Task.Delay(120, run.Token);
                var next = await CheckCameraAsync();
                if (ScanInterrupted(resumeGeneration)) return null;
                if (next.CalibrationNotice is { } notice)
                {
                    supplyPhase = notice;
                    continue;
                }
                if (next.Sequence <= lastFrame.Sequence || next.RequestStartedAt < scanAfter) continue;
                lastFrame = next;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                SupplyScene scene;
                try { scene = await Task.Run(() => AnalyzeWorktable(next, options, savedProject, profile, origin, timeout.Token), timeout.Token); }
                catch (OperationCanceledException) when (!run.IsCancellationRequested)
                { throw new TeachingException("TIMEOUT", "공급 대상 검출 시간이 초과되었습니다."); }
                var live = await CheckCameraAsync();
                if (ScanInterrupted(resumeGeneration)) return null;
                if (live.Continuity != next.Continuity || live.CalibrationNotice is not null || live.CalibrationContinuity != next.CalibrationContinuity) continue;
                if (!next.IsFresh) throw new TeachingException("CAMERA", "검출 영상이 오래됐습니다.");
                supplyPhase = phaseBeforeScan;
                return scene;
            }
            return null;
        }
        async Task<T> WithCamera<T>(Task<T> operation)
        {
            try
            {
                while (!operation.IsCompleted)
                {
                    await CheckCameraAsync(beforeCommand: false);
                    await Task.WhenAny(operation, Task.Delay(80, run.Token));
                }
                var result = await operation;
                await CheckCameraAsync();
                return result;
            }
            catch (CameraReturnRequested)
            {
                try { await operation; }
                catch (CameraReturnRequested) { }
                throw;
            }
            catch
            {
                run.Cancel();
                try { if (motors.Snapshot.CanStop) await motors.StopAsync(); }
                finally
                {
                    // Drain the motion task without replacing the cause that triggered STOP.
                    try { await operation; }
                    catch (TeachingException) { }
                    catch (OperationCanceledException) { }
                    catch (CameraReturnRequested) { }
                }
                throw;
            }
        }
        async Task<bool> DeliverGearAsync(List<PlaybackStep> route, (TaughtPose Lift, TaughtPose Home) returns, SupplyAttempt attempt)
        {
            if (!await RunPreparedCylinderAsync(route, returns, run.Token, true, attempt.NoteCylinderStart)) return false;
            // A completed cylinder cycle remains a delivery even if the monitor subsequently requests a return.
            attempt.Finish();
            record = null;
            cycles++;
            GearSupplied?.Invoke(this, EventArgs.Empty);
            return true;
        }

        async Task ProcessSupplyAsync()
        {
            while (true)
            {
                await WaitForSupplyResumeAsync(run.Token);
                supplyStopAction = mainRunning ? SupplyStopAction.Hold : SupplyStopAction.Abort;
                int resumeGeneration = supplyResumeGeneration;
                supplyActivity = "대기 중";
                activeSupplyTarget = null;
                activePriority = false;
                if (finishAfterGear)
                {
                    normalEnd = true;
                    if (cycles > 0) supplyResult = "공급 완료";
                    Feedback($"종료 예약 완료 · 공급 {cycles}개");
                    break;
                }
                if (!waitingForCandidate)
                {
                    supplyPhase = "다음 기어 확인 중";
                }
                var first = await Scene(resumeGeneration);
                if (first is null) continue;
                var second = await Scene(resumeGeneration);
                if (second is null || first.Frame.Continuity != second.Frame.Continuity || first.Frame.CalibrationContinuity != second.Frame.CalibrationContinuity) continue;
                var emptyFrames = first.Objects.Count == 0 && second.Objects.Count == 0 ? 2 : second.Objects.Count == 0 ? 1 : 0;
                for (var scan = 2; emptyFrames < 3
                    && (second.Objects.Count == 0 || !SupplyVision.SameScene(first.Objects, second.Objects)); scan++)
                {
                    if (scan >= 6) throw new TeachingException("CAMERA", "기어 검출이 불안정해 작업대 상태를 확인할 수 없습니다.");
                    first = second;
                    var next = await Scene(resumeGeneration);
                    if (next is null || next.Frame.Continuity != first.Frame.Continuity || next.Frame.CalibrationContinuity != first.Frame.CalibrationContinuity)
                    {
                        second = null;
                        break;
                    }
                    second = next;
                    emptyFrames = second.Objects.Count == 0 ? emptyFrames + 1 : 0;
                }
                if (second is null) continue;
                monitorWorktable = second;
                var a = first.Next(requestedGear);
                var b = second.Next(requestedGear);
                if (requestedGear is not null && (!requestedGear.SameCamera(second.Frame) || a is null || b is null))
                {
                    normalEnd = true;
                    supplyResult = "선택한 기어 확인 필요";
                    outcome = supplyResult;
                    Feedback("선택한 기어를 확인할 수 없습니다. 영상을 확인하고 다시 선택하세요.");
                    break;
                }
                if (second.Objects.Count == 0)
                {
                    if (linePermit is not null)
                    {
                        supplyPhase = "기어 대기 중";
                        UpdateScreen();
                        await Task.Delay(300, run.Token);
                        continue;
                    }
                    outcome = "작업대 비었음";
                    normalEnd = true;
                    if (cycles > 0) supplyResult = "공급 완료";
                    Feedback($"공급 시험 종료 · 작업대 비었음 · 공급 {cycles}개");
                    break;
                }
                if (a is null && b is null)
                {
                    if (!continuous)
                    {
                        normalEnd = true;
                        outcome = "집기 가능 기어 없음";
                        Feedback($"1회 공급 시험 종료 · 기어 {second.Objects.Count}개 남음 · 집기 가능 0개");
                        break;
                    }
                    if (!motors.Snapshot.CanMove || motors.Cylinder is null or { Phase: 5 })
                        throw new TeachingException("STATE", "공급 대기 중 장비 상태가 바뀌었습니다. 모터와 실린더 상태를 확인하세요.");
                    waitingForCandidate = true;
                    supplyPhase = $"기어 {second.Objects.Count}개 남음 · 집기 가능 0개 · 다시 확인 중";
                    await Task.Delay(400, run.Token);
                    continue;
                }
                if (linePermit is not null && !linePermit())
                {
                    supplyPhase = "다음 공급 허가 대기";
                    UpdateScreen();
                    await Task.Delay(200, run.Token);
                    continue;
                }
                waitingForCandidate = false;
                if (a is null || b is null)
                    throw new TeachingException("INPUT", "새 좌표가 보간 범위 밖이거나 다른 기어와 가깝습니다.");
                if (NearestGearSelector.Distance(a.Detection.X, a.Detection.Y, b.Detection.X, b.Detection.Y) > 9)
                    throw new TeachingException("INPUT", "선택 기어의 검출 좌표가 불안정합니다. 정지된 물체와 조명을 확인하세요.");
                supplyPhase = "투입구가 비기를 기다리는 중";
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(run.Token))
                {
                    wait.CancelAfter(TimeSpan.FromSeconds(5));
                    while (motors.Cylinder is not { Detected: false, Phase: 0 or 4 })
                    {
                        await CheckCameraAsync();
                        if (finishAfterGear || ScanInterrupted(resumeGeneration)) break;
                        if (motors.Cylinder is null) throw new TeachingException("LINK", "실린더 응답이 없습니다.");
                        try { await Task.Delay(30, wait.Token); }
                        catch (OperationCanceledException) when (!run.IsCancellationRequested)
                        {
                            if (ScanInterrupted(resumeGeneration)) break;
                            throw new TeachingException("INPUT", "출발 전 5초 동안 투입구가 비고 실린더가 대기 상태가 되기를 기다렸습니다. 투입구를 확인하세요.");
                        }
                    }
                }
                if (finishAfterGear || ScanInterrupted(resumeGeneration)) continue;
                // The scene may have changed while waiting for an empty inlet.
                var verified = await Scene(resumeGeneration);
                if (finishAfterGear || verified is null || verified.Frame.Continuity != second.Frame.Continuity || verified.Frame.CalibrationContinuity != second.Frame.CalibrationContinuity)
                    continue;
                var candidate = verified.Next(requestedGear);
                if (!SupplyVision.SameScene(second.Objects, verified.Objects) || candidate is null || NearestGearSelector.Distance(candidate.Detection.X, candidate.Detection.Y,
                    b.Detection.X, b.Detection.Y) > 9)
                    throw new TeachingException("INPUT", "출발 전에 물체 좌표가 바뀌었습니다. 반복 시험을 중단합니다.");
                if (linePermit is not null && !linePermit()) continue;
                monitorWorktable = verified;
                activeSupplyTarget = candidate.Detection;
                activePriority = requestedGear is not null;
                var plan = candidate.Plan;
                gearId++;
                supplyPhase = "집기 준비 중";
                var route = PlaybackSteps(plan.Pickup, "보간 집기", false)
                    .Select(step => step with { SupplyActivity = "집는 중" }).ToList();
                foreach (var step in PlaybackSteps(plan.Transit, "기준 경유", true))
                {
                    var lifting = string.Concat(step.Pose.Name.Where(c => !char.IsWhiteSpace(c))) == "들어올리기";
                    route.Add(step with { SupplyActivity = lifting ? "집는 중" : "이동 중" });
                }
                route.AddRange(PlaybackSteps(plan.Dropoff, "기준 내려놓기", false)
                    .Select(step => step with { SupplyActivity = "내려놓는 중" }));
                var returns = PrepareCylinderReturn(route);
                ValidatePlayback(route, motors.CapturePositionUs(), null);
                var live = await CheckCameraAsync();
                if (ScanInterrupted(resumeGeneration) || live.Continuity != verified.Frame.Continuity ||
                    live.CalibrationNotice is not null || live.CalibrationContinuity != verified.Frame.CalibrationContinuity)
                    continue;
                if (!verified.Frame.IsFresh || motors.Cylinder is not { Detected: false, Phase: 0 or 4 })
                    throw new TeachingException("STATE", "출발 직전 영상 또는 투입구 상태가 달라졌습니다.");
                record = SupplyAttempt.Begin(session, gearId, continuous, IsSimulation, ObserveReport);
                GearStarted?.Invoke(this, EventArgs.Empty);
                requestedGear = null;
                supplyStopAction = SupplyStopAction.Hold;
                if (!await WithCamera(DeliverGearAsync(route, returns, record)))
                    throw new TeachingException("INPUT", "투입 감지 또는 실린더 왕복 미확인 · 공급을 중단했습니다.");
                if (pauseAfterCylinder)
                {
                    run.Token.ThrowIfCancellationRequested();
                    pauseAfterCylinder = false;
                    supplyStopAction = SupplyStopAction.Hold;
                    activeSupplyTarget = null;
                    activePriority = false;
                    await HoldSupplyAsync("이번 실린더 왕복과 팔 복귀를 마쳤습니다.");
                    await WaitForSupplyResumeAsync(run.Token);
                }
                if (!continuous)
                {
                    normalEnd = true;
                    supplyResult = "공급 완료";
                    Feedback($"1회 공급 시험 완료 · 기어 {gearId}");
                    break;
                }
                // Wait for post-return frames, not images captured during arm movement.
                lastFrame = await CheckCameraAsync();
            }
        }
        try
        {
            checkSupplyCamera = () =>
            {
                var update = feed.Snapshot;
                CheckSource(update);
                if (update.LiveFrame is null || update.Continuity != acceptedContinuity)
                    throw new TeachingException("CAMERA", "수동 정지 중 CAM1 영상이 중단됐습니다.");
            };
            waitForCameraBeforeCommand = async () => { await CheckCameraAsync(); };
            bool homeFirst = linePermit is not null && (interruptedMainCycle || initialFrame.CalibrationNotice is not null);
            while (true)
            {
                try
                {
                    if (homeFirst)
                    {
                        returnCylinderCycle = motors.Cylinder?.Cycle ?? throw new TeachingException("LINK", "실린더 응답이 없습니다.");
                        try { await WithCamera(ReturnFromCameraStopAsync(run.Token)); }
                        finally { returnCylinderCycle = null; }
                        interruptedMainCycle = false;
                        scanAfter = System.Diagnostics.Stopwatch.GetTimestamp();
                        Feedback("초기 자세 복귀 완료 · 새 영상으로 다음 기어 확인");
                    }
                    await ProcessSupplyAsync();
                    break;
                }
                catch (CameraReturnRequested)
                {
                    run.Token.ThrowIfCancellationRequested();
                    abandonRoute = false;
                    homeFirst = true;
                    interruptedMainCycle = true;
                    if (record is not null)
                    {
                        record.Interrupt("영상 중단 후 초기 자세 복귀 · 이전 기어 작업 종료", "CAMERA");
                        record = null;
                        skipped++;
                    }
                    requestedGear = null;
                    waitingForCandidate = false;
                    activePriority = false;
                    activeSupplyTarget = null;
                    monitorWorktable = null;
                    supplyStopAction = SupplyStopAction.Abort;
                }
            }
        }
        catch (OperationCanceledException)
        {
            errorCode = motors.ConnectionStatus.Failure ?? runFailure?.Code ?? "STOPPED";
            interruption = runFailure?.Message ?? (motors.ConnectionStatus.Failure is not null ? motors.Snapshot.Message :
                supplyHold is { } held ? $"공급 중단 · {held.Reason}"
                : "공급 시험을 중단했습니다.");
            Feedback(interruption, warning: true);
        }
        catch (TeachingException ex)
        {
            errorCode = motors.ConnectionStatus.Failure ?? runFailure?.Code ?? ex.Code;
            interruption = ex.Message;
            Feedback(ex.Message, warning: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            errorCode = "VISION";
            interruption = "반복 검출에 실패했습니다. 영상과 티칭 데이터를 확인하세요.";
            Feedback(interruption, warning: true);
        }
        finally
        {
            if (!normalEnd && linePermit is not null)
                interruptedMainCycle = true;
            run.Cancel();
            if (!normalEnd && motors.Snapshot.CanStop)
            {
                try { await motors.StopAsync(); }
                catch (TeachingException ex) { ReportFault(ex.Code); Feedback(ex.Message, warning: true); }
            }
            if (errorCode is not null && errorCode != "STOPPED") ReportFault(errorCode);
            record?.Interrupt(interruption ?? "시험 미완료", errorCode);
            batchRun = null;
            runFailure = null;
            supplyHold = null;
            mainHold = false;
            checkSupplyCamera = null;
            waitForCameraBeforeCommand = null;
            cameraPause = null;
            supplyStopAction = SupplyStopAction.Abort;
            pauseAfterCylinder = false;
            if (!normalEnd) supplyResult = "정지됨";
            monitorWorktable = null;
            activeSupplyTarget = null;
            activePriority = false;
            continuousSupply = false;
            finishAfterGear = false;
            supplyPhase = null;
            mainRunning = false;
            UpdateScreen();
        }
        return new(cycles, skipped, normalEnd, normalEnd ? outcome : interruption ?? lastMessage);
    }
    private static SupplyScene AnalyzeWorktable(CameraFrame frame, VisionOptions options, TeachingProject project,
        CameraProfile profile, GearPoint origin, CancellationToken cancellation)
    {
        var objects = Detect(frame, options, cancellation);
        var pickable = NearestGearSelector.InPickupOrder(project, profile, origin, objects).ToArray();
        return new(frame, objects, pickable);
    }

    private sealed record SupplyScene(CameraFrame Frame, IReadOnlyList<DetectedCircle> Objects, IReadOnlyList<NearestGear> Pickable)
    {
        public NearestGear? Next(PickupPriority? priority) => priority is null ? Pickable.FirstOrDefault()
            : Pickable.FirstOrDefault(candidate => priority.Matches(candidate.Detection));
    }
}
