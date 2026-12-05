using VisionCell.Wpf.PalletArm;

namespace VisionCell.Wpf;

internal sealed record Cam1WorkEvent(string EventId, string Stage, string Result, string Message);

internal sealed class Cam1EventOutbox(string? folder = null) : PcEventOutbox<Cam1WorkEvent, CentralServerClient>(
    "CAM1Events", folder, (item, binding) => CentralServerClient.Cam1WorkItem(item, binding.DeviceId),
    (client, item, binding, token) => client.SendCam1StatusAsync(item, binding.DeviceId, token),
    binding => binding.SchemaVersion == 5 && binding.DeviceId == SupplyDeviceId)
{
    internal const string SupplyDeviceId = "CAM1-SUPPLY";

    public bool Capture(string eventId, string stage, string result, string message, bool latestState = false) =>
        Store(eventId, new Cam1WorkEvent(eventId, stage, result, message), latestState);

    public async Task AttachAsync(CentralServerClient client, string deviceId, ServerHealth? health = null)
    {
        if (deviceId != SupplyDeviceId) throw new InvalidOperationException("서버에 등록된 CAM1-SUPPLY 장비 ID를 확인하세요.");
        health ??= await client.ReadHealthAsync(CancellationToken.None).ConfigureAwait(false);
        if (!health.IsConnected || health.SchemaVersion != 5)
            throw new InvalidOperationException("CAM 1 기록에는 V5 서버가 필요합니다. 서버 주소와 포트를 확인하세요.");
        await AttachDeviceAsync(client, deviceId, null, schemaVersion: 5).ConfigureAwait(false);
    }
}
