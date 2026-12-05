using System.ComponentModel;
using System.Globalization;
using VisionCell.Supply;

namespace VisionCell.Wpf.Models;

public enum EquipmentKind { Arm, Agv, Server, Camera }

public sealed class EquipmentCard(string name, EquipmentKind kind) : INotifyPropertyChanged
{
    public string Name { get; } = name;
    public EquipmentKind Kind { get; } = kind;
    public bool Connected { get; private set; }
    public DateTimeOffset? LastResponse { get; private set; }
    private ConnectionDisplay? _primary, _side;
    public string Status => _primary is null ? (Connected ? "연결 정상" : "연결 끊김")
        : _side is null ? _primary.Status : ConnectionDisplay.Combined(_primary, _side);
    public bool ConfirmedLost => Status == "연결 끊김";
    public bool ConfirmedOnline => Status == "연결 정상";

    internal void BindDisplay(ConnectionDisplay primary, ConnectionDisplay? side = null)
    {
        if (_primary == primary && _side == side) return;
        if (_primary != null) _primary.PropertyChanged -= DisplayChanged;
        if (_side != null) _side.PropertyChanged -= DisplayChanged;
        _primary = primary;
        _side = side;
        _primary.PropertyChanged += DisplayChanged;
        if (_side != null) _side.PropertyChanged += DisplayChanged;
        DisplayChanged(this, new PropertyChangedEventArgs(null));
    }

    private void DisplayChanged(object? sender, PropertyChangedEventArgs args) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    public string? Detail { get; private set; }
    public string ResponseTip => (Detail is null ? (ConfirmedOnline ? "응답 시각: " : "마지막 응답 시각: ") : $"{Detail}\n최근 정상 상태 확인: ") +
        ((_primary is null ? LastResponse : _primary.LastResponse)?.ToLocalTime().ToString("HH:mm:ss") ?? "수신 기록 없음");

    internal void SetDetail(string? detail)
    {
        if (Detail == detail) return;
        Detail = detail;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    internal void Update(bool connected, DateTimeOffset? response = null, bool reset = false)
    {
        var next = reset ? null : LastResponse;
        if (!reset && response is { } timestamp && (next is null || timestamp > next)) next = timestamp;
        bool changed = Connected != connected || next?.ToUnixTimeSeconds() != LastResponse?.ToUnixTimeSeconds();
        LastResponse = next;
        Connected = connected;
        if (changed) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class EquipmentBoard
{
    private static EquipmentCard[] CreateCards() =>
    [
        new("로봇팔 1", EquipmentKind.Arm), new("로봇팔 2", EquipmentKind.Arm),
        new("AGV 1", EquipmentKind.Agv), new("AGV 2", EquipmentKind.Agv), new("서버", EquipmentKind.Server),
        .. InspectionLine.Cameras.Select(cam => new EquipmentCard($"CAM{cam.Index + 1} · {cam.Name}", EquipmentKind.Camera))
    ];
    private const int Server = 4, FirstCamera = 5;
    private readonly EquipmentCard[] _live = CreateCards();
    private readonly Uri?[] _cameraEndpoints = new Uri?[InspectionLine.Cameras.Length];
    private Uri? _serverEndpoint;
    private bool _supplyActive;
    public IReadOnlyList<EquipmentCard> Cards => _live;

    internal void BindConnections(ConnectionDisplay supplyArm, ConnectionDisplay loadingArm, ConnectionDisplay supplyCamera,
        ConnectionDisplay top, ConnectionDisplay side, ConnectionDisplay loadingCamera)
    {
        _live[0].BindDisplay(supplyArm);
        _live[1].BindDisplay(loadingArm);
        _live[FirstCamera].BindDisplay(supplyCamera);
        _live[FirstCamera + 1].BindDisplay(top, side);
        _live[FirstCamera + 2].BindDisplay(loadingCamera);
    }

    internal void CameraSourcesChanged(IReadOnlyList<Uri?>? addresses)
    {
        for (int i = 1; i < _cameraEndpoints.Length; i++)
        {
            var endpoint = addresses?[i];
            bool newDevice = endpoint != null && _cameraEndpoints[i] != endpoint;
            _live[FirstCamera + i].Update(false, reset: newDevice);
            if (endpoint != null) _cameraEndpoints[i] = endpoint;
        }
    }

    internal void CameraReading(LiveFeed feed) =>
        _live[FirstCamera + feed.Camera.Index].Update(feed.State == FeedState.Online, feed.LastReceived);

    internal void LocalCam2Reading(bool connected, string? detail, DateTimeOffset received)
    {
        var camera = _live[FirstCamera + 1];
        camera.SetDetail(detail);
        camera.Update(connected, connected ? received : null);
    }

    internal void SupplyReading(bool engaged, SupplyStatus? status, DateTimeOffset now)
    {
        var arm = _live[0];
        var camera = _live[FirstCamera];
        if (engaged)
        {
            bool pi = status?.PiConnected == true, arduino = status?.ArduinoResponding == true;
            bool live = status?.CameraLive == true;
            arm.SetDetail($"Pi {(pi ? "연결" : "대기")} · Arduino {(arduino ? "응답" : "대기")} · {status?.Phase ?? "연결 중"}");
            arm.Update(pi && arduino, pi && arduino ? now : null);
            camera.SetDetail(live ? "CAM1 최신 영상 수신 중" : "CAM1 영상 대기");
            camera.Update(live, live ? now : null);
        }
        else if (_supplyActive)
        {
            arm.SetDetail(null);
            camera.SetDetail(null);
            arm.Update(false);
            camera.Update(false);
        }
        _supplyActive = engaged;
    }

    internal void BeginServer(Uri endpoint)
    {
        for (int i = _supplyActive ? 1 : 0; i <= Server; i++)
            _live[i].Update(false, reset: endpoint != _serverEndpoint);
        _serverEndpoint = endpoint;
    }

    internal void ServerOffline()
    {
        for (int i = _supplyActive ? 1 : 0; i <= Server; i++) _live[i].Update(false);
    }

    // 서버의 OFFLINE 보고 시각은 마지막 정상 응답과 다를 수 있습니다.
    internal void ServerHeartbeat(DateTimeOffset received) => _live[Server].Update(true, received);
    internal void ServerUnavailable() => _live[Server].Update(false);

    internal void DeviceReading(ServerDevice[] devices, DateTimeOffset received)
    {
        var reported = new ServerDevice?[Server];
        foreach (var device in devices)
        {
            int index = DeviceIndex(device.DeviceId);
            if (index < 0) index = DeviceIndex(device.Name);
            if (index >= 0) reported[index] = device;
        }
        for (int i = _supplyActive ? 1 : 0; i < reported.Length; i++)
        {
            var device = reported[i];
            if (device?.ConnectionStatus == "ONLINE" && DateTimeOffset.TryParse(device.LastSeenAt,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lastSeen))
            {
                _live[i].Update(received - lastSeen <= HeartbeatTimeout, lastSeen);
            }
            else _live[i].Update(false);
        }
    }

    // 제공된 서버의 하트비트 주기는 5초이고 연결 만료는 20초입니다.
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(20);
    internal void ExpireHeartbeats(DateTimeOffset now)
    {
        for (int i = _supplyActive ? 1 : 0; i < Server; i++)
            if (_live[i].Connected && now - _live[i].LastResponse > HeartbeatTimeout) _live[i].Update(false);
    }

    private static int DeviceIndex(string? value)
    {
        string key = new string((value ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return key switch
        {
            "ARM1" or "ROBOT1" or "ROBOTARM1" or "로봇팔1" => 0,
            "ARM2" or "ROBOT2" or "ROBOTARM2" or "로봇팔2" => 1,
            "AGV1" => 2, "AGV2" => 3, _ => -1
        };
    }

    internal void Reset()
    {
        foreach (var card in _live)
        {
            card.SetDetail(null);
            card.Update(false, reset: true);
        }
        _supplyActive = false;
        Array.Clear(_cameraEndpoints);
        _serverEndpoint = null;
    }
}
