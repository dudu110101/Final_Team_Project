using System.ComponentModel;
using System.Windows.Threading;

namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    private readonly DispatcherTimer _displayTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly bool[] _announcedCameraLoss = new bool[3];
    public ConnectionDisplay LoadingArmConnection { get; } = new();
    internal event Action? CameraConnectionDisplayChanged;
    private long _lastLoadingReplies;

    private ConnectionDisplay[] DeviceDisplays() =>
        [Supply.CameraConnection, Supply.ArmConnection, Cam2.Connection, Cam2.Height.Connection,
         LoadingCameraFeed.Connection, LoadingArmConnection];

    private void BindEquipmentDisplays() => Equipment.BindConnections(Supply.ArmConnection, LoadingArmConnection,
        Supply.CameraConnection, Cam2.Connection, Cam2.Height.Connection, LoadingCameraFeed.Connection);

    private void StartConnectionDisplay()
    {
        Array.Clear(_announcedCameraLoss);
        _lastLoadingReplies = PalletArm.ValidReplies;
        foreach (var display in DeviceDisplays()) display.PropertyChanged += OnDisplayChanged;
        LoadingCameraFeed.Connection.Begin();
        BindEquipmentDisplays();
        _displayTimer.Tick += CheckConnectionDisplays;
        _displayTimer.Start();
    }

    private void StopConnectionDisplay()
    {
        _displayTimer.Stop();
        _displayTimer.Tick -= CheckConnectionDisplays;
        foreach (var display in DeviceDisplays())
        {
            display.PropertyChanged -= OnDisplayChanged;
            display.End();
        }
        Array.Clear(_announcedCameraLoss);
    }

    internal void BeginLoadingArmDisplay()
    {
        _lastLoadingReplies = PalletArm.ValidReplies;
        LoadingArmConnection.Begin();
    }

    private void CheckConnectionDisplays(object? sender, EventArgs args)
    {
        if (!DeviceCommunicationEnabled) return;
        if (Supply.Status is { PiConnected: true, ArduinoResponding: true }) Supply.ArmConnection.Received();
        long replies = PalletArm.ValidReplies;
        if (replies != _lastLoadingReplies) LoadingArmConnection.Received();
        _lastLoadingReplies = replies;
        foreach (var display in DeviceDisplays()) display.Check();
    }

    private void OnDisplayChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!DeviceCommunicationEnabled) return;
        foreach (var camera in Models.InspectionLine.Cameras)
        {
            var state = CameraVideoStatus(camera.Index);
            bool lost = state == "연결 끊김";
            if (_announcedCameraLoss[camera.Index] == lost || (!lost && state != "연결 정상")) continue;
            _announcedCameraLoss[camera.Index] = lost;
            RecordConnection(camera, !lost);
        }
        if (ReferenceEquals(sender, Supply.CameraConnection) || ReferenceEquals(sender, Cam2.Connection) ||
            ReferenceEquals(sender, Cam2.Height.Connection) || ReferenceEquals(sender, LoadingCameraFeed.Connection))
            CameraConnectionDisplayChanged?.Invoke();
        Changed();
    }
}
