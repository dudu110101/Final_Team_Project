using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using System.Windows.Threading;
using VisionCell.InspectionAdmin.Models;
using VisionCell.InspectionAdmin.Services;
using VisionCell.InspectionAdmin.Communication;

namespace VisionCell.InspectionAdmin;

public enum Screen { Login, Monitor, Camera }
internal sealed record Location(Screen Page, int Channel = 0, Inspection? Sample = null);
internal sealed class UiCommand(Action<object?> action) : ICommand
{
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => action(parameter);
    public event EventHandler? CanExecuteChanged { add { } remove { } }
}

public sealed partial class StationViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly InspectionLine _line;
    private readonly IInspectionStationService _inspection;
    private readonly IInspectionCommandTransport _transport;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Stack<Location> _navigation = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private long _requestSequence;
    private readonly HashSet<string> _countedResults = [];
    private int _generation;
    private bool _disposed;
    private string _requestStatus = "장치 연결과 검사 준비 상태를 확인하세요.";
    private string _lastCompleted = "수신한 검사 결과가 없습니다.";
    private Location _location = new(Screen.Login);
    private string _filter = "전체", _clock = "";
    private static readonly string[] Filters = ["전체", "정상", "불량"];

    public Screen Page => _location.Page;
    public bool LoggedIn => Page != Screen.Login;
    public bool LiveDetail => _location.Sample == null;
    public bool Pinned => !LiveDetail;
    public string DetailTitle => $"{CurrentCamera.Channel} 상세 모니터링";
    public string ResultHeading => Pinned ? "선택한 검사 기록" : "현재 검사 결과";
    public Camera CurrentCamera => InspectionLine.Cameras[_location.Channel];
    public Frame SelectedFrame => new(CurrentCamera, _location.Sample ?? _line.Current, CurrentCameraConnected, Pinned, Pinned ? null : _inspection.GetLatestFrame(CurrentCamera.Index));
    public bool CurrentCameraConnected => _inspection.IsCameraConnected(CurrentCamera.Index);
    public string ConnectionAction => "연결 상태 점검";
    public ObservableCollection<ConnectionAlarm> AlarmHistory { get; } = [];
    public int ActiveAlarmCount => _inspection.ActiveAlarmCount;
    public bool HasActiveAlarms => ActiveAlarmCount > 0;
    public string AlarmButtonText => HasActiveAlarms ? $"경보 {ActiveAlarmCount}건" : "경보";
    public string AlarmSummary => HasActiveAlarms
        ? string.Join(Environment.NewLine, _inspection.Alarms.Where(a => a.ResolvedAt == null).Select(a => $"{a.Code} · {a.State}"))
        : "현재 검사 알람이 없습니다.";
    public string FrameMessage => Pinned ? "저장된 검사 기록" : Inspecting ? "" : !SelectedFrame.Record.HasData ? (SelectedFrame.Image == null ? "영상 대기" : "") : LineStatus;
    public bool ShowFrameMessage => FrameMessage.Length != 0;
    public IReadOnlyList<Frame> Frames => InspectionLine.Cameras.Select(c => new Frame(c, _line.Current, _inspection.IsCameraConnected(c.Index), LiveFrame: _inspection.GetLatestFrame(c.Index))).ToArray();
    public IReadOnlyList<Inspection> Recent => _line.Records.Take(4).ToArray();
    public IReadOnlyList<Frame> DetailRows => _line.Records
        .Select(record => new Frame(CurrentCamera, record, CurrentCameraConnected, true))
        .Where(frame => Filter == "전체" || frame.Result.Pass == (Filter == "정상"))
        .Take(4).ToArray();
    public IReadOnlyList<string> FilterOptions => Filters;
    public string Filter
    {
        get => _filter;
        set
        {
            if (!Filters.Contains(value) || value == _filter) return;
            _filter = value;
            Changed(nameof(Filter));
            Changed(nameof(DetailRows));
        }
    }
    public int Total => _line.Total;
    public int Good => Total - Bad - _line.Failures;
    public int InspectionFailures => _line.Failures;
    public int Bad => _line.Rejects;
    public int CameraBad => _line.CameraRejects(CurrentCamera.Index);
    public double YieldPercent => Good * 100.0 / Math.Max(1, Good + Bad);
    public double RejectPercent => Bad * 100.0 / Math.Max(1, Good + Bad);
    public bool Inspecting => _inspection.IsBusy;
    public bool Running => _line.Drive == DriveState.Running;
    public bool Paused => _line.Drive == DriveState.Paused;
    public bool Stopped => _line.Drive == DriveState.Stopped;
    public string Clock => _clock;
    public string LineStatus => _inspection.State == InspectionState.ERROR ? "검사 오류"
        : Paused && Inspecting ? "일시정지 요청 · 현재 검사 완료 대기" : _line.DriveLabel;
    public InspectionState InspectionPhase => _inspection.State;
    public string InspectionStateText => $"검사 상태 · {InspectionPresentation.StateLabel(_inspection.State)}";
    public string RequestStatus => _requestStatus;
    public string LastCompleted => _lastCompleted;
    public string StateHistory => _inspection.History.Count == 0 ? "상태 전이 이력 없음"
        : string.Join(Environment.NewLine, _inspection.History.Reverse().Select(t =>
            $"{t.OccurredAt:HH:mm:ss.fff}  {t.From} → {t.To}  {t.Reason}"));
    public string LatestTransition => _inspection.History.LastOrDefault() is { } t
        ? $"{InspectionPresentation.StateLabel(t.From)} → {InspectionPresentation.StateLabel(t.To)}" : "새 검사 요청을 기다리고 있습니다";
    public bool CanRequestSingle => LoggedIn && !Running && !HasEquipmentProblem && _inspection.Interlock.Permit && _operatingMode == InspectionOperatingMode.Manual;
    public bool CanResetInspection => LoggedIn && !Inspecting && _inspection.State == InspectionState.ERROR;
    public ICommand LoginCommand { get; }
    public ICommand LogoutCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand CameraCommand { get; }
    public ICommand ReviewCommand { get; }
    public ICommand LiveCommand { get; }
    public ICommand SetDriveCommand { get; }
    public ICommand InspectOnceCommand { get; }
    public ICommand ResetInspectionCommand { get; }

    public StationViewModel() : this(new RealInspectionService()) { }

    public StationViewModel(IInspectionStationService inspection)
    {
        _inspection = inspection;
        if (inspection.IsSimulation) throw new ArgumentException("실장비 검사 어댑터가 필요합니다.", nameof(inspection));
        _line = new InspectionLine();
        _transport = new InspectionServiceTransport(inspection);
        _inspection.StateChanged += OnInspectionStateChanged;
        _inspection.SnapshotChanged += OnSnapshotChanged;
        LoginCommand = new UiCommand(_ => Login());
        LogoutCommand = new UiCommand(_ => Logout());
        BackCommand = new UiCommand(_ => Back());
        CameraCommand = new UiCommand(item =>
        {
            if (item is Frame frame)
            {
                if (frame.LiveImageUnavailable || !frame.Result.Pass || frame.Result.IsFailed) OpenProblem(frame);
                else Navigate(new Location(Screen.Camera, frame.Camera.Index));
            }
        });
        ReviewCommand = new UiCommand(item =>
        {
            if (item is Inspection row && row.Failed)
                Navigate(new Location(Screen.Camera, row.FailedChannel, row));
        });
        LiveCommand = new UiCommand(_ =>
        {
            _location = _location with { Sample = null };
            Changed();
        });
        SetDriveCommand = new UiCommand(parameter =>
        {
            if (LoggedIn && parameter is DriveState drive) SetDrive(drive);
        });
        InspectOnceCommand = new UiCommand(_ => { _ = InspectOnceAsync(); });
        ResetInspectionCommand = new UiCommand(_ =>
        {
            if (!LoggedIn) return;
            _requestStatus = _inspection.ResetError()
                ? "복구 승인 완료 · 자동 재실행하지 않습니다. 새 ID로 요청하세요."
                : "복구 거부 · 원인 해소 → 알람 확인 → 상태 점검 후 승인하세요.";
            Changed();
        });
        _clock = DateTime.Now.ToString("yyyy-MM-dd   HH:mm:ss");
        _timer.Tick += OnTick;
        InitializeInspectionControls();
        InitializeUserExperience();
        InitializeAdministration();
    }

    public void Start()
    {
        _timer.Start();
    }

    public void Login()
    {
        if (LoggedIn) return;
        _navigation.Clear();
        _location = new Location(Screen.Monitor);
        Changed();
    }

    public void Logout()
    {
        _generation++;
        _line.SetDrive(DriveState.Stopped);
        _inspection.Stop();
        _navigation.Clear();
        _location = new Location(Screen.Login);
        _filter = "전체";
        _requestStatus = "로그아웃으로 검사 운전을 정지했습니다. 재로그인 후 새 요청이 필요합니다.";
        Changed();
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

    private void OnTick(object? sender, EventArgs args)
    {
        DateTime now = DateTime.Now;
        string clock = now.ToString("yyyy-MM-dd   HH:mm:ss");
        if (_clock != clock) { _clock = clock; Changed(nameof(Clock)); }
        if (_inspection.State == InspectionState.ERROR && Running) _line.SetDrive(DriveState.Stopped);
        Changed();
    }

    private void SetDrive(DriveState drive)
    {
        if (_disposed || !LoggedIn) return;
        if (drive == DriveState.Running)
        {
            if (Running) return;
            if (!_inspection.Interlock.Permit)
            {
                _requestStatus = "시작 거부 · 진행 중 검사를 마치거나 오류를 먼저 초기화하세요.";
                Changed();
                return;
            }
            _operatingMode = InspectionOperatingMode.Automatic;
            _requestStatus = "자동 검사 요청 수신 대기";
        }
        else if (drive == DriveState.Paused)
        {
            if (!Running) return;
            _requestStatus = "일시정지 · 신규 요청 차단, 진행 중 검사는 완료합니다.";
        }
        else
        {
            _inspection.Stop();
            _requestStatus = "정지 요청 · 진행 중 검사는 취소하고 다음 검사는 새 요청으로 시작합니다.";
        }
        _line.SetDrive(drive);
        Changed();
    }

    public Task<InspectionRunOutcome> InspectOnceAsync()
    {
        if (_disposed || !LoggedIn || Running || _operatingMode != InspectionOperatingMode.Manual)
        {
            _requestStatus = "단일 검사 거부 · 로그인 후 수동 모드로 전환하세요.";
            Changed();
            return Task.FromResult(new InspectionRunOutcome(InspectionRunStatus.Rejected,
                "INVALID_MODE", _requestStatus));
        }
        return RunInspectionAsync();
    }

    private async Task<InspectionRunOutcome> RunInspectionAsync(InspectionRequest? supplied = null)
    {
        if (!_inspection.DeviceConnected)
        {
            SetStatus("장치 미연결 · 검사 요청을 보낼 수 없습니다.");
            return new(InspectionRunStatus.Rejected, "DEVICE_NOT_CONNECTED", RequestStatus);
        }
        if (!_inspection.Interlock.Permit && !_inspection.IsBusy)
        {
            SetStatus(InterlockSummary);
            return new(InspectionRunStatus.Rejected, "INTERLOCK", RequestStatus);
        }
        int generation = _generation;
        long sequence = ++_requestSequence;
        if (supplied == null && string.IsNullOrWhiteSpace(ProductIdForTest))
        {
            SetStatus("검사할 제품 번호를 입력하세요.");
            return new(InspectionRunStatus.Rejected, "PRODUCT_ID_REQUIRED", RequestStatus);
        }
        var request = supplied ?? new InspectionRequest($"{_sessionId}-CMD-{sequence:D6}",
            ProductIdForTest.Trim());
        _requestStatus = $"로컬 INSPECT · {request.CommandId} · {request.ProductId}";
        Changed();
        var pending = _transport.SendInspectAsync(request, _lifetime.Token);
        Changed();
        var outcome = await pending;
        if (_disposed) return outcome;
        if (outcome.Status is InspectionRunStatus.Completed or InspectionRunStatus.Failed && outcome.Result is { } result)
        {
            RecordResult(result);
        }
        if (outcome.Status == InspectionRunStatus.Failed)
            _line.SetDrive(DriveState.Stopped);
        if (generation == _generation)
            _requestStatus = $"{outcome.Code} · {request.CommandId} · {outcome.Message}";
        Changed();
        return outcome;
    }

    /// <summary>호스트가 인증·역직렬화한 요청을 UI Dispatcher에서 전달합니다. 자동 운전 허용 후에만 수락합니다.</summary>
    public Task<InspectionRunOutcome> AcceptInspectionRequestAsync(InspectionRequest request)
    {
        _dispatcher.VerifyAccess();
        if (!LoggedIn || !Running || _operatingMode != InspectionOperatingMode.Automatic)
            return Task.FromResult(new InspectionRunOutcome(InspectionRunStatus.Rejected, "INVALID_MODE", "자동 검사 수신이 허용되지 않았습니다."));
        return RunInspectionAsync(request);
    }

    private void RecordResult(InspectionResult result)
    {
        if (result.IsSimulation || !_countedResults.Add(result.InspectionId)) return;
        _line.AddResult(result);
        _lastCompleted = $"{result.ProductId} · {result.ResultLabel}";
    }

    private void OnInspectionStateChanged(InspectionTransition transition)
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(new Action(() => { if (!_disposed) Changed(); }));
    }

    private void OnSnapshotChanged()
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(new Action(() => { if (!_disposed) Changed(); }));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string? property = null)
    {
        if (property == null) { RefreshInspectionSnapshots(); AnnounceNewFaults(); }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _generation++;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _inspection.StateChanged -= OnInspectionStateChanged;
        _inspection.SnapshotChanged -= OnSnapshotChanged;
        _lifetime.Cancel();
        _inspection.Dispose();
        _lifetime.Dispose();
    }
}
