namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    internal Agv1EventOutbox Agv1Events { get; } = new();
    private Agv1EventRecorder _agv1EventRecorder = null!;
    private CentralServerClient? _agv1DeliveryClient;
    private string? _agv1DeliveryIssue;

    public string Agv1RecordNotice => _agv1DeliveryIssue ?? Agv1Events.Status;

    private void InitializeAgv1Delivery()
    {
        _agv1EventRecorder = new(Agv1Events.Capture);
        Agv1Events.StatusChanged += NotifyAgv1RecordNotice;
    }

    private void NotifyAgv1RecordNotice()
    {
        if (_timer.Dispatcher.CheckAccess()) Changed(nameof(Agv1RecordNotice));
        else _ = _timer.Dispatcher.InvokeAsync(() => Changed(nameof(Agv1RecordNotice)));
    }

    internal void SetAgv1DeliveryIssue(string? message)
    {
        if (_agv1DeliveryIssue == message) return;
        _agv1DeliveryIssue = message;
        NotifyAgv1RecordNotice();
    }

    internal async Task SyncAgv1DeliveryAsync(CentralServerClient client, ServerDevice[] devices, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_closing) return;
        var deviceId = _agv1DeviceId;
        if (!ServerDevice.IsRegistered(devices, deviceId, "AGV"))
        {
            await DetachAgv1DeliveryAsync(client);
            SetAgv1DeliveryIssue($"{deviceId} (AGV) 장비 등록 필요 · 운행 이력은 PC에 보관");
            return;
        }

        if (!ReferenceEquals(_agv1DeliveryClient, client) || Agv1Events.DeviceId != deviceId)
        {
            await Agv1Events.AttachAsync(client, deviceId);
            _agv1DeliveryClient = client;
        }
        SetAgv1DeliveryIssue(null);
    }

    internal async Task DetachAgv1DeliveryAsync(CentralServerClient client)
    {
        if (!ReferenceEquals(_agv1DeliveryClient, client)) return;
        await Agv1Events.DetachAsync(client);
        _agv1DeliveryClient = null;
        SetAgv1DeliveryIssue(null);
    }
}
