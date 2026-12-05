namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    internal const string Cam2DeviceId = "CAM2-INSPECTION";
    internal const string Cam2DeviceType = "INSPECTION_CAMERA";
    internal Cam2EventOutbox Cam2Events { get; } = new();
    internal Cam2PhotoUploader Cam2Photos { get; } = new();
    internal Archive.ArchiveService? ProductArchive { get; set; }
    public Cam2InspectionStatistics Cam2Statistics { get; } = new();
    private bool _cam2StatisticsLoaded;
    private CentralServerClient? _cam2DeliveryClient;
    private string? _cam2BindingNotice;
    internal string Cam2DeliveryStatus => _cam2BindingNotice ?? Cam2Events.Status;

    private async Task LoadCam2StatisticsAsync()
    {
        if (_cam2StatisticsLoaded) return;
        _cam2StatisticsLoaded = true;
        var saved = await Task.Run(() =>
        {
            var events = Cam2Events.ReadStoredEvents();
            ProductArchive?.Restore(events);
            if (ProductArchive is { } archive)
                foreach (var placed in Cam3Events.ReadStoredPlacements())
                    if (placed.Cam2FinalEventId is { } key && placed.Slot is int slot)
                        archive.RecordPlacement(key, placed.PlacementPalletId, slot);
            return events;
        });
        Cam2Statistics.Restore(saved);
    }

    private void InitializeCam2Delivery()
    {
        Cam2.ReserveDisplaySequences = rows => ProductArchive?.ReserveDisplaySequences(rows) ?? new Dictionary<string, long>();
        Cam2.Journal = new Cam2InspectionJournal(item =>
        {
            ProductArchive?.Capture(item);
            Cam2Statistics.Record(item);
            Cam2Photos.Observe(item);      // 이 검사 기록의 사진도 서버로 보냅니다.
            return Cam2Events.Capture(item);
        });
    }

    internal static ServerDevice? ResolveCam2Device(IReadOnlyList<ServerDevice> devices)
    {
        static bool IsInspection(ServerDevice device) =>
            string.Equals(device.DeviceType, Cam2DeviceType, StringComparison.OrdinalIgnoreCase);
        var canonical = devices.Where(device => device.DeviceId == Cam2DeviceId).Take(2).ToArray();
        if (canonical.Length > 0) return canonical.Length == 1 && IsInspection(canonical[0]) ? canonical[0] : null;
        var candidates = devices.Where(IsInspection).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    internal async Task SyncCam2DeliveryAsync(CentralServerClient client, ServerDevice[] devices, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var device = ResolveCam2Device(devices);
        if (device is null)
        {
            await DetachCam2DeliveryAsync(client);
            _cam2BindingNotice = devices.Any(item => item.DeviceId == Cam2DeviceId)
                ? "CAM2-INSPECTION의 서버 장비 유형 또는 중복 등록 확인 필요 · 미전송 기록 PC 보관"
                : "서버에 CAM2-INSPECTION 등록 필요 · 미전송 기록 PC 보관";
            return;
        }
        if (ReferenceEquals(_cam2DeliveryClient, client) && Cam2Events.DeviceId == device.DeviceId) return;
        await Cam2Events.AttachAsync(client, device.DeviceId);
        Cam2Photos.Attach(client, device.DeviceId);
        _cam2DeliveryClient = client;
        _cam2BindingNotice = null;
    }

    internal async Task DetachCam2DeliveryAsync(CentralServerClient client)
    {
        if (!ReferenceEquals(_cam2DeliveryClient, client)) return;
        Cam2Photos.Detach(client);
        await Cam2Events.DetachAsync(client);
        _cam2DeliveryClient = null;
        _cam2BindingNotice = null;
    }
}

public sealed class Cam2InspectionStatistics : System.ComponentModel.INotifyPropertyChanged
{
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal);
    public int Good { get; private set; }
    public int Bad { get; private set; }
    public int Total => Good + Bad;
    public bool HasData => Total > 0;
    public double GaugeRejectPercent => RejectPercent ?? 0;
    public double? RejectPercent => HasData ? 100.0 * Bad / Total : null;
    public double? YieldPercent => HasData ? 100.0 * Good / Total : null;
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    internal void Restore(IEnumerable<Cam2WorkEvent> items)
    {
        int before = Total;
        foreach (var item in items) Count(item);
        if (Total != before) Notify();
    }

    internal void Record(Cam2WorkEvent item)
    {
        if (Count(item)) Notify();
    }

    private bool Count(Cam2WorkEvent item)
    {
        if (!item.EventId.StartsWith("C2F-", StringComparison.Ordinal) ||
            item.Result is not ("OK" or "NG") || !_counted.Add(item.EventId)) return false;
        if (item.Result == "OK") Good++;
        else Bad++;
        return true;
    }

    private void Notify() => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(null));
}
