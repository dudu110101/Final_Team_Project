using System.Text.Json;
using VisionCell.Wpf.Assistant;

namespace VisionCell.Wpf;

// The same authenticated V5 client as the server monitor. This reader has no write routes.
internal sealed partial class CentralServerClient
{
    private readonly SemaphoreSlim assistantEventsGate = new(1);
    private readonly List<(ProcessEvent Event, DateTimeOffset? RetainUntil)> assistantEvents = [];
    private long assistantCursor;

    internal Task<ServerError[]> ReadAssistantErrorsAsync(CancellationToken token) =>
        GetAsync<ServerError[]>("errors?limit=200", token);

    // A monitor only holds its last 200 rows. Walk V5's existing cursor to the end so daily counts and
    // pallet changes aren't silently truncated. The cursor belongs to this login/client instance.
    internal async Task<ProcessEvent[]> ReadAssistantEventsAsync(DateTimeOffset since, CancellationToken token)
    {
        const int pageSize = 200;
        await assistantEventsGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            assistantEvents.RemoveAll(row => row.RetainUntil < since);
            while (true)
            {
                var page = await GetAsync<EventPage>($"pc-events?after={assistantCursor}&limit={pageSize}", token).ConfigureAwait(false);
                if (page.Items is null || page.Items.Any(row => row is null || row.Sequence <= assistantCursor) ||
                    page.Items.Length > 0 && (page.NextCursor != page.Items.Max(row => row.Sequence) ||
                    page.Items.Select(row => row.Sequence).Distinct().Count() != page.Items.Length))
                    throw new InvalidDataException("공정 기록의 연속 조회 위치를 확인할 수 없습니다.");
                if (page.Items.Length > 0)
                {
                    foreach (var row in page.Items.Where(r => r.Source == "LIVE"))
                    {
                        var retainUntil = LastEventTime(row);
                        if (retainUntil is null || retainUntil >= since) assistantEvents.Add((row, retainUntil));
                    }
                    assistantCursor = page.NextCursor;
                }
                if (page.Items.Length < pageSize) return assistantEvents.Select(row => row.Event).ToArray();
            }
        }
        finally { assistantEventsGate.Release(); }
    }

    // The server's receipt and the workstation's occurrence time can be on opposite sides of midnight.
    // Retain by either timestamp, then let the daily report select by occurrence alone.
    private static DateTimeOffset? LastEventTime(ProcessEvent row)
    {
        var latest = AssistantParsing.Time(row.ReceivedAt);
        Include(AssistantParsing.Time(row.OccurredAt));
        if (row.Detail.ValueKind == JsonValueKind.Object && row.Detail.TryGetProperty("ended_at", out var end) &&
            end.ValueKind == JsonValueKind.String) Include(AssistantParsing.Time(end.GetString()));
        if (row.Message?.TrimStart().StartsWith('{') == true)
        {
            try
            {
                using var document = JsonDocument.Parse(row.Message);
                if (document.RootElement.TryGetProperty("occurredAt", out var at) && at.ValueKind == JsonValueKind.String)
                    Include(AssistantParsing.Time(at.GetString()));
            }
            catch (JsonException) { } // Preserve the receipt for diagnostics of malformed event records.
        }
        return latest;

        void Include(DateTimeOffset? time)
        {
            if (time is not null && (latest is null || latest < time)) latest = time;
        }
    }
}
