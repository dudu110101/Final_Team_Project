using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Teaching.Core;

namespace VisionCell.Supply;

public sealed record SupplyResult(int Completed, int Skipped, bool FinishedNormally, string Detail);
public sealed record SupplyStatus(bool PiConnected, bool ArduinoResponding, bool CameraLive,
    bool ReadyToSupply, bool Running, bool LineRunning, string Phase, string Detail)
{
    public string Motor { get; init; } = nameof(MotorMode.Offline);
    public int? CylinderPhase { get; init; }
    public bool? InletDetected { get; init; }
    public string? FaultCode { get; init; }
    public bool IsSimulation { get; init; }
    public bool OperatorPaused { get; init; }
    public bool MainPaused { get; init; }
    public bool EmergencyPaused { get; init; }
    public bool WaitingForCameraStart { get; init; }
    public bool ReadyToReturnForLine { get; init; }
    public bool CanStartMainLine => !Running && (ReadyToSupply || ReadyToReturnForLine);
}

/// <summary>One station per physical CAM1. Create and call on the main WPF dispatcher.</summary>
public sealed partial class SupplyStation : IAsyncDisposable
{
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer refresh;
    private readonly MotorSession motors = new();
    private readonly Cam1Settings settings;
    private readonly TeachingProject project;
    private readonly CameraProfile profileForProject;
    private readonly VisionOptions vision;
    private bool UsesStickerCalibration => profileForProject == Cam1Calibration.Profile;
    private MotionSettings activeMotion => settings.Motion;
    private CameraFeed? cameraFeed;
    private CancellationTokenSource? batchRun, connection;
    private Task? activeRun, preparation;
    private bool transition, stopping, disposed, continuousSupply, finishAfterGear, mainRunning;
    private string? supplyPhase, playbackMessage;
    private string lastMessage = "";
    private string? faultCode;
    // Loopback is reserved for isolated protocol checks. Its events must never enter production history.
    private bool IsSimulation { get; }
    private SupplyScene? monitorWorktable, idlePreview;
    private DetectedCircle? activeSupplyTarget, idleTarget;
    private PickupPriority? priorityGear;
    private bool activePriority;
    private bool previewBusy;
    private CameraFrame? lastPreview;
    private long generation;
    private bool interruptedMainCycle;
    private bool HasTeaching { get; }
    public SupplyMonitor View { get; }
    public SupplyStatus Status { get; private set; } = new(false, false, false, false, false, false, "대기 중", "");
    public bool CanInitialize { get; private set; }
    public bool NeedsInitialPose => motors.Snapshot.Mode == MotorMode.Off;
    public event EventHandler? StatusChanged;
    public BitmapSource? CurrentFrame { get; private set; }
    public DateTimeOffset? LastFrameReceived => cameraFeed?.Snapshot.Frame?.ReceivedAt;
    public DateTimeOffset? LastControlResponse => motors.LastStateResponse;
    public event EventHandler? FrameChanged;
    public event EventHandler? GearStarted;
    public event EventHandler? GearSupplied;
    public event Action<SupplyReport>? GearEnded;
    public event Action<string>? DeviceFault;
    public event Action? Recovered;

    private void ObserveReport(SupplyReport report)
    {
        View.ObserveReport(report);
        if (report.Ended.HasValue && !report.IsSimulation) GearEnded?.Invoke(report);
    }

    private void ReportFault(string code)
    {
        faultCode = code;
        UpdateScreen();
        if (!IsSimulation) DeviceFault?.Invoke(code);
    }

    private SupplyStation(Cam1Settings options, TeachingProject plan, bool hasTeaching, SupplyHistory history)
    {
        settings = options;
        IsSimulation = new UriBuilder("http", options.Host).Uri.IsLoopback;
        project = plan;
        HasTeaching = hasTeaching;
        if (project.Locations.Any(location => string.Equals(location.CameraProfile?.Source.Trim(), "simulation", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("실장비에서 보정한 CAM1 티칭 파일을 선택하세요.");
        View = new SupplyMonitor(history);
        profileForProject = !HasTeaching || project.Locations.Any(g => g.CameraProfile == Cam1Calibration.Profile)
            ? Cam1Calibration.Profile : new(options.CalibrationSource, options.Vision.CameraSetup.Trim());
        if (HasTeaching && !project.Locations.Any(g => g.CameraProfile == profileForProject))
            throw new InvalidDataException("티칭 파일과 짝이 맞는 카메라 설정 파일 및 설치 프로필을 확인하세요.");
        vision = UsesStickerCalibration ? Cam1Calibration.GearDetection : options.Vision;
        View.GearClicked += SelectPriorityGear;
        View.CancelPriorityRequested += CancelPriority;
        View.SingleRequested += async (_, _) => await FromViewAsync(() => SupplyOnceAsync());
        View.ContinuousRequested += async (_, _) =>
        {
            if (mainRunning) return;
            if (batchRun is not null) FinishCurrentGear();
            else await FromViewAsync(() => TestContinuousAsync());
        };
        View.StopRequested += async (_, _) => await FromViewAsync(StopOrHoldSupplyAsync);
        View.RecoverRequested += async (_, _) => await FromViewAsync(RecoverAsync);
        View.ResumeRequested += async (_, _) => await FromViewAsync(() => { Resume(); return Task.CompletedTask; });
        refresh = new(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(120) };
        refresh.Tick += Tick;
        refresh.Start();
        UpdateScreen();
    }

    public static async Task<SupplyStation> OpenAsync(Cam1Settings options, string teachingFile, SupplyHistory history)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        options.Validate();
        var plan = await ProjectStore.LoadAsync(teachingFile);
        dispatcher.VerifyAccess();
        return new SupplyStation(options with { Motion = options.Motion.CheckedCopy() }, plan, true, history);
    }

    public static SupplyStation OpenForMonitoring(Cam1Settings options, SupplyHistory history)
    {
        options.Validate();
        return new SupplyStation(options with { Motion = options.Motion.CheckedCopy() }, new TeachingProject(), false, history);
    }

    public Task ConnectAsync(string token, CancellationToken cancel = default)
    {
        VerifyAccess();
        if (disconnecting || stopping || transition || cameraFeed is not null || batchRun is not null) throw new InvalidOperationException("공급부가 이미 연결됐거나 작업 중입니다.");
        connection = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        return preparation = ConnectDeviceAsync(token, connection);
    }

    private async Task ConnectDeviceAsync(string token, CancellationTokenSource source)
    {
        transition = true;
        try
        {
            await motors.ConnectAsync(settings.Host, settings.ControlPort, token, activeMotion, source.Token);
            source.Token.ThrowIfCancellationRequested();
            cameraFeed = new CameraFeed(settings.Host, settings.CameraPort, token, UsesStickerCalibration);
            // A halted controller must be recovered by the operator before cylinder I/O can be enabled.
            if (HasTeaching && !motors.Snapshot.CanRecover) await motors.EnableCylinderAsync();
            source.Token.ThrowIfCancellationRequested();
            faultCode = null;
            Feedback("장비 연결됨");
        }
        catch (Exception ex)
        {
            // DisconnectAsync clears the transport's native failure code.
            var link = motors.ConnectionStatus;
            var failure = link.Failure ?? (link.Relay ? (ex as TeachingException)?.Code : null);
            cameraFeed?.Dispose();
            cameraFeed = null;
            await motors.DisconnectAsync();
            if (!source.IsCancellationRequested && failure is not null) ReportFault(failure);
            throw;
        }
        finally
        {
            connection = null;
            source.Dispose();
            transition = false;
            UpdateScreen();
        }
    }

    public Task InitializeAsync()
    {
        VerifyAccess();
        if (!HasTeaching || disconnecting || transition || stopping || batchRun is not null || !motors.Snapshot.CanInitialize)
            throw new InvalidOperationException("초기 자세를 실행할 수 없는 상태입니다.");
        return preparation = InitializeDeviceAsync();
    }

    private async Task InitializeDeviceAsync()
    {
        transition = true;
        try
        {
            await motors.InitializeAsync();
            if (motors.Snapshot is { CanMove: true, PositionUs: { } position } &&
                position.SequenceEqual(activeMotion.Limits.Select(axis => axis.InitialUs))) interruptedMainCycle = false;
        }
        catch (TeachingException ex) { if (ex.Code != "STOPPED") ReportFault(ex.Code); throw; }
        finally { transition = false; UpdateScreen(); }
    }

    public Task<SupplyResult> SupplyOnceAsync(CancellationToken cancel = default) => Start(false, null, cancel);
    public Task<SupplyResult> TestContinuousAsync(CancellationToken cancel = default) => Start(true, null, cancel);
    public Task<SupplyResult> RunLineAsync(Func<bool> canAcceptGear, CancellationToken cancel = default)
        => Start(true, canAcceptGear ?? throw new ArgumentNullException(nameof(canAcceptGear)), cancel);

    private Task<SupplyResult> Start(bool continuous, Func<bool>? permit, CancellationToken cancel)
    {
        VerifyAccess();
        cancel.ThrowIfCancellationRequested();
        if (StartBlocker(mainStart: permit is not null) is string reason) throw new InvalidOperationException(reason);
        generation++;
        var work = RunSupplyAsync(continuous, permit, cancel);
        activeRun = work;
        return work;
    }

    public void FinishCurrentGear()
    {
        VerifyAccess();
        if (batchRun is null || !continuousSupply) return;
        finishAfterGear = true;
        UpdateScreen();
    }

    public Task AbortAsync() => AbortAsync(requireStopReply: false);

    public async Task AbortAsync(bool requireStopReply)
    {
        VerifyAccess();
        stopping = true;
        var current = activeRun;
        connection?.Cancel();
        batchRun?.Cancel();
        try
        {
            try
            {
                // StopAsync coalesces an outstanding STOP and waits for its HALTED reply.
                if (requireStopReply || motors.Snapshot.CanStop) await motors.StopAsync();
            }
            catch (TeachingException ex) { ReportFault(motors.ConnectionStatus.Failure ?? ex.Code); throw; }
            finally { if (current is not null) await current; }
        }
        finally { stopping = false; UpdateScreen(); }
    }

    public async Task RecoverAsync()
    {
        VerifyAccess();
        if (mainHold || transition || stopping || !motors.Snapshot.CanRecover || (batchRun is not null && supplyHold?.HeldPulses is null))
            throw new InvalidOperationException("정지 상태와 출력 위치를 확인하세요.");
        try
        {
            await motors.RecoverAsync();
            if (supplyResult == "정지됨") supplyResult = null;
            if (HasTeaching && motors.Cylinder is null) await motors.EnableCylinderAsync();
        }
        catch (TeachingException ex) { ReportFault(ex.Code); throw; }
        faultCode = null;
        UpdateScreen();
        if (!IsSimulation) Recovered?.Invoke();
    }

    public async Task DisconnectAsync()
    {
        VerifyAccess();
        if (disconnecting) throw new InvalidOperationException("연결 해제 중입니다.");
        disconnecting = true;
        try
        {
            try { await AbortAsync(); }
            finally
            {
                if (preparation is { IsCompleted: false } work)
                {
                    try { await work; }
                    catch (Exception ex) when (ex is TeachingException or OperationCanceledException) { Feedback(ex.Message); }
                }
                cameraFeed?.Dispose();
                cameraFeed = null;
                priorityGear = null;
                idlePreview = null;
                generation++;
                // Preserve failures observed between dispatcher refreshes or during shutdown.
                if (motors.ConnectionStatus.Failure is { } beforeClose && faultCode != beforeClose)
                    ReportFault(beforeClose);
                await motors.DisconnectAsync();
                if (motors.ConnectionStatus.Failure is { } afterClose && faultCode != afterClose)
                    ReportFault(afterClose);
            }
        }
        finally { disconnecting = false; UpdateScreen(); }
    }

    private bool disconnecting;
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        dispatcher.VerifyAccess();
        refresh.Stop();
        try { await DisconnectAsync(); }
        finally { disposed = true; await motors.DisposeAsync(); }
    }

    private void VerifyAccess()
    {
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
    }

    private string? StartBlocker(bool mainStart = false)
    {
        if (disconnecting || transition || stopping || batchRun is not null) return "공급부 작업 진행 중";
        if (!HasTeaching) return "공급하려면 연결 설정에서 티칭 파일을 선택하세요.";
        var state = motors.Snapshot;
        if (!state.CanMove) return state.Message;
        if (interruptedMainCycle)
        {
            if (!mainStart) return "이전 공급 중단 · 메인 시작으로 초기 자세 복귀 후 다음 기어 확인";
            if (faultCode is not null || state.PositionUs is not { Length: 6 } ||
                motors.Cylinder is not { Phase: 0 or 4 })
                return "장비 정지 해제와 실린더 대기 상태를 확인하세요.";
        }
        if (motors.Cylinder is null or { Phase: 5 }) return "실린더 상태를 확인하세요.";
        var camera = cameraFeed?.Snapshot;
        // Main Start alone may begin the return home while a sticker is covered on an otherwise normal frame.
        var markersHidden = mainStart && camera?.ReturnFrame is { CalibrationNotice: not null };
        if (markersHidden)
        {
            if (faultCode is not null || state.PositionUs is not { Length: 6 } ||
                motors.Cylinder is not { Phase: 0 or 4 })
                return "장비 정지 해제와 실린더 대기 상태를 확인하세요.";
        }
        else if (camera?.LiveFrame?.CalibrationNotice is { } notice) return notice;
        if ((markersHidden ? camera!.ReturnFrame : camera?.PickupFrame) is not { } frame || Cam1Origin(frame) is null)
            return "CAM1 최신 4:3 영상 대기";
        if (!project.Locations.Any(g => g.CameraProfile == profileForProject && g.Point.Width == frame.Image.PixelWidth && g.Point.Height == frame.Image.PixelHeight))
            return "티칭 해상도와 카메라 해상도가 다릅니다.";
        return null;
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (connection is null && !disconnecting && cameraFeed is not null &&
            motors.ConnectionStatus.Failure is { } failure && failure != faultCode)
            ReportFault(failure);
        if (!stopping && !disconnecting && supplyHold is { Emergency: true, HeldPulses: not null } held &&
            batchRun is { IsCancellationRequested: false } run)
        {
            var motor = motors.Snapshot;
            if (!SameHeldEquipment(motor) || !SameInlet(held) || motor.Mode is MotorMode.Moving or MotorMode.Jogging)
            {
                runFailure = new TeachingException("STATE", "비상정지 중 공급팔, 영상 또는 실린더 상태가 달라져 작업을 중단했습니다.");
                run.Cancel();
            }
        }
        if (!previewBusy && batchRun is null && cameraFeed?.Snapshot.PickupFrame is { } frame
            && !ReferenceEquals(lastPreview, frame) && Cam1Origin(frame) is { } origin)
            _ = PreviewAsync(frame, origin);
        UpdateScreen();
    }

    private void SelectPriorityGear(CameraFrame frame, int x, int y)
    {
        if (disposed || transition || stopping || disconnecting || batchRun is not null || !frame.IsFresh
            || frame.CalibrationNotice is not null || cameraFeed?.Snapshot.PickupFrame is not { } live
            || idlePreview is not { Frame.IsFresh: true } scene || !SameCameraGeometry(live, frame)
            || !SameCameraGeometry(scene.Frame, frame) || scene.Frame.Continuity != frame.Continuity
            || live.Continuity != frame.Continuity || live.CalibrationContinuity != frame.CalibrationContinuity
            || scene.Frame.CalibrationContinuity != frame.CalibrationContinuity || Cam1Origin(frame) is not { } origin) return;
        var gear = SupplyVision.GearAtPixel(frame, vision, x, y, scene.Objects, project, profileForProject, origin);
        if (gear is null) return;
        priorityGear = new(gear.Value, frame);
        if (supplyResult == "선택한 기어 확인 필요") supplyResult = null;
        idleTarget = gear;
        UpdateScreen();
    }

    private void CancelPriority()
    {
        if (disposed || batchRun is not null || priorityGear is null) return;
        priorityGear = null;
        idleTarget = idlePreview?.Next(null)?.Detection;
        UpdateScreen();
    }

    private async Task PreviewAsync(CameraFrame frame, GearPoint origin)
    {
        previewBusy = true;
        lastPreview = frame;
        var epoch = generation;
        try
        {
            var scene = await Task.Run(() => AnalyzeWorktable(frame, vision, project, profileForProject, origin, CancellationToken.None));
            if (disposed || generation != epoch || batchRun is not null || !frame.IsFresh) return;
            if (priorityGear is { } previous && !previous.SameCamera(frame)) priorityGear = null;
            idleTarget = scene.Next(priorityGear)?.Detection;
            idlePreview = scene;
        }
        catch (Exception ex) when (ex is TeachingException or ArgumentException or InvalidOperationException)
        { idlePreview = null; Feedback(ex.Message); }
        finally { previewBusy = false; }
    }

    private void UpdateScreen()
    {
        if (disposed) return;
        var state = motors.Snapshot;
        var feed = cameraFeed?.Snapshot;
        var live = feed?.LiveFrame;
        if (!ReferenceEquals(CurrentFrame, live?.Image))
        {
            CurrentFrame = live?.Image;
            FrameChanged?.Invoke(this, EventArgs.Empty);
        }
        var running = batchRun is not null;
        var scene = running ? monitorWorktable : idlePreview;
        if (live is null || live.CalibrationNotice is not null || scene is null || !SameCameraGeometry(scene.Frame, live) ||
            scene.Frame.Continuity != live.Continuity || scene.Frame.CalibrationContinuity != live.CalibrationContinuity ||
            (!running && !scene.Frame.IsFresh)) scene = null;
        var target = running ? activeSupplyTarget : idleTarget;
        var mark = scene?.Frame.IsFresh == true && target is { } t && scene.Objects.Any(d => SupplyVision.Near(t,d)) ? target : null;
        View.ShowCamera(live, feed?.Problem, UsesStickerCalibration,
            scene?.Objects.Count, scene?.Pickable.Count, mark, running ? activeSupplyTarget : mark,
            running ? activePriority : priorityGear is not null, !running && priorityGear is not null);
        var held = supplyHold is not null;
        var pausePending = pauseAfterCylinder && !stopping && batchRun is { IsCancellationRequested: false };
        var halted = state.Mode == MotorMode.Halted;
        var phase = cameraPause is not null ? "CAM1 영상 재개 대기" : held || halted || stopping ? "정지됨" : running
            ? supplyActivity == "대기 중" ? supplyPhase ?? supplyActivity : supplyActivity : supplyResult ?? (HasTeaching ? "대기 중" : "티칭 파일 대기");
        var blocker = running ? null : StartBlocker();
        var markersHidden = !running && feed?.ReturnFrame is { CalibrationNotice: not null };
        var homeForLine = interruptedMainCycle || markersHidden;
        var mainBlocker = !running && homeForLine ? StartBlocker(mainStart: true) : null;
        var holdOrBlock = cameraPause is not null
            ? !CanResumeMainCamera ? "CAM1 새 보정 영상 및 장비 상태 확인 중" :
              "CAM1 영상 복구 · 시작을 누르면 집게를 열고 초기 자세로 복귀한 뒤 다음 기어를 확인합니다."
            : pausePending ? "실린더 왕복과 팔 복귀를 마치면 공급부가 멈춥니다."
            : supplyHold?.Emergency == true ? "비상정지 · 팔 위치와 집게를 확인한 뒤 메인에서 재개하세요."
            : mainHold ? "메인 시작을 누르면 현재 공급 작업을 이어갑니다."
            : supplyHold?.Reason ?? mainBlocker ?? (markersHidden && !interruptedMainCycle
                ? Cam1Calibration.MarkersMissing + " · 메인 시작을 누르면 초기 자세로 복귀한 뒤 새 영상에서 기준점을 다시 확인합니다." : blocker);
        var detail = SupplyOperatorText.Describe(holdOrBlock ?? lastMessage);
        var cyl = motors.Cylinder;
        View.ShowOperation(running ? continuousSupply : null, finishAfterGear, !running && blocker is null, state.CanStop || running,
            phase, holdOrBlock is null ? null : detail,
            cyl is null ? "미확인" : cyl.Detected ? "감지" : "미감지", cyl is null ? "미확인" : CylinderPhase(cyl.Phase),
            halted, held, !mainHold && !transition && state.CanRecover && (!held || supplyHold!.HeldPulses is not null), CanContinueSupply(state), mainRunning, pausePending);
        var link = motors.ConnectionStatus;
        var status = new SupplyStatus(link.Relay, link.Arduino && state.Fresh, live is not null,
            !running && blocker is null, running, mainRunning, phase, detail)
        {
            OperatorPaused = held,
            MainPaused = mainHold,
            EmergencyPaused = mainHold && supplyHold?.Emergency == true,
            WaitingForCameraStart = cameraPause is not null,
            ReadyToReturnForLine = !running && homeForLine && mainBlocker is null,
            Motor = state.Mode.ToString(),
            CylinderPhase = cyl?.Phase,
            InletDetected = cyl?.Detected,
            FaultCode = faultCode,
            IsSimulation = IsSimulation
        };
        bool canInitialize = HasTeaching && !disconnecting && !transition && !stopping && !running && state.CanInitialize;
        if (status != Status || CanInitialize != canInitialize)
        {
            Status = status;
            CanInitialize = canInitialize;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Feedback(string text, bool warning = false) => lastMessage = text;

    private async Task FromViewAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is InvalidOperationException or TeachingException or IOException or OperationCanceledException)
        { Feedback(ex.Message); }
        UpdateScreen();
    }
}
