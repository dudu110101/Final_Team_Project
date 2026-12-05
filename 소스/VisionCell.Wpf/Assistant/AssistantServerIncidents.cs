namespace VisionCell.Wpf.Assistant;

internal sealed class AssistantServerIncidents(DateTimeOffset loginAt)
{
    private CentralServerClient? client;
    private long cursor;
    private HashSet<string> errorKeys = new(StringComparer.Ordinal);

    internal (AssistantRecord[] Arrivals, AssistantRecord[] Active) Read(AssistantServerSession? session, string? agv2,
        bool baseline = false)
    {
        if (session is null || !session.HasSnapshot) return ([], []);
        bool firstPage = !ReferenceEquals(client, session.Client);
        if (firstPage)
        {
            client = session.Client;
            cursor = 0;
            errorKeys.Clear();
        }

        var errors = session.Errors.Select(error => AssistantRecords.FromServerError(error, null, agv2))
            .OfType<AssistantRecord>().ToArray();
        var events = session.Events.Where(row => row.Sequence > cursor)
            .Select(row => AssistantRecords.FromServer(row, null, agv2)).OfType<AssistantRecord>();
        var arrivals = baseline ? [] : errors.Where(row => !errorKeys.Contains(row.Identity)).Concat(events)
            .Where(row => row.IsIncident && (!firstPage || row.OccurredAt >= loginAt || row.ReceivedAt >= loginAt)).ToArray();
        cursor = Math.Max(cursor, session.Cursor);
        errorKeys = errors.Select(row => row.Identity).ToHashSet(StringComparer.Ordinal);
        return (arrivals, errors.Where(row => row.Active).ToArray());
    }
}
