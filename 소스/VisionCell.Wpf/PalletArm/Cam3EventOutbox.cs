using System.IO;
using System.Text.Json;

namespace VisionCell.Wpf.PalletArm;

internal sealed record Cam3WorkEvent(string EventId, DateTimeOffset OccurredAt, string? OperationId,
    string EventType, string Phase, string Result, string Message, int? Slot, int Attempt,
    long? DurationMs, string? VerificationMethod, string? Evidence, string? LocalPalletCycleId,
    string[]? Occupancy, string? ProductId = null, string? Cam2FinalEventId = null, string? PlacementPalletId = null,
    bool HasPalletSnapshot = false);
internal sealed record Cam3ServerBinding(string Address, string DeviceId, string? PalletId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? SchemaVersion { get; init; }
}
internal sealed record Cam3Pending(Cam3WorkEvent Event, Cam3ServerBinding? Binding);
internal sealed record Cam3PcEvent(string EventId, string DeviceId, string? ProductId,
    int? QrNumber, string Stage, string Result, string Message, string Source);
internal interface ICam3EventTransport : IPcEventTransport
{
}

internal sealed class Cam3EventOutbox(string? folder = null) : PcEventOutbox<Cam3WorkEvent, ICam3EventTransport>(
    "CAM3Events", folder, (item, binding) => new PcWorkItem(item.EventId, ToPayload(new Cam3Pending(item, binding))))
{
    public string? PalletId => Binding?.PalletId;
    // The stored server binding may outlive the physical pallet. A new process
    // or camera-confirmed exchange needs a fresh operator identification.
    internal sealed record PalletIdentification(string Id);
    internal PalletIdentification? CurrentPallet { get; private set; }
    internal void IdentifyPallet(string? id) => CurrentPallet = string.IsNullOrWhiteSpace(id) ? null : new(id.Trim());
    internal string? PalletFor(string address, string deviceId) =>
        Binding is { } saved && saved.Address == address && saved.DeviceId == deviceId ? saved.PalletId : null;
    public bool Capture(Cam3WorkEvent item) => Store(item.EventId, item with
    {
        HasPalletSnapshot = true,
        PlacementPalletId = item.Cam2FinalEventId is null ? CurrentPallet?.Id : item.PlacementPalletId
    });
    internal IEnumerable<Cam3WorkEvent> ReadStoredPlacements()
    {
        foreach (string directory in new[] { Folder, Path.Combine(Folder, "sent"), Path.Combine(Folder, "review") })
        {
            string[] files;
            try { files = Directory.GetFiles(directory, "*.event.json"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (string path in files)
            {
                Cam3WorkEvent? item;
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    item = JsonSerializer.Deserialize<PendingPcEvent<Cam3WorkEvent>>(stream, Json)?.Event;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { continue; }
                if (item is { EventType: "PLACEMENT_VERIFIED", Result: "SUCCESS", VerificationMethod: "CAMERA",
                        Slot: >= 1 and <= 6, OperationId.Length: > 0, Cam2FinalEventId: { } key } &&
                    key.StartsWith("C2F-", StringComparison.Ordinal))
                    yield return item;
            }
        }
    }
    public Task AttachAsync(ICam3EventTransport transport, string deviceId, string? palletId) =>
        AttachDeviceAsync(transport, deviceId, palletId);

    internal static Cam3PcEvent ToPayload(Cam3Pending pending)
    {
        var item = pending.Event;
        var detail = new
        {
            version = 1, eventType = item.EventType, occurredAt = item.OccurredAt,
            operationId = item.OperationId, equipment = "CAM3_SORTING_ARM",
            palletId = item.HasPalletSnapshot || item.Cam2FinalEventId is not null ? item.PlacementPalletId : pending.Binding!.PalletId,
            cam2FinalEventId = item.Cam2FinalEventId,
            localPalletCycleId = item.LocalPalletCycleId, slot = item.Slot, attempt = item.Attempt,
            durationMs = item.DurationMs, verificationMethod = item.VerificationMethod, evidence = item.Evidence,
            occupancy = item.Occupancy, message = item.Message.Length > 160 ? item.Message[..160] : item.Message
        };
        string message = JsonSerializer.Serialize(detail, Json);
        // Existing server API limits message to 1000 characters.
        if (message.Length > 1000)
        {
            var compact = JsonSerializer.SerializeToNode(detail, Json)!;
            compact["message"] = item.Message.Length > 80 ? item.Message[..80] : item.Message;
            compact["evidence"] = item.Evidence is { Length: > 160 } ? item.Evidence[..160] : item.Evidence;
            message = compact.ToJsonString(Json);
        }
        if (message.Length > 1000) throw new InvalidDataException("공정 기록 메시지가 서버 허용 길이를 초과했습니다.");
        return new(item.EventId, pending.Binding!.DeviceId, item.ProductId, null,
            item.Phase, item.Result, message, "LIVE");
    }
}
