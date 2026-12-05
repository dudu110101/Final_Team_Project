using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using VisionCell.Wpf.Models;

namespace VisionCell.Wpf;

public partial class ServerMonitorWindow : Window
{
    internal static readonly Uri FixedAddress = new("http://192.168.0.178:8004/");
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _adoptGate = new(1, 1);
    private readonly List<ProcessEvent> _events = [];
    private readonly EquipmentBoard? _equipment;
    private readonly PalletArm.Cam3EventOutbox? _cam3Events;
    private readonly Cam1EventOutbox? _cam1Events;
    private readonly StationViewModel? _station;
    private const string SortingDeviceId = "CAM3-ARM";
    private const string RegistrationHint = "서버_최초장비등록.ps1에서 장비 등록을 확인하세요.";
    private CancellationTokenSource? _sessionCancellation;
    private CentralServerClient? _client;
    private string? _workerUserId, _pallet, _attachedPallet;
    private bool _ending, _cam1Attached, _cam3Attached;
    private string _cam1Destination = "서버 연결 대기", _cam3Destination = "서버 연결 대기";
    private string? _cam2Issue;
    private bool _registeringCam2;
    private Task _adoption = Task.CompletedTask;
    private Task _polling = Task.CompletedTask, _sessionCleanup = Task.CompletedTask;
    private ServerInspection[] _inspections = [];
    private long _cursor;
    internal Task SessionEnding { get; private set; } = Task.CompletedTask;
    internal CentralServerClient? SessionClient => _client;
    internal ServerSession? Session { get; private set; }
    internal event Action? WorkerSessionExpired;
    public event Action<string>? StatusChanged;

    public ServerMonitorWindow() : this(null) { }

    public ServerMonitorWindow(EquipmentBoard? equipment) : this(equipment, null) { }

    internal ServerMonitorWindow(EquipmentBoard? equipment, PalletArm.Cam3EventOutbox? cam3Events,
        Cam1EventOutbox? cam1Events = null, StationViewModel? station = null)
    {
        _equipment = equipment;
        _cam3Events = cam3Events;
        _cam1Events = cam1Events;
        _station = station;
        InitializeComponent();
        Address.Text = FixedAddress.AbsoluteUri;
        LoginStatus.Text = "등록된 지문으로 로그인하면 작업자의 서버 연결 상태를 확인할 수 있습니다.";
        if (_cam1Events is not null) _cam1Events.StatusChanged += UpdateDeliveryStatus;
        if (_cam3Events is not null) _cam3Events.StatusChanged += UpdateDeliveryStatus;
        if (_station is not null) _station.Cam2Events.StatusChanged += UpdateDeliveryStatus;
        UpdateDeliveryStatus();
        Closing += (_, e) =>
        {
            if (_ending || (_station is not { LoggedIn: true } && _workerUserId is null && _client is null)) return;
            e.Cancel = true;
            Hide();
        };
        Closed += (_, _) =>
        {
            _ending = true;
            if (_cam1Events is not null) _cam1Events.StatusChanged -= UpdateDeliveryStatus;
            if (_cam3Events is not null) _cam3Events.StatusChanged -= UpdateDeliveryStatus;
            if (_station is not null) _station.Cam2Events.StatusChanged -= UpdateDeliveryStatus;
            _lifetime.Cancel();
            _equipment?.ServerOffline();
            SessionEnding = FinishWindowAsync(EndSessionAsync());
        };
    }

    private async Task FinishWindowAsync(Task cleanup)
    {
        try
        {
            await cleanup;
            // The caller of AdoptWorkerSessionAsync has already handled an unsuccessful sign-in.
            try { await _adoption; }
            catch (Exception error) when (IsDeliveryError(error)) { }
        }
        finally { _lifetime.Dispose(); }
    }

    public void EndMonitoring()
    {
        _ending = true;
        Close();
    }

    internal ServerDevice[] RegisteredDevices => Devices.ItemsSource as ServerDevice[] ?? [];

    internal Task PauseForShutdown()
    {
        _ending = true;
        _lifetime.Cancel();
        return _polling;
    }

    internal Task AdoptWorkerSessionAsync(CentralServerClient client, ServerSession session) =>
        _adoption = AdoptWorkerAsync(client, session);

    private async Task AdoptWorkerAsync(CentralServerClient client, ServerSession session)
    {
        bool adopted = false;
        try
        {
            if (_ending) throw new OperationCanceledException();
            if (string.IsNullOrWhiteSpace(session.UserId) ||
                (_workerUserId is not null && !string.Equals(_workerUserId, session.UserId, StringComparison.Ordinal)))
                throw new InvalidOperationException("현재 작업자와 같은 서버 계정으로 다시 인증하세요.");
            _workerUserId = session.UserId;
            await _adoptGate.WaitAsync(_lifetime.Token);
            try
            {
                await EndSessionAsync();
                _lifetime.Token.ThrowIfCancellationRequested();
                OpenMonitor(client, session);
                adopted = true;
            }
            finally { _adoptGate.Release(); }
        }
        finally { if (!adopted) await ReleaseClientAsync(client); }
    }

    private void OpenMonitor(CentralServerClient client, ServerSession session)
    {
        _client = client;
        Session = session;
        _sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _pallet = _cam3Events?.PalletFor(client.ServerAddress, SortingDeviceId);
        PalletIdentity.Text = _pallet ?? "";
        Address.Text = client.ServerAddress;
        _equipment?.BeginServer(new Uri(client.ServerAddress));
        _equipment?.ServerHeartbeat(DateTimeOffset.Now);
        StatusChanged?.Invoke("연결 중");
        ConnectionStatus.Text = $"서버 연결 확인 중 · {session.UserId} ({session.Role})";
        Statistics.Text = "검사 통계를 불러오는 중입니다.";
        LoginPanel.Visibility = Visibility.Collapsed;
        MonitorPanel.Visibility = Visibility.Visible;
        _polling = PollAsync(client, session, _sessionCancellation.Token);
    }

    private async Task PollAsync(CentralServerClient client, ServerSession session, CancellationToken token)
    {
        // Publish the poll task before a fast response can expire this session.
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                token.ThrowIfCancellationRequested();
                await Task.WhenAll(RefreshDeliveryAsync(client, session, token), RefreshMonitorAsync(client, token));
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized && !token.IsCancellationRequested)
        {
            // EndSession waits for this poll to leave before handing the client to the next user.
            _ = Dispatcher.BeginInvoke(new Action(() => _ = ExpireSessionAsync(client)));
        }
        catch (Exception error) when (token.IsCancellationRequested && IsDeliveryError(error)) { }
    }

    private async Task RefreshMonitorAsync(CentralServerClient client, CancellationToken token)
    {
        try
        {
            var snapshot = await client.ReadSnapshotAsync(_cursor, token);
            token.ThrowIfCancellationRequested();
            ApplySnapshot(snapshot);
        }
        catch (Exception error) when (IsConnectionError(error) && error is not HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } && !token.IsCancellationRequested)
        {
            Statistics.Text = $"검사 기록 조회 대기 · {ConnectionError(error)}";
        }
    }

    private async Task RefreshDeliveryAsync(CentralServerClient client, ServerSession session, CancellationToken token)
    {
        try
        {
            var health = await client.ReadHealthAsync(token);
            token.ThrowIfCancellationRequested();
            if (!health.IsConnected || health.SchemaVersion != 5)
                throw new InvalidDataException("중앙 서버의 V5 데이터베이스 연결을 확인하세요.");
            _equipment?.ServerHeartbeat(DateTimeOffset.Now);
            var devices = await client.ReadDevicesAsync(token);
            token.ThrowIfCancellationRequested();
            _equipment?.DeviceReading(devices, DateTimeOffset.Now);
            Devices.ItemsSource = devices;
            _cam2Issue = null;
            await Task.WhenAll(
                ObserveChannelAsync(SyncCam1Async(client, devices, health, token), message => _cam1Destination = message, token),
                ObserveChannelAsync(SyncCam3Async(client, devices, token), message => _cam3Destination = message, token),
                ObserveChannelAsync(_station?.SyncCam2DeliveryAsync(client, devices, token) ?? Task.CompletedTask,
                    message => _cam2Issue = message, token),
                ObserveChannelAsync(_station?.SyncAgv1DeliveryAsync(client, devices, token) ?? Task.CompletedTask,
                    message => _station?.SetAgv1DeliveryIssue(message), token),
                _station?.SendAgv2LiveAsync(client, devices, token) ?? Task.CompletedTask,
                _station?.ForwardAgv2EventsAsync(client, devices, token) ?? Task.CompletedTask);
            token.ThrowIfCancellationRequested();
            UpdateDeliveryStatus();
            ConnectionStatus.Text = $"서버 연결 정상 · {session.UserId} ({session.Role}) · {DateTime.Now:HH:mm:ss} 갱신";
            StatusChanged?.Invoke("연결 정상");
        }
        catch (Exception error) when (IsDeliveryError(error) && error is not HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } && !token.IsCancellationRequested)
        {
            _equipment?.ServerOffline();
            await DetachDeliveryAsync(client);
            if (token.IsCancellationRequested) return;
            Devices.ItemsSource = null;
            ConnectionStatus.Text = $"장비 연결 재확인 중 · {ConnectionError(error)}";
            StatusChanged?.Invoke("서버 재연결 대기");
        }
    }

    private static async Task ObserveChannelAsync(Task sync, Action<string> report, CancellationToken token)
    {
        try { await sync; }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { report("기록 연결 대기 · " + error.Message); }
    }

    private async Task ExpireSessionAsync(CentralServerClient client)
    {
        if (_ending || !ReferenceEquals(_client, client)) return;
        ShowLogin("작업자 인증이 만료되었습니다. 같은 지문으로 다시 인증하세요. 미전송 기록은 보관 중입니다.");
        await EndSessionAsync();
        if (_ending || _client is not null) return;
        WorkerSessionExpired?.Invoke();
    }

    private void ApplySnapshot(ServerSnapshot snapshot)
    {
        Statistics.Text = snapshot.Statistics.Summary;
        if (!_inspections.SequenceEqual(snapshot.Inspections))
        {
            string? selectedId = (Inspections.SelectedItem as ServerInspection)?.InspectionId;
            _inspections = snapshot.Inspections;
            Inspections.ItemsSource = _inspections;
            Inspections.SelectedItem = _inspections.FirstOrDefault(item => item.InspectionId == selectedId);
        }

        if (snapshot.Events.Items.Length != 0)
        {
            _events.AddRange(snapshot.Events.Items);
            if (_events.Count > 200) _events.RemoveRange(0, _events.Count - 200);
            Events.ItemsSource = _events.AsEnumerable().Reverse().ToArray();
            _cursor = snapshot.Events.NextCursor;
        }

        Errors.ItemsSource = snapshot.Errors;
        int unresolved = snapshot.Errors.Count(error => error.ResolvedAt is null);
        AlarmTab.Header = unresolved > 0 ? $"경보 기록 · 미해결 {unresolved}건" : "경보 기록";
    }

    private async void Inspection_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, Inspections)) return;
        Measurements.ItemsSource = null;
        if (_client is not { } client || _sessionCancellation is null || Inspections.SelectedItem is not ServerInspection row)
        {
            MeasurementStatus.Text = "검사 기록을 선택하면 측정값을 표시합니다.";
            return;
        }

        var cancellation = _sessionCancellation.Token;
        MeasurementStatus.Text = "측정값을 불러오는 중입니다.";
        try
        {
            var detail = await client.ReadInspectionAsync(row.InspectionId, cancellation);
            if (cancellation.IsCancellationRequested || !ReferenceEquals(row, Inspections.SelectedItem)) return;
            Measurements.ItemsSource = detail.Measurements;
            MeasurementStatus.Text = detail.Measurements.Length == 0 ? "등록된 측정값이 없습니다." : $"측정 상세 · {row.InspectionId}";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (IsConnectionError(error))
        {
            if (!cancellation.IsCancellationRequested && ReferenceEquals(row, Inspections.SelectedItem))
                MeasurementStatus.Text = ConnectionError(error);
        }
    }

    private void ShowLogin(string message)
    {
        _equipment?.ServerOffline();
        StatusChanged?.Invoke("미연결");
        MonitorPanel.Visibility = Visibility.Collapsed;
        LoginPanel.Visibility = Visibility.Visible;
        LoginStatus.Text = message;
        Statistics.Text = ConnectionStatus.Text = "";
        _inspections = [];
        _events.Clear();
        _cursor = 0;
        Inspections.ItemsSource = Measurements.ItemsSource = Events.ItemsSource = Devices.ItemsSource = Errors.ItemsSource = null;
        AlarmTab.Header = "경보 기록";
    }

    private Task EndSessionAsync()
    {
        if (_client is not { } client) return _sessionCleanup;
        _client = null;
        Session = null;
        var cancellation = _sessionCancellation!;
        _sessionCancellation = null;
        client.StopSessionRequests();
        cancellation.Cancel();
        return _sessionCleanup = CloseSessionAsync(client, cancellation, _polling);
    }

    private async Task CloseSessionAsync(CentralServerClient client, CancellationTokenSource cancellation, Task polling)
    {
        try { await polling; }
        finally
        {
            try { await DetachDeliveryAsync(client); }
            finally
            {
                cancellation.Dispose();
                await ReleaseClientAsync(client);
            }
        }
    }

    private async Task DetachDeliveryAsync(CentralServerClient client)
    {
        await Task.WhenAll(_cam1Events?.DetachAsync(client) ?? Task.CompletedTask,
            _cam3Events?.DetachAsync(client) ?? Task.CompletedTask,
            _station?.DetachAgv1DeliveryAsync(client) ?? Task.CompletedTask,
            _station?.DetachCam2DeliveryAsync(client) ?? Task.CompletedTask);
        _cam1Attached = _cam3Attached = false;
        _cam2Issue = null;
        _attachedPallet = null;
        _cam1Destination = _cam3Destination = "서버 장비 확인 대기";
        PalletSettings.IsEnabled = false;
        UpdateDeliveryStatus();
    }

    private static async Task ReleaseClientAsync(CentralServerClient client)
    {
        try { await client.LogoutAsync(); }
        catch (Exception error) when (IsConnectionError(error)) { }
        finally { client.Dispose(); }
    }

    private async Task SyncCam1Async(CentralServerClient client, ServerDevice[] devices, ServerHealth health, CancellationToken token)
    {
        if (_cam1Events is null) return;
        const string id = Cam1EventOutbox.SupplyDeviceId;
        if (!ServerDevice.IsRegistered(devices, id, "SUPPLY_ARM"))
        {
            if (_cam1Attached) await _cam1Events.DetachAsync(client);
            _cam1Attached = false;
            _cam1Destination = $"{id} (SUPPLY_ARM) 미확인 · {RegistrationHint}";
            return;
        }
        if (_cam1Attached) return;
        await _cam1Events.AttachAsync(client, id, health);
        token.ThrowIfCancellationRequested();
        _cam1Attached = true;
        _cam1Destination = id;
    }

    private async Task SyncCam3Async(CentralServerClient client, ServerDevice[] devices, CancellationToken token)
    {
        if (_cam3Events is null) return;
        if (!ServerDevice.IsRegistered(devices, SortingDeviceId, "LOAD_ARM"))
        {
            if (_cam3Attached) await _cam3Events.DetachAsync(client);
            _cam3Attached = false;
            _cam3Destination = $"{SortingDeviceId} (LOAD_ARM) 미확인 · {RegistrationHint}";
            PalletSettings.IsEnabled = false;
            return;
        }
        var pallet = _pallet;
        if (_cam3Attached && _attachedPallet == pallet) return;
        await _cam3Events.AttachAsync(client, SortingDeviceId, pallet);
        token.ThrowIfCancellationRequested();
        _cam3Attached = true;
        _attachedPallet = pallet;
        _cam3Destination = SortingDeviceId;
        PalletSettings.IsEnabled = true;
    }

    private void SavePallet_Click(object sender, RoutedEventArgs e)
    {
        if (_cam3Attached)
        {
            _pallet = string.IsNullOrWhiteSpace(PalletIdentity.Text) ? null : PalletIdentity.Text.Trim();
            _cam3Events?.IdentifyPallet(_pallet);
        }
    }

    private void UpdateDeliveryStatus()
    {
        if (Dispatcher.HasShutdownStarted || _ending) return;
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(UpdateDeliveryStatus); return; }
        Cam1DeliveryStatus.Text = $"CAM1 · {_cam1Destination} · {_cam1Events?.Status ?? "기록 대기"}";
        Cam3DeliveryStatus.Text = $"CAM3 · {_cam3Destination} · {_cam3Events?.Status ?? "기록 대기"}";
        Cam2DeliveryStatus.Text = $"CAM2 · {_cam2Issue ?? _station?.Cam2DeliveryStatus ?? "기록 대기"}";
        RegisterCam2Button.Visibility = CanRegisterCam2() ? Visibility.Visible : Visibility.Collapsed;
        RegisterCam2Button.IsEnabled = !_registeringCam2;
        string agv2 = $"AGV2 · {_station?.Agv2RecordNotice ?? "운행 이력 대기"}";
        if (_station?.Fleet[1].IsLive == true) agv2 += " · " + _station.Agv2LiveNotice;
        AgvDeliveryStatus.Text = _station?.Fleet[0].IsLive == true
            ? $"AGV1 · {_station.Agv1RecordNotice}\n{agv2}" : agv2;
    }

    private bool CanRegisterCam2() => _station is not null && _client is not null &&
        Session?.Role == "ADMIN" && Devices.ItemsSource is ServerDevice[] devices &&
        StationViewModel.ResolveCam2Device(devices) is null &&
        !devices.Any(item => item.DeviceId == StationViewModel.Cam2DeviceId);

    private async void RegisterCam2_Click(object sender, RoutedEventArgs e)
    {
        if (_registeringCam2 || !CanRegisterCam2() || _client is not { } client ||
            _sessionCancellation is not { } session || _station is not { } station) return;
        var token = session.Token;
        _registeringCam2 = true;
        RegisterCam2Button.IsEnabled = false;
        try
        {
            await client.RegisterCam2DeviceAsync(token);
            var devices = await client.ReadDevicesAsync(token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_client, client)) return;
            Devices.ItemsSource = devices;
            if (!ServerDevice.IsRegistered(devices, StationViewModel.Cam2DeviceId, StationViewModel.Cam2DeviceType))
                throw new InvalidDataException("서버에서 CAM2 장비 등록을 확인하지 못했습니다.");
            await station.SyncCam2DeliveryAsync(client, devices, token);
            _cam2Issue = null;
        }
        catch (Exception error) when (IsDeliveryError(error))
        {
            if (!token.IsCancellationRequested) _cam2Issue = "장비 등록 확인 필요 · " + ConnectionError(error);
        }
        finally
        {
            _registeringCam2 = false;
            UpdateDeliveryStatus();
        }
    }

    private static bool IsDeliveryError(Exception error) =>
        IsConnectionError(error) || error is IOException or UnauthorizedAccessException or InvalidOperationException;

    private static bool IsConnectionError(Exception error) =>
        error is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException;

    private static string ConnectionError(Exception error) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => "이 계정에 요청 권한이 없습니다.",
        HttpRequestException { StatusCode: { } status } => $"서버가 HTTP {(int)status}로 응답했습니다.",
        OperationCanceledException => "서버 응답 시간이 초과됐습니다.",
        HttpRequestException => "서버에 연결할 수 없습니다. 주소와 서버 실행 상태를 확인하세요.",
        InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException => error.Message,
        _ => "서버 응답 형식을 확인하세요."
    };
}
