using System.Globalization;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace VisionCell.Wpf.PalletArm;

public partial class LoadingCameraView : UserControl
{
    private const string TokenVariable = "VISIONCELL_ARM_TOKEN";
    private const string TokenKey = "cam3-fixed";
    private readonly DispatcherTimer _probeTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Button[] _slots;
    private StationViewModel? _station;
    private CancellationTokenSource? _view;
    private CancellationTokenSource? _operation;
    private PalletPoseFile? _poses;
    private string _enteredToken = "";
    private bool _checking;
    private bool _connected;
    private bool _connectionRequested = true;
    private bool _sessionLoggedIn;

    public LoadingCameraView()
    {
        InitializeComponent();
        _slots = [Slot1, Slot2, Slot3, Slot4, Slot5, Slot6];
        _cells = [Cell1, Cell2, Cell3, Cell4, Cell5, Cell6];
        RecentEvents.ItemsSource = _history;
        ConnectionAddress.Text = $"Pi 주소 {PalletArmClient.Endpoint.Host} · 제어 포트 {PalletArmClient.Endpoint.Port}";
        Loaded += (_, _) => UpdateVisibility();
        IsVisibleChanged += (_, _) => UpdateVisibility();
        // The control is hosted once by MainWindow; navigation only hides it.
        Loaded += (_, _) =>
        {
            if (Window.GetWindow(this) is { } window)
            {
                window.Closed -= OwnerClosed;
                window.Closed += OwnerClosed;
            }
        };
        IsEnabledChanged += (_, _) =>
        {
            if (!IsEnabled)
            {
                _station?.CancelPalletExchange();
                _station?.Cam2.PlacementTrace.Reset();
                _autoArmed = false;
                _operation?.Cancel();
                RefreshActions();
            }
        };
        _probeTimer.Tick += async (_, _) =>
        {
            await CheckAsync();
            await CheckSensorAsync();
        };
        RefreshActions();
    }

    private string Token => _enteredToken;

    internal static string SavedToken => LoginSecrets.Read(TokenKey) ?? Environment.GetEnvironmentVariable(TokenVariable) ?? "";

    internal static void SaveToken(string token)
    {
        if (!IsValidHeader(token))
            throw new InvalidDataException("CAM3 라즈베리파이의 연결 토큰을 입력하세요.");
        LoginSecrets.Save(TokenKey, token);
    }

    private void UpdateVisibility()
    {
        if (!IsLoaded || !IsVisible ||
            DataContext is not StationViewModel { LoggedIn: true } station) return;

        EnsureConnectionSession(station);
        RegisterMainLineControls(station);
    }

    private void RegisterMainLineControls(StationViewModel station)
    {
        station.LoadingStartIssue = MainStartIssue;
        station.StartLoadingAsync = StartFromMainAsync;
        station.StopLoadingAsync = StopFromMainAsync;
    }

    internal void EnsureConnectionSession(StationViewModel station)
    {
        if (_view is not null || !station.DeviceCommunicationEnabled) return;

        LocalToken.Password = SavedToken;
        _enteredToken = LocalToken.Password;
        _connectionRequested = IsValidHeader(Token);
        _station = station;
        _sessionLoggedIn = station.LoggedIn;
        station.Cam3Events.StatusChanged += DeliveryStatusChanged;
        station.PropertyChanged += SessionChanged;
        _view = new CancellationTokenSource();
        LoadPoses(station.LoadingPosePath);
        UpdateConnection(_connectionRequested ? FeedState.Connecting : FeedState.Offline,
            _connectionRequested ? "" : "연결 설정에서 CAM3 토큰을 한 번 등록하세요.");
        var feed = station.LoadingCameraFeed;
        CameraFeed.Content = feed;
        ConnectionAddress.Text = $"Pi 주소 {PalletArmClient.Endpoint.Host} · 제어 포트 {PalletArmClient.Endpoint.Port} · 영상 포트 {feed.Endpoint.Port}";
        station.LoadingCameraReading += UpdateVisibleObjects;
        UpdateVisibleObjects(feed);
        _probeTimer.Start();
        _ = CheckAsync();
    }

    private void OwnerClosed(object? sender, EventArgs e) => Stop();

    private void DeliveryStatusChanged()
    {
        if (Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(DeliveryStatusChanged); return; }
        if (_station is { } station) LogStorageStatus.Text = station.Cam3Events.Status;
    }

    private void SessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_station is not { } station) return;
        if (_sessionLoggedIn && !station.LoggedIn) { Stop(); return; }
        _sessionLoggedIn = station.LoggedIn;
        if (!station.LoggedIn) return;
        if (!station.CanOperateEquipment) station.CancelPalletExchange();
        RefreshConnectionBadge();
        if (e.PropertyName is null or "")
            CameraStatus.Text = $"CAM 3 · {station.LoadingCameraFeed.Connection.Status} · 마지막 수신 {station.LoadingCameraFeed.LastFrame}";
        if (_connected) RegisterMainLineControls(station);
        CameraFeed.Content = station.LoadingCameraFeed;
        bool paused = station.Supply.Status is { LineRunning: true } supply && (station.LoadingResumePending || station.SupplyVideoLost);
        if (_heldSlot.HasValue && station.LoadingPlacementInterrupted)
            RequirePlacementReview();
        if (paused && !_supplyCameraPaused)
        {
            _supplyCameraPaused = true;
            _pausedIdlePose = _lastLoadingPose;
            StopArmed(station.MainSupplyPaused ? "메인 일시정지 · 시작 대기" : "CAM1 영상 중단 · 메인 시작 대기");
        }
        else if (!paused) _supplyCameraPaused = false;
        if (!station.CanOperateEquipment && (_autoArmed || _operation is { IsCancellationRequested: false }))
            StopArmed("작업 중단 · 후속 로봇 명령 중단");
        if (e.PropertyName is null or "" or nameof(StationViewModel.CanOperateEquipment))
            RefreshActions();
    }

    internal void Stop()
    {
        if (_view is not { } source) return;
        _station?.Cam2.PlacementTrace.Reset();
        _station?.Cam3Events.IdentifyPallet(null);
        if (_eventOperationId is not null) FinishEventOperation("CANCELLED", "세션 종료로 후속 명령 취소");
        RecordConnectivity(false, requestedDisconnect: true);
        if (_pendingPlacementCheck.HasValue || _heldSlot.HasValue) RequirePlacementReview();
        _view = null;
        _dockReference = null;
        _autoArmed = false;
        _operation?.Cancel();
        _sensorHealthy = false;
        source.Cancel();
        source.Dispose();
        _probeTimer.Stop();
        if (_station is not null)
        {
            _station.LoadingCameraReading -= UpdateVisibleObjects;
            _station.SetLoadingProcess(false, false);
            _station.Cam3Events.StatusChanged -= DeliveryStatusChanged;
            _station.PropertyChanged -= SessionChanged;
            _station.LoadingStartIssue = null;
            _station.StartLoadingAsync = null;
            _station.StopLoadingAsync = null;
        }
        CameraFeed.Content = null;
        UpdatePickupPreview(null);
        UpdatePalletProjection(null);
        _station?.LoadingArmConnection.End();
        _station?.SetLoadingConnectionLabel("미연결");
        _station = null;
        _enteredToken = "";
        LocalToken.Password = "";
        _connectionRequested = true;
        UpdateConnection(FeedState.Offline);
    }

    private async Task CheckAsync()
    {
        if (!_connectionRequested || _checking || _operation is not null || _view is not { } view ||
            _station is not { DeviceCommunicationEnabled: true } station) return;
        string token = Token;
        if (!IsValidHeader(token))
        {
            UpdateConnection(FeedState.Offline, "상단 연결 설정에서 토큰을 입력한 뒤 장비 연결을 누르세요.");
            return;
        }

        _checking = true;
        try
        {
            var pose = await station.PalletArm.CheckAsync(token, view.Token);
            if (station.DeviceCommunicationEnabled && _connectionRequested && _view == view && _operation is null && Token == token)
            {
                _lastLoadingPose = pose;
                if (station.LoggedIn) RegisterMainLineControls(station);
                UpdateConnection(FeedState.Online);
                RecordConnectivity(true);
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            if (station.DeviceCommunicationEnabled && _connectionRequested && _view == view && _operation is null && Token == token)
            {
                UpdateConnection(FeedState.Offline, ConnectionError(ex));
                RecordConnectivity(false, ex);
            }
        }
        finally { _checking = false; if (_view is not null) RefreshActions(); }
    }

    private void TokenChanged(object sender, RoutedEventArgs e)
    {
        _enteredToken = "";
        _connectionRequested = false;
        if (_view is not null)
            UpdateConnection(FeedState.Offline, "상단 연결 설정에서 토큰을 입력한 뒤 장비 연결을 누르세요.");
    }

    private async void SubmitToken(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _view is null || _operation is not null) return;
        e.Handled = true;
        await ConnectEnteredTokenAsync();
    }

    private void UpdateConnection(FeedState state, string detail = "")
    {
        _connected = state == FeedState.Online;
        if (!_connected)
        {
            _station?.CancelPalletExchange();
            _station?.Cam2.PlacementTrace.Reset();
            _sensorHealthy = false;
            if (_supplyCameraPaused || _pendingPlacementCheck.HasValue || _heldSlot.HasValue) RequirePlacementReview();
            if (_autoArmed) StopArmed($"로봇팔 연결 실패 · {detail}");
        }
        if (_station is { } station)
        {
            if (!_connectionRequested || !IsValidHeader(Token)) station.LoadingArmConnection.End();
            else if (state == FeedState.Connecting) station.BeginLoadingArmDisplay();
            else if (_connected) station.LoadingArmConnection.Received();
        }
        RefreshConnectionBadge();
        ConnectionDetail.Text = detail;
        ConnectionDetail.Visibility = detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RefreshActions();
    }

    private void RefreshConnectionBadge()
    {
        var display = _station?.LoadingArmConnection;
        string label = !IsValidHeader(Token) ? "토큰 입력 대기" : !_connectionRequested ? "연결 해제됨" : display?.Status ?? "미연결";
        ConnectionState.Text = label;
        _station?.SetLoadingConnectionLabel(label);
        ConnectionLight.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            display?.IsOnline == true ? "GoodBrush" : display?.IsLost == true ? "BadBrush" : "MutedBrush");
    }

    private void LoadPoses(string path)
    {
        try
        {
            _poses = PalletPoseFile.Read(path);
            PoseStatus.Text = $"{Path.GetFileName(path)} · 자세 {_poses.PoseCount}개 · 축 순서 {_poses.SavedOrderCount}개";
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _poses = null;
            PoseStatus.Text = "자세 파일 없음\n%LOCALAPPDATA%\\VisionCell\\pallet-poses.json";
        }
        catch (Exception ex) when (IsPoseFileError(ex))
        {
            _poses = null;
            PoseStatus.Text = "자세 JSON을 읽을 수 없습니다.";
        }
        PoseStatus.ToolTip = path;
    }

    private void ImportPoses(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _autoArmed || _station is null) return;
        var picker = new OpenFileDialog
        {
            Title = "저장된 팔레트 자세 파일 불러오기",
            Filter = "자세 JSON (*.json)|*.json",
            CheckFileExists = true,
            FileName = "pallet-poses.json"
        };
        if (picker.ShowDialog(Window.GetWindow(ImportButton)) != true) return;
        try
        {
            var imported = PalletPoseFile.Read(picker.FileName);
            PalletPoseFile.RememberSource(picker.FileName);
            _poses = imported;
            _station.LoadingPosePath = picker.FileName;
            PoseStatus.Text = $"{Path.GetFileName(picker.FileName)} · 자세 {_poses.PoseCount}개 · 축 순서 {_poses.SavedOrderCount}개";
            RecordEvent($"자세 JSON 적용 · {picker.FileName} · 자세 {_poses.PoseCount}개 · 축 순서 {_poses.SavedOrderCount}개");
            PoseStatus.ToolTip = picker.FileName;
            ActionStatus.Text = "";
            RefreshActions();
        }
        catch (Exception ex) when (IsPoseFileError(ex))
        {
            SetActionStatus("자세 JSON 적용 실패 · " + ex.Message);
        }
    }

    private void RefreshActions()
    {
        _station?.SetLoadingProcess(
            _loadingOperation && _operation is { IsCancellationRequested: false },
            _autoArmed, _loadingOperation && _operation?.IsCancellationRequested == true);
        SetAction(PickupButton, _poses?.PickupIssue);
        for (int index = 0; index < _slots.Length; index++)
            SetAction(_slots[index], _poses?.PlacementIssue(index + 1));
        bool manual = _operation is null && !_autoArmed && !_beltBusy && !ExchangeActive;
        bool canMove = _station?.CanOperateEquipment == true && !ExchangePending;
        BeltRunButton.IsEnabled = manual && _connected && canMove;
        BeltStopButton.IsEnabled = _connected && !_beltBusy;
        LocalToken.IsEnabled = ImportButton.IsEnabled = manual;
        ConnectDeviceButton.IsEnabled = manual && !_checking;
        DisconnectDeviceButton.IsEnabled = _connectionRequested;
        bool cameraReady = CurrentFrame() is not null;
        RegionsButton.IsEnabled = RegisterButton.IsEnabled = PalletCornersButton.IsEnabled =
            SuggestedRegionsButton.IsEnabled = manual && cameraReady;
        PickupReferenceButton.IsEnabled = manual && cameraReady && HasRegion(0);
        RetryPickup.IsEnabled = manual;
        ActivateButton.IsEnabled = manual && _connected && canMove;
        string? startIssue = AutomaticIssue(cameraReady);
        StartAutoButton.IsEnabled = manual && !ExchangePending && startIssue is null;
        StartAutoButton.ToolTip = startIssue;
        StopAutoButton.IsEnabled = _autoArmed || _operation is not null || ExchangeActive;
        ReplacePalletButton.IsEnabled = manual && cameraReady && _station?.CanConfirmManualExchange == true;
        ReplacePalletButton.ToolTip = cameraReady
            ? "AGV 정차와 팔레트 안착을 현장에서 확인한 뒤 수동으로 교체를 기록합니다."
            : "CAM 3 영상을 확인하세요.";
    }

    private void SetAction(Button button, string? poseIssue)
    {
        string? issue = _station?.CanOperateEquipment == false ? "카메라 연결과 경보 상태를 확인하세요." :
            _operation is not null || _autoArmed || _beltBusy ? "다른 동작 실행 중" :
            ExchangePending || ExchangeActive ? "팔레트 교체 대기 중" :
            _poses is null ? "자세 JSON을 불러오세요." :
            poseIssue ?? (_connected ? null : "로봇팔 연결을 확인하세요.");
        button.IsEnabled = issue is null;
        button.ToolTip = issue;
    }

    private async void Pickup(object sender, RoutedEventArgs e) => await RunAsync(null);

    private async void Place(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string label })
            await RunAsync(int.Parse(label, CultureInfo.InvariantCulture));
    }

    private Task RunAsync(int? slot)
    {
        if (ExchangePending || ExchangeActive || !_connected || _autoArmed || _poses is not { } poses || _station is not { } station ||
            (slot is int number ? poses.PlacementIssue(number) : poses.PickupIssue) is not null)
            return Task.CompletedTask;

        string token = Token;
        if (!IsValidHeader(token)) return Task.CompletedTask;
        var before = slot.HasValue && CurrentFrame() is { } frame ? Classify(slot.Value, frame) : PalletOccupancy.Unknown;
        return ExecuteAsync(slot is int target ? $"{target}번 적재 명령 전송 중" : "집기 명령 전송 중", async (ct, progress) =>
        {
            station.Cam2.PlacementTrace.Reset();
            _eventSlot = slot;
            _eventPhase = slot.HasValue ? "적재" : "분류";
            if (_station?.LoadingResumePending == true || _pendingPlacementCheck.HasValue || _heldSlot.HasValue)
                RequirePlacementReview();
            _lastLoadingPose = await station.PalletArm.MoveAsync(poses, slot, token, ct, progress);
            ct.ThrowIfCancellationRequested();
            SetActionStatus(slot is int placed ? $"{placed}번 적재 명령 전송 완료" : "집기 명령 전송 완료 · CAM 3으로 확인하세요.");
            if (slot is int slotNumber) await VerifyManualPlacementAsync(slotNumber, before, ct);
        }, loading: true);
    }

    private static bool IsValidHeader(string token) =>
        !string.IsNullOrWhiteSpace(token) && !token.Any(char.IsControl);

    private static bool IsPoseFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    private static bool IsConnectionError(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or InvalidDataException or IOException or ObjectDisposedException;

    private static string ConnectionError(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: not null } or InvalidDataException => ex.Message,
        OperationCanceledException => "라즈베리파이 또는 Mega의 응답 시간이 초과됐습니다.",
        _ => "라즈베리파이 중계 주소와 네트워크 연결을 확인하세요."
    };
}
