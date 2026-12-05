using System.IO;
using System.Net.Http.Json;
using System.Text.Json;

namespace VisionCell.Wpf;

internal sealed record PcWorkItem(string EventId, object Payload);
internal enum PcWorkOutcome { Pending, Stored, Review }

internal sealed partial class CentralServerClient
{
    internal const int MinBatchSize = 1;
    internal const int MaxBatchSize = 100;

    public async Task<PcWorkOutcome[]> SendWorkBatchAsync(IReadOnlyList<PcWorkItem> batch, CancellationToken cancellation)
    {
        if (batch.Count is < 1 or > MaxBatchSize)
            throw new ArgumentOutOfRangeException(nameof(batch), "한 요청에 작업 기록 1~100건을 전송할 수 있습니다.");

        using var response = await _http.PostAsJsonAsync("pc-events/batch",
            new { Events = batch.Select(item => item.Payload) }, Json, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false),
            cancellationToken: cancellation).ConfigureAwait(false);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("서버의 배치 수신 확인 목록을 읽을 수 없습니다.");

        var outcomes = new PcWorkOutcome[batch.Count];
        var seen = new bool[batch.Count];
        foreach (var row in results.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("index", out var index) ||
                index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int i) || i < 0 || i >= batch.Count) continue;
            if (seen[i]) { outcomes[i] = PcWorkOutcome.Pending; continue; }
            seen[i] = true;
            if (!row.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String) continue;
            if (status.GetString() is "stored" or "duplicate")
            {
                if (Matches(row, "event_id", batch[i].EventId)) outcomes[i] = PcWorkOutcome.Stored;
            }
            // V5 error rows identify the submitted record by index. Validation and ID conflicts require review.
            else if (status.GetString() == "error" && (!row.TryGetProperty("event_id", out _) || Matches(row, "event_id", batch[i].EventId))
                && row.TryGetProperty("http_status", out var code) && code.ValueKind == JsonValueKind.Number
                && code.TryGetInt32(out int error) && error is 409 or 422)
                outcomes[i] = PcWorkOutcome.Review;
        }
        return outcomes;
    }
}
