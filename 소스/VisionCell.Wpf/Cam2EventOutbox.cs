using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisionCell.Wpf;

// V5 accepts the 검사 stage for a registered device. The camera's own gear identifier
// is distinct from a server products row. Keep it in the message with the measurements.
internal sealed record Cam2WorkEvent(string EventId, int? QrNumber, string Result, string Message)
{
    private static readonly JsonSerializerOptions MessageJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static Cam2WorkEvent Top(Cam2Inspection row) =>
        new(Id("T", row), RegisteredQr(row), row.Status, JsonSerializer.Serialize(new
        {
            kind = "CAM2_TOP", occurredAt = row.CapturedAt, localProductId = row.ProductId,
            message = $"상단 검사 · 제품 {row.ProductId} · {row.Appearance}",
            appearance = row.Status, row.QrStatus, row.QrNumber, row.TeethCount, row.DiameterMm,
            row.DiameterStatus, row.ContaminationStatus, reason = row.AppearanceFailureReason
        }, MessageJson));

    internal static Cam2WorkEvent Side(Cam2HeightReading reading) =>
        new(reading.EventId, null, reading.Label, JsonSerializer.Serialize(new
        {
            kind = "CAM2_SIDE", occurredAt = reading.CapturedAt,
            message = $"측면 검사 · {reading.Label} · {reading.Millimeters?.ToString("0.00", CultureInfo.InvariantCulture) ?? "—"} mm",
            heightStatus = reading.Label, heightMm = reading.Millimeters,
            startedMono = reading.StartedAt, endedMono = reading.EndedAt
        }, MessageJson));

    internal static Cam2WorkEvent Final(Cam2Inspection row)
    {
        var result = row.Verdict switch { "정상" => "OK", "불량" => "NG", _ => "PENDING" };
        return new(FinalEventId(row), RegisteredQr(row), result, JsonSerializer.Serialize(new
        {
            kind = "CAM2_FINAL", occurredAt = row.HeightCapturedAt is { } at && at > row.CapturedAt ? at : row.CapturedAt,
            capturedAt = row.CapturedAt, localProductId = row.ProductId,
            message = $"최종 검사 · 제품 {row.ProductId} · {row.Verdict} · 외관 {row.Appearance} · 높이 {row.HeightVerdict}",
            finalResult = result, appearance = row.Status, row.QrStatus, row.QrNumber, row.HeightStatus,
            row.HeightMm, row.HeightNote, sideEventId = row.HeightEventId, sideOccurredAt = row.HeightCapturedAt,
            startedMono = row.HeightStartedMono, endedMono = row.HeightEndedMono,
            row.DiameterMm, row.DiameterStatus, row.ContaminationStatus, row.TeethCount,
            appearanceReason = row.AppearanceFailureReason, reason = row.FailureReason
        }, MessageJson));
    }

    private static string Id(string stage, Cam2Inspection row) =>
        $"C2{stage}-{row.ProductId}-{row.CapturedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}";

    internal static string FinalEventId(Cam2Inspection row) => Id("F", row);

    private static int? RegisteredQr(Cam2Inspection row) => row.QrStatus == "REGISTERED" && row.QrNumber is >= 1 and <= 6
        ? row.QrNumber : null;

    internal PcWorkItem ForDevice(string device) => new(EventId, new
    {
        EventId, DeviceId = device, Stage = "검사", Result, Source = "LIVE", Message, QrNumber
    });
}

// CAM2 검사 결과는 서버의 실시간 검사 현황에 바로 보이도록 1건부터 보냅니다.
internal sealed class Cam2EventOutbox(string? folder = null, int minimumBatch = 1) : PcEventOutbox<Cam2WorkEvent, CentralServerClient>(
    "CAM2Events", folder, (item, binding) => item.ForDevice(binding.DeviceId),
    useSavedBinding: binding => binding.SchemaVersion == 5, minimumBatch: minimumBatch)
{
    public bool Capture(Cam2WorkEvent item) => Store(item.EventId, item);

    public Task AttachAsync(CentralServerClient client, string deviceId) =>
        AttachDeviceAsync(client, deviceId, palletId: null, schemaVersion: 5);

    internal List<Cam2WorkEvent> ReadStoredEvents()
    {
        var results = new List<Cam2WorkEvent>();
        foreach (string folder in new[] { Folder, Path.Combine(Folder, "sent"), Path.Combine(Folder, "review") })
        {
            if (!Directory.Exists(folder)) continue;
            try
            {
                foreach (var path in Directory.EnumerateFiles(folder, "*.event.json"))
                {
                    try
                    {
                        if (JsonSerializer.Deserialize<PendingPcEvent<Cam2WorkEvent>>(File.ReadAllBytes(path), Json)?.Event is { } item &&
                            !string.IsNullOrEmpty(item.EventId))
                            results.Add(item);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return results;
    }
}
