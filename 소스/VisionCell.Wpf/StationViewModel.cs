using VisionCell.Wpf.Archive;
using VisionCell.Wpf.PalletArm;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Input;
using System.Windows.Threading;
using VisionCell.Wpf.Models;

namespace VisionCell.Wpf;

public enum Screen { Login, Monitor, Camera, Agvs, AgvDetail, LiveCamera, Equipment, SupplyCamera, Cam2 }
internal sealed record Location(Screen Page, int Channel = 0, AgvVehicle? Vehicle = null, LiveFeed? Feed = null, bool Loading = false);
internal sealed class UiCommand(Action<object?> action) : ICommand
{
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => action(parameter);
    public event EventHandler? CanExecuteChanged { add { } remove { } }
}

public sealed partial class StationViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly InspectionLine _line = new();
    public SupplyController Supply { get; } = new();
    public Cam2Session Cam2 { get; } = new();
    public bool Cam2DarkTheme { get; private set; }
    private bool _cam2WasReady, _cam2VideoLost, _cam3VideoLost;
    internal void SetCam2Theme(bool dark)
    {
        Cam2DarkTheme = dark;
        Changed(nameof(Cam2DarkTheme));
    }

    private bool _supplyEngaged, _startingSupplyLine, _lineStopRequested, _lineStopping, _loggingOut, _closing;
    private bool _supplyWasLive, _supplyVideoLost, _supplySessionSawFrame;
    private string? _lineNotice, _lineStopCause;
    private string[] _lineStopIssues = [];
    private Task? _logoutWork, _stopWork;
    public bool SupplyCameraConnected => Supply.Status?.CameraLive == true;
    public string SupplyConnectionLabel => Supply.ArmConnection.Status;
    public bool SupplyVideoLost => _supplyVideoLost && _supplySessionSawFrame && Supply.Engaged && Supply.CanDisconnect;
    public string SupplyVideoLabel => Supply.CameraConnection.Status;
    public string Cam2VideoLabel => ConnectionDisplay.Combined(Cam2.Connection, Cam2.Height.Connection);
    public string LoadingVideoLabel => LoadingCameraFeed.Connection.Status;
    private readonly LiveCameras _video = new();
    private readonly LiveCameras _loadingVideo = new();
    public LiveFeed LoadingCameraFeed { get; private set; } = new(InspectionLine.Cameras[2],
        new Uri("http://192.168.1.10:8080/cam1.jpg"));
    internal event Action<LiveFeed> LoadingCameraReading
    {
        add => _loadingVideo.Reading += value;
        remove => _loadingVideo.Reading -= value;
    }
    internal PalletArmClient PalletArm { get; } = new();
    internal PalletArm.Cam3EventOutbox Cam3Events { get; } = new();
    internal Cam1EventOutbox Cam1Events { get; } = new();
    private readonly Cam1Telemetry _cam1Telemetry;
    internal string LoadingPosePath { get; set; } = PalletPoseFile.PreferredPath();
    public bool IsLoadingCamera => _location.Loading;
    public EquipmentBoard Equipment { get; } = new();
    public bool EmergencyWarning { get; private set; }
    public string WarningConfirmText => EmergencyWarning && Supply.Status?.EmergencyPaused == true
        ? "작업구역·팔 위치·집게 확인" : EmergencyWarning ? "확인" : "확인 · 검사 관리";
    private long _nextAlarmId;
    public ConnectionAlarm? WarningAlarm { get; private set; }
    internal string CameraVideoStatus(int channel)
    {
        if (channel == 0) return SupplyVideoLabel;
        if (channel == 2) return LoadingVideoLabel;
        return Cam2VideoLabel;
    }
    internal bool IsCameraConnected(int channel)
    {
        if (channel == 0) return SupplyCameraConnected;
        if (channel == 2) return LoadingCameraFeed.State == FeedState.Online;
        return Cam2.CameraReady;
    }
    private string _serverStatus = "미연결";
    public string ServerConnectionLabel => _serverStatus;
    public string LoadingConnectionLabel { get; private set; } = "미연결";
    internal void SetLoadingConnectionLabel(string value)
    {
        if (LoadingConnectionLabel == value) return;
        LoadingConnectionLabel = value;
        Changed(nameof(LoadingConnectionLabel));
    }
    public IReadOnlyList<LiveFeed> LiveFeeds => _video.Feeds;
    public LiveFeed? SelectedFeed => _location.Feed;
    public string Footer => $"{string.Join(" · ", Fleet.Select(vehicle => vehicle.ConnectionText))}   │   " +
        $"CAM1 {SupplyVideoLabel} · CAM2 {Cam2VideoLabel} · CAM3 {LoadingVideoLabel}   │   중앙 서버 {_serverStatus}";
    public void SetServerStatus(string status)
    {
        if (_serverStatus == status) return;
        _serverStatus = status;
        Changed(nameof(ServerConnectionLabel));
        Changed(nameof(Footer));
    }
    private const int MaxAlarmHistory = 100;
    private readonly Stack<Location> _navigation = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Stopwatch _elapsed = new();
    public IReadOnlyList<AgvVehicle> Fleet { get; } = new AgvVehicle[]
    {
        new("AGV 1", "정상 팔레트 이송", "적재 구역", "정상 보관소"),
        new("AGV 2", "불량품 이송", "불량 수거함", "불량 보관소", isRejectVehicle: true)
    };
    public AgvVehicle? SelectedAgv => _location.Vehicle;
    public bool CameraOverview => Page == Screen.Monitor;
    public bool AgvOverview => Page == Screen.Agvs;
    private Location _location = new(Screen.Login);
    private string _filter = "전체", _clock = "";
    private static readonly string[] Filters = ["전체", "정상", "불량"];

    public Screen Page => _location.Page;
    public bool LoggedIn => Page != Screen.Login;
    public ObservableCollection<ConnectionAlarm> AlarmHistory { get; } = [];
    private IEnumerable<Camera> OfflineCameras => InspectionLine.Cameras.Where(camera => CameraVideoStatus(camera.Index) == "연결 끊김");
    public int ActiveAlarmCount => OfflineCameras.Count();
    public bool HasActiveAlarms => ActiveAlarmCount > 0;
    public bool WarningVisible => EmergencyWarning || WarningAlarm is not null;
    public bool WorkspaceEnabled => !WarningVisible && !_loggingOut && !_closing;
    public bool CameraInterlockActive => SupplyVideoLost || _cam2VideoLost || _cam3VideoLost;
    public bool CanOperateEquipment => LoggedIn && WorkspaceEnabled && !CameraInterlockActive;
    internal bool MainSupplyPaused => _lineStopping ? _stopMode != LineStopMode.Abort : Supply.Status?.MainPaused == true;
    internal bool LoadingResumePending => MainSupplyPaused || Supply.Status?.WaitingForCameraStart == true;
    internal bool LoadingResumeReady => MainSupplyPaused ? Supply.CanReleaseMainHold : Supply.CanResumeMainCamera;
    internal bool LoadingPlacementInterrupted => EmergencyWarning || _cam2VideoLost || _cam3VideoLost ||
        WarningAlarm is { Camera.Index: not 0 };
    public string AlarmButtonText => HasActiveAlarms ? $"경보 {ActiveAlarmCount}건" : "경보";
    public string AlarmSummary => HasActiveAlarms
        ? string.Join(Environment.NewLine, OfflineCameras
            .Select(c => $"{c.Channel} · {c.Name} — 연결 끊김"))
        : "현재 연결이 끊긴 카메라가 없습니다.";
    public string WarningTitle => EmergencyWarning ? "긴급 정지 경보" : "카메라 연결 경고";
    public string WarningDetail => EmergencyWarning
        ? Supply.Status?.EmergencyPaused == true
            ? LineStatusDetail + "\n비상정지를 해제하고, 작업구역이 비었으며 팔 위치와 집게의 기어 상태가 정지 때와 같은지 확인하세요."
            : LineStatusDetail
        : WarningAlarm is { } alarm
            ? $"{alarm.Channel} — 연결 끊김\n{CameraVideoStatus(alarm.Camera.Index)}" : AlarmSummary;
    public IReadOnlyList<Cam2Inspection> Recent => Cam2.RecentInspections.Take(4).ToArray();
    public bool HasRecentInspections => Cam2.RecentInspections.Count > 0;
    public IReadOnlyList<string> FilterOptions => Filters;
    public string Filter
    {
        get => _filter;
        set
        {
            if (!Filters.Contains(value) || value == _filter) return;
            _filter = value;
            Changed(nameof(Filter));
        }
    }
    public bool Running => _line.Drive == DriveState.Running;
    public bool Stopped => _line.Drive == DriveState.Stopped;
    public string Clock => _clock;
    // The top bar shows the line drive state ("가동 중"/"정지"); each CAM card shows its own process status.
    public string LineStatus => _lineStopCause is { } cause ? $"{cause} · {StopState}" : _lineNotice ?? (Supply.Status switch
    {
        { WaitingForCameraStart: true } when SupplyVideoLost || Supply.CameraConnection.IsLost => "CAM1 영상 끊김 · 운전 정지",
        { WaitingForCameraStart: true } when Supply.CanResumeMainCamera => "CAM1 영상 복구 · 시작 대기",
        { WaitingForCameraStart: true } => "CAM1 영상 확인 중 · 운전 정지",
        { LineRunning: true, OperatorPaused: true } when Running => "가동 중 · 공급부 일시정지",
        _ => _line.DriveLabel,
    });
    private string StopState => _lineStopping ? "운전 정지 요청 중" :
        _lineStopIssues.Length > 0 ? "장비 정지 확인 필요" :
        _stopMode == LineStopMode.PalletExchange && _lineStopCause is not null ? (_lineNotice ?? "팔레트 교체 대기") :
        Supply.Status is { EmergencyPaused: true } ? "공급 작업 보존 · 재개 대기" :
        Supply.Status is { MainPaused: true, OperatorPaused: false } ? "공급 실린더 왕복과 팔 복귀 후 일시정지" :
        Supply.Status is { MainPaused: true } ? "공급 일시정지 · 시작을 누르면 이어갑니다" : "운전 정지";
    public string LineStatusDetail => _lineStopCause is not null
        ? string.Join(Environment.NewLine, new[] { LineStatus, _lineNotice }.OfType<string>().Concat(_lineStopIssues))
        : _lineNotice is null && Supply.Status is { WaitingForCameraStart: true } paused
            ? $"{LineStatus}{Environment.NewLine}{paused.Detail}" : LineStatus;

    public ICommand EmergencyStopCommand { get; }

    public ICommand LogoutCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand CameraCommand { get; }
    public ICommand SetDriveCommand { get; }
    public ICommand GrantSupplyPermitCommand { get; }
    public ICommand SwitchOverviewCommand { get; }
    public ICommand OpenAgvCommand { get; }
    public ICommand SetAgv1DriveCommand { get; }
    public ICommand SetRejectAgvDriveCommand { get; }
    public ICommand AcknowledgeCommand { get; }
    public ICommand OpenLiveFeedCommand { get; }
    public ICommand OpenSupplyCameraCommand { get; }
    internal event Action<string>? SupplyOperationFailed;

    public StationViewModel() : this(null) { }

    internal StationViewModel(Func<IRejectServoPort>? connectRejectPort)
    {
        _connectRejectPort = connectRejectPort;
        _cam1Telemetry = new Cam1Telemetry(Cam1Events, System.IO.Path.Combine(Cam1Events.Folder, "active-alarms"));
        InitializeCam2Delivery();
        InitializeAgv1Delivery();
        Supply.GearEnded += _cam1Telemetry.GearEnded;
        Supply.DeviceFault += OnCam1Fault;
        Supply.Recovered += OnCam1Recovered;
        Supply.PropertyChanged += OnSupplyChanged;
        Cam2.PropertyChanged += OnCam2Changed;
        Cam2.HeightObservationInterrupted += OnRejectCameraInterrupted;
        _loadingVideo.Reading += Equipment.CameraReading;
        _video.StateChanged += OnFeedStateChanged;
        _loadingVideo.StateChanged += OnFeedStateChanged;
        _video.Reading += Equipment.CameraReading;
        OpenLiveFeedCommand = new UiCommand(item =>
        {
            if (item is not LiveFeed feed || !LiveFeeds.Contains(feed)) return;
            if (feed.Camera.Index == 2) OpenCamera(2);
            else Navigate(new Location(Screen.LiveCamera, Feed: feed));
        });
        OpenSupplyCameraCommand = new UiCommand(_ => OpenCamera(0));
        LogoutCommand = new UiCommand(async _ => await LogoutAsync());
        BackCommand = new UiCommand(_ => Back());
        SwitchOverviewCommand = new UiCommand(target =>
        {
            if (!(CameraOverview || AgvOverview) || target is not Screen page ||
                page is not (Screen.Monitor or Screen.Agvs) || Page == page) return;
            _navigation.Clear();
            _location = new Location(page);
            Changed();
        });
        OpenAgvCommand = new UiCommand(item =>
        {
            if (AgvOverview && item is AgvVehicle vehicle && Fleet.Contains(vehicle))
                Navigate(new Location(Screen.AgvDetail, Vehicle: vehicle));
        });
        SetAgv1DriveCommand = new UiCommand(SetAgv1Drive);
        SetRejectAgvDriveCommand = new UiCommand(SetRejectAgvDrive);
        SaveAgv2TimingsCommand = new UiCommand(_ => _ = SaveAgv2TimingsAsync());
        AcknowledgeCommand = new UiCommand(async _ =>
        {
            if (EmergencyWarning && _lineStopping) return;
            if (EmergencyWarning && Supply.Status?.EmergencyPaused == true)
            {
                await ConfirmEmergencyResetAsync();
                return;
            }
            if (!EmergencyWarning)
            {
                WarningAlarm = null;
            }
            EmergencyWarning = false;
            Changed();
        });
        CameraCommand = new UiCommand(item =>
        {
            if (item is Camera camera) OpenCamera(camera.Index);
        });
        SetDriveCommand = new UiCommand(async parameter =>
        {
            if (!(CameraOverview || AgvOverview) || !WorkspaceEnabled || parameter is not DriveState drive) return;
            if (drive == DriveState.Running && !CanOperateEquipment) return;
            if (drive == DriveState.Running) await StartLineWithRejectServoAsync();
            else await StopLineAsync(mode: _startingSupplyLine && Supply.CanPauseMainLine &&
                RejectLinkReady && CanOperateEquipment ? LineStopMode.OperatorPause : LineStopMode.Abort);
        });
        GrantSupplyPermitCommand = new UiCommand(_ =>
        {
            if ((CameraOverview || AgvOverview) && CanOperateEquipment && Supply.CanGrantPermit) Supply.GrantNextGear();
        });
        EmergencyStopCommand = new UiCommand(async _ =>
        {
            if (!LoggedIn || _loggingOut || _closing || (_lineStopping && _stopMode > LineStopMode.OperatorPause)) return;
            await StopForEmergencyAsync("작업자 긴급 정지", null, button: RejectLinkReady);
        });
        _clock = DateTime.Now.ToString("yyyy-MM-dd   HH:mm:ss");
        _timer.Tick += OnTick;
    }

    private void SetAgv1Drive(object? parameter)
    {
        if (Page != Screen.AgvDetail || SelectedAgv is not { IsRejectVehicle: false } ||
            parameter is not DriveState drive || !LoggedIn || _closing) return;

        if (drive == DriveState.Stopped)
        {
            if (CanStopAgv1) _ = PauseAgv1FromScreenAsync();
            return;
        }
        if (drive == DriveState.Running && !PalletExchangeActive && _palletDispatch is null &&
            CanStartAgv1 && _stopWork is not { IsCompleted: false })
            _ = StartAgv1Async();
    }

    private void SetRejectAgvDrive(object? parameter)
    {
        if (Page != Screen.AgvDetail || SelectedAgv is not { IsRejectVehicle: true } vehicle ||
            parameter is not DriveState drive) return;

        bool start = drive == DriveState.Running;
        if (start && (PalletExchangeActive || _palletDispatch is not null || !CanOperateEquipment)) return;
        if (vehicle.IsLive && ((!start && LoggedIn && !_closing) || WorkspaceEnabled))
            _ = RequestAgv2DriveAsync(start);
    }

    private void Drive(DriveState drive, bool monitorEmergency = false)
    {
        Cam2.PlacementTrace.SetLineRunning(drive == DriveState.Running && Supply.Engaged &&
            !Supply.IsSimulation && Supply.Status?.LineRunning == true, NormalPlacementTrace.Now);
        if (drive == DriveState.Stopped)
        {
            if (!monitorEmergency) _ = StopRejectServo();
        }
        else if (_rejectRun is not null && Stopped)
        {
            _rejectCaptureFrom = DateTimeOffset.UtcNow;
            _lastRejectCapture = default;
        }
        _line.SetDrive(drive);
        _elapsed.Restart();
        Changed();
    }

    private void OnCam1Fault(string code)
    {
        if (!Supply.IsSimulation) _cam1Telemetry.Fault(code);
    }

    private void OnCam1Recovered() => _cam1Telemetry.Recovered(Supply.Status);

    private void ObserveCam1()
    {
        if (!Supply.IsSimulation && !(Supply.SessionOpen && Supply.ClosingSession))
            _cam1Telemetry.Observe(Supply.Status, Supply.SessionOpen, DateTimeOffset.UtcNow,
                Supply.Host, Supply.ControlPort, Supply.CameraPort);
    }

    private void OnSupplyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or nameof(SupplyController.Status) or nameof(SupplyController.Engaged))) return;
        ObserveCam1();
        bool engaged = Supply.Engaged;
        bool wasLost = _supplyVideoLost;
        if (_supplyEngaged != engaged)
        {
            _supplyEngaged = engaged;
            if (!engaged) _supplyVideoLost = false;
            if (_lineStopCause is null) _lineNotice = null;
            if (engaged && LoggedIn && !_loggingOut && !_closing)
            {
                if (Running) Drive(DriveState.Stopped);
            }
        }
        if (_startingSupplyLine && !_lineStopRequested && !_loggingOut && !_closing &&
            Supply.Status is { LineRunning: true, WaitingForCameraStart: false, MainPaused: false } && Stopped) Drive(DriveState.Running);
        if (Supply.Status?.WaitingForCameraStart == true && Running) Drive(DriveState.Stopped);
        Equipment.SupplyReading(engaged, Supply.Status, DateTimeOffset.Now);
        bool live = SupplyCameraConnected;
        _supplySessionSawFrame = engaged && (_supplySessionSawFrame || live);
        if (LoggedIn && !_loggingOut && !_closing && engaged && Supply.CanDisconnect &&
            ((!live && _supplyWasLive) || (live && _supplyVideoLost)))
        {
            _supplyVideoLost = !live;
        }
        _supplyWasLive = engaged && live;
        Changed(nameof(SupplyCameraConnected));
        Changed(nameof(SupplyConnectionLabel));
        Changed(nameof(SupplyVideoLabel));
        Changed(nameof(SupplyVideoLost));
        Changed(nameof(Footer));
        NotifyLineStatus();
        Changed(nameof(SupplyProcessStatus));
        if (EmergencyWarning)
        {
            Changed(nameof(WarningDetail));
            Changed(nameof(WarningConfirmText));
        }
        if (_supplyVideoLost || wasLost)
        {
            Changed(nameof(CameraInterlockActive));
            Changed(nameof(CanOperateEquipment));
            Changed(nameof(ActiveAlarmCount));
            Changed(nameof(AlarmButtonText));
            Changed(nameof(AlarmSummary));
        }
    }

    internal Func<string?>? LoadingStartIssue;
    internal Func<Task>? StartLoadingAsync;
    internal Func<Task>? StopLoadingAsync;
    private bool _startingLoading;
    private enum LineStopMode { PalletExchange, OperatorPause, EmergencyHold, Abort }
    private LineStopMode _stopMode;
    private bool _resumingMainHold;
    private int _stopVersion;

    private async Task<bool> PrepareLoadingAsync()
    {
        if (LoadingStartIssue is null || StartLoadingAsync is null)
        {
            _lineNotice = "CAM3 화면에서 장비 연결을 먼저 완료하세요.";
            NotifyLineStatus();
            return false;
        }
        if (LoadingStartIssue() is { } issue)
        {
            _lineNotice = "CAM3 시작 불가 · " + issue;
            NotifyLineStatus();
            return false;
        }
        _startingLoading = true;
        try
        {
            await StartLoadingAsync();
            return !_lineStopRequested && CanOperateEquipment;
        }
        catch (Exception ex)
        {
            _lineNotice = "CAM3 시작 실패 · " + ex.Message;
            NotifyLineStatus();
            return false;
        }
        finally { _startingLoading = false; }
    }

    private async Task StartLineAsync()
    {
        if (_startingLoading || _lineStopping) return;
        if (_startingSupplyLine)
        {
            bool held = Supply.Status?.MainPaused == true;
            if (!CanOperateEquipment || (!held && (Supply.Status?.WaitingForCameraStart != true || _lineStopRequested))) return;
            int version = _stopVersion;
            Func<bool>? resume = held ? await Supply.PrepareMainHoldResumeAsync() : Supply.PrepareMainCameraResume();
            if (version != _stopVersion || !CanOperateEquipment) return;
            if (resume is null)
            {
                _lineNotice = held ? "공급 재개 대기 · 정지 위치, 실린더 상태와 CAM1 영상을 확인하세요." : Supply.Status?.Detail;
                NotifyLineStatus();
                return;
            }
            _lineNotice = null;
            _lineStopRequested = false;
            NotifyLineStatus();
            if (!await PrepareLoadingAsync())
            {
                if (held) _lineStopRequested = true;
                return;
            }
            if (!CanOperateEquipment || version != _stopVersion || _lineStopRequested || (held && (!RejectCamerasReady || !RejectLinkReady)) || (PalletExchangeActive && !PalletResumeAuthorized) || !resume())
            {
                if (held) _lineStopRequested = true;
                _lineNotice = "재개 전 장비 상태가 달라졌습니다. 영상과 팔 위치를 다시 확인하세요.";
                if (StopLoadingAsync is { } stop)
                {
                    try { await stop(); }
                    catch (Exception ex) { _lineNotice += " · 적재부 정지 확인 필요 · " + ex.Message; }
                }
                NotifyLineStatus();
            }
            return;
        }
        _lineNotice = null;
        if (!Supply.Engaged)
        {
            _lineStopRequested = false;
            if (!await PrepareLoadingAsync()) return;
            if (Stopped) Drive(DriveState.Running);
            else NotifyLineStatus();
            return;
        }
        var status = Supply.Status;
        if (status?.CanStartMainLine != true)
        {
            _lineNotice = status?.Detail;
            if (Running) Drive(DriveState.Stopped);
            else NotifyLineStatus();
            return;
        }
        _lineStopRequested = false;
        _startingSupplyLine = true;
        try
        {
            if (!await PrepareLoadingAsync()) return;
            var work = Supply.RunLineAsync(continuousSupply: true);
            if (!work.IsCompleted && Supply.Status?.LineRunning == true && Stopped) Drive(DriveState.Running);
            var result = await work;
            if (_lineStopRequested && _stopMode == LineStopMode.EmergencyHold && !result.FinishedNormally)
            {
                _lineNotice = $"공급 이어가기 종료 · {result.Detail}";
                NotifyLineStatus();
                Changed(nameof(WarningDetail));
            }
            if (!_lineStopRequested)
            {
                _lineNotice = $"공급 {(result.FinishedNormally ? "종료" : "중단")} · {result.Detail}";
                if (!result.FinishedNormally && StopLoadingAsync is { } stopLoading)
                    await stopLoading();
            }
        }
        catch (Exception ex)
        {
            if (!_lineStopRequested) _lineNotice = $"공급 시작·운전 실패 · {ex.Message}";
            if (StopLoadingAsync is { } stopLoading)
            {
                try { await stopLoading(); }
                catch (Exception stopError) { _lineNotice += $" · CAM3 정지 확인 필요: {stopError.Message}"; }
            }
        }
        finally
        {
            _startingSupplyLine = false;
            if (Running) Drive(DriveState.Stopped);
            else NotifyLineStatus();
        }
    }

    private Task StopLineAsync(string cause = "작업자 정지", string? detail = null, LineStopMode mode = LineStopMode.Abort)
    {
        if (mode != LineStopMode.PalletExchange) CancelPalletExchange();
        if (_lineStopping && mode <= _stopMode) return _stopWork ?? Task.CompletedTask;
        int version = ++_stopVersion;
        _resumeAwaitsButtonRelease = false;
        _stopMode = mode;
        _lineStopRequested = true;
        _lineStopping = true;
        _lineStopCause = cause;
        _lineNotice = detail;
        _lineStopIssues = [];
        if (Running || Fleet.Any(vehicle => vehicle.IsRunning)) Drive(DriveState.Stopped, monitorEmergency: mode <= LineStopMode.OperatorPause);
        else Changed();
        return _stopWork = StopAllEquipmentAsync(version, mode);
    }

    private async Task StopAllEquipmentAsync(int version, LineStopMode mode)
    {
        // A button emergency sends STOP now, including while an ordinary pause awaits other equipment.
        var supplyStop = GetStopIssueAsync("공급부", !Supply.Engaged ? null : mode switch
        {
            LineStopMode.PalletExchange or LineStopMode.OperatorPause => Supply.PauseMainLineAsync,
            LineStopMode.EmergencyHold => Supply.EmergencyStopAsync,
            _ => Supply.AbortAsync
        });
        var rejectStop = GetStopIssueAsync("배출 파이", mode <= LineStopMode.OperatorPause && _rejectRun is { } run
            ? () => run.SetPausedAsync(true) : StopRejectServo);
        var results = await Task.WhenAll(
            GetStopIssueAsync("적재부", StopLoadingAsync),
            supplyStop,
            GetStopIssueAsync("AGV 1", mode == LineStopMode.PalletExchange ? null : StopAgv1Async),
            GetStopIssueAsync("AGV 2", mode == LineStopMode.PalletExchange ? null : StopAgv2Async),
            rejectStop);
        if (version != _stopVersion) return;
        var issues = results.OfType<string>().ToList();
        if (mode == LineStopMode.EmergencyHold && issues.Count > 0 && Supply.Status?.EmergencyPaused == true)
        {
            if (await GetStopIssueAsync("공급부", Supply.AbortAsync) is { } issue) issues.Add(issue);
            if (version != _stopVersion) return;
        }
        _lineStopIssues = issues.ToArray();
        _lineStopping = false;
        NotifyLineStatus();
        Changed(nameof(WarningDetail));
        Changed(nameof(WarningConfirmText));
    }

    private static async Task<string?> GetStopIssueAsync(string equipment, Func<Task>? stop)
    {
        if (stop is null) return null;
        try
        {
            await stop();
            return null;
        }
        catch (Exception ex) { return $"{equipment} 정지 확인 필요 · {ex.Message}"; }
    }

    private void NotifyLineStatus()
    {
        Changed(nameof(LineStatus));
        Changed(nameof(LineStatusDetail));
    }

    public void Start()
    {
        _elapsed.Restart();
        _timer.Start();
    }

    internal event Action? OperatorLoggedIn;
    internal void EnterFingerprintSession()
    {
        if (LoggedIn || _loggingOut || _closing) return;
        _elapsed.Restart();
        _navigation.Clear();
        _location = new Location(Screen.Monitor);
        StartConnectionDisplay();
        Cam2.Start();
        _loadingVideo.Connect([LoadingCameraFeed]);
        Changed();
        OperatorLoggedIn?.Invoke();
    }

    public Task LogoutAsync()
    {
        if (_loggingOut) return _logoutWork ?? Task.CompletedTask;
        if (!LoggedIn || _closing) return Task.CompletedTask;
        return _logoutWork = EndSessionAsync();
    }

    private async Task EndSessionAsync()
    {
        _loggingOut = true;
        _deviceSession?.Cancel();
        _lineStopRequested = true;
        if (Running || Fleet.Any(vehicle => vehicle.IsRunning)) Drive(DriveState.Stopped);
        Changed(nameof(WorkspaceEnabled));
        Changed(nameof(CanOperateEquipment));
        try
        {
            if (_stopWork is not null) await _stopWork;
            var agv1Stop = StopAgv1Async();
            var agv2Stop = Fleet[1].IsRunning || _agv2Starting ? StopAgv2Async() : Task.CompletedTask;
            await Task.WhenAll(agv1Stop, agv2Stop);
            await Supply.DisconnectAsync();
            await StopRejectServo();
            await Cam2.StopAsync();
            ReleaseDeviceSession();
        }
        catch (Exception ex)
        {
            if (!_closing && _deviceSession?.IsCancellationRequested == true)
            {
                _deviceSession.Dispose();
                _deviceSession = new CancellationTokenSource();
            }
            _lineNotice = $"장비 정지 및 연결 해제 확인 필요 · {ex.Message}";
            SupplyOperationFailed?.Invoke($"장비 상태를 확인한 뒤 다시 로그아웃하세요.\n{ex.Message}");
            return;
        }
        finally
        {
            _loggingOut = false;
            Changed(nameof(WorkspaceEnabled));
            Changed(nameof(CanOperateEquipment));
            NotifyLineStatus();
        }
        _cam2WasReady = _cam2VideoLost = _cam3VideoLost = false;
        _video.Stop();
        _loadingVideo.Stop();
        StopConnectionDisplay();
        LoadingCameraFeed.Reset();
        Equipment.Reset();
        EmergencyWarning = false;
        WarningAlarm = null;
        _navigation.Clear();
        _location = new Location(Screen.Login);
        _lineNotice = null;
        _lineStopCause = null;
        _lineStopIssues = [];
        _filter = "전체";
        Changed();
    }

    internal void OpenCam2() => Navigate(new Location(Screen.Cam2, 1));

    private void OnCam2Changed(object? sender, PropertyChangedEventArgs args)
    {
        if (!LoggedIn || _loggingOut || _closing) return;
        if (args.PropertyName == nameof(Cam2Session.RecentInspections))
        {
            Changed(nameof(Recent));
            Changed(nameof(HasRecentInspections));
            ObserveRejectResults();
            return;
        }
        if (args.PropertyName != nameof(Cam2Session.Status)) return;
        Equipment.LocalCam2Reading(Cam2.CameraReady, Cam2.Detail, DateTimeOffset.Now);
        if (_cam2WasReady != Cam2.CameraReady)
        {
            _cam2WasReady = Cam2.CameraReady;
            bool wasLost = _cam2VideoLost;
            _cam2VideoLost = !_cam2WasReady;
            if (_cam2VideoLost || wasLost) Changed();
        }
        Changed(nameof(Cam2VideoLabel));
        Changed(nameof(CanOperateEquipment));
    }

    private void Navigate(Location next)
    {
        if (!LoggedIn || next == _location) return;
        _navigation.Push(_location);
        _location = next;
        _filter = "전체";
        Changed();
    }

    public void Back()
    {
        if (_navigation.Count == 0) return;
        _location = _navigation.Pop();
        _filter = "전체";
        Changed();
    }

    private void OpenCamera(int channel) => Navigate(new Location(channel switch
    {
        0 => Screen.SupplyCamera,
        1 => Screen.Cam2,
        _ => Screen.Camera
    }, channel, Loading: channel == 2));

    public void OpenEquipment() => Navigate(new Location(Screen.Equipment));

    internal void ReconnectLoadingCamera()
    {
        if (!DeviceCommunicationEnabled) return;
        var address = LoadingCameraFeed.Endpoint;
        _loadingVideo.Stop();
        LoadingCameraFeed.Connection.PropertyChanged -= OnDisplayChanged;
        LoadingCameraFeed = new LiveFeed(InspectionLine.Cameras[2], address);
        LoadingCameraFeed.Connection.PropertyChanged += OnDisplayChanged;
        LoadingCameraFeed.Connection.Begin();
        BindEquipmentDisplays();
        Equipment.CameraSourcesChanged([null, null, address]);
        _loadingVideo.Connect([LoadingCameraFeed]);
        Changed();
    }

    private void OnFeedStateChanged(LiveFeed feed, FeedState previous)
    {
        if (feed.Camera.Index == 2)
        {
            if (!ReferenceEquals(feed, LoadingCameraFeed) || !LoggedIn || _loggingOut || _closing) return;
            // A retry must receive a frame before it can clear an earlier video loss.
            if ((feed.State == FeedState.Online || feed.VideoLost) && feed.VideoLost != _cam3VideoLost)
            {
                _cam3VideoLost = feed.VideoLost;
            }
            Changed();
            return;
        }
        if (feed.State == FeedState.Offline || previous == FeedState.Offline)
            RecordConnection(feed.Camera, feed.State == FeedState.Online);
        else Changed();
    }

    private void RecordConnection(Camera camera, bool connected)
    {
        var alarm = new ConnectionAlarm(DateTime.Now, camera, connected) { Id = ++_nextAlarmId };
        AlarmHistory.Insert(0, alarm);
        if (AlarmHistory.Count > MaxAlarmHistory) AlarmHistory.RemoveAt(AlarmHistory.Count - 1);
        Changed();
    }

    private void OnTick(object? sender, EventArgs args)
    {
        double seconds = Math.Min(_elapsed.Elapsed.TotalSeconds, 1);
        _elapsed.Restart();
        DateTime now = DateTime.Now;
        string clock = now.ToString("yyyy-MM-dd   HH:mm:ss");
        if (_clock != clock)
        {
            _clock = clock;
            Changed(nameof(Clock));
            _ = PollAgv1Async();
            _ = PollAgv2Async();
            if (LoggedIn)
            {
                ObserveCam1();
                Equipment.SupplyReading(Supply.Engaged, Supply.Status, now);
                Equipment.LocalCam2Reading(Cam2.CameraReady, Cam2.Detail, now);
                Equipment.ExpireHeartbeats(now);
            }
        }
        if (!LoggedIn) return;
        ObserveRejectInterlock();
        Fleet[1].AdvanceLiveMap(seconds);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string? property = null)
    {
        if (_palletDispatch is { IsCancellationRequested: false } pending && !CanOperateEquipment) pending.Cancel();
        if (property is null) Cam2.PreviewVisible = CameraOverview;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        if (property is nameof(CanOperateEquipment) or nameof(WorkspaceEnabled)) NotifyAgv1Controls();
    }

    public ValueTask DisposeAsync() => ShutdownAsync(null);

    internal async ValueTask ShutdownAsync(Func<Agv2BridgeClient, string, long, CancellationToken, Task>? flushAgv2)
    {
        if (_closing) return;
        _closing = true;
        _deviceSession?.Cancel();
        Task agvDelivery = Task.CompletedTask;
        _lineStopRequested = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        StopConnectionDisplay();
        Supply.PropertyChanged -= OnSupplyChanged;
        Cam2.PropertyChanged -= OnCam2Changed;
        Cam2.HeightObservationInterrupted -= OnRejectCameraInterrupted;
        var stopReject = StopRejectServo();
        var stopCam2 = Cam2.StopAsync();
        _loadingVideo.Reading -= Equipment.CameraReading;
        _video.StateChanged -= OnFeedStateChanged;
        _loadingVideo.StateChanged -= OnFeedStateChanged;
        try
        {
            _video.Dispose();
            _loadingVideo.Dispose();
            try { await Task.WhenAll(StopAgv1Async(), StopAgv2Async()); }
            finally
            {
                agvDelivery = FinishAgv2Async(flushAgv2);
                ReleaseDeviceSession();
                PalletArm.Dispose();
            }
            if (_logoutWork is not null) await _logoutWork;
            if (_stopWork is not null) await _stopWork;
        }
        finally
        {
            try
            {
                await Supply.DisposeAsync();
                ObserveCam1();
                await Task.WhenAll(stopCam2, stopReject);
            }
            finally
            {
                Supply.GearEnded -= _cam1Telemetry.GearEnded;
                Supply.DeviceFault -= OnCam1Fault;
                Supply.Recovered -= OnCam1Recovered;
                _agv1EventRecorder.Flush();
                await Task.WhenAll(Agv1Events.DisposeAsync().AsTask(), Cam1Events.DisposeAsync().AsTask(), Cam2Events.DisposeAsync().AsTask(),
                    Cam3Events.DisposeAsync().AsTask(), Cam2Photos.DisposeAsync().AsTask(), agvDelivery);
                Agv1Events.StatusChanged -= NotifyAgv1RecordNotice;
            }
        }
    }
}
