namespace VisionCell.Wpf.Assistant;

internal sealed class AssistantAgvHistory
{
    internal const int Capacity = 1024;
    private static readonly TimeSpan Retention = TimeSpan.FromHours(26);
    private readonly LinkedList<(long Revision, AssistantRecord Record)> entries = new();
    private readonly HashSet<string> ids = new(StringComparer.Ordinal);

    internal long Revision { get; private set; }
    internal bool HasResponse { get; private set; }

    internal void Append(Agv2Snapshot snapshot, DateTimeOffset received)
    {
        HasResponse = true;
        foreach (var item in snapshot.Events)
        {
            if (item.Kind is not ("fault" or "stopped" or "completed" or "moving" or "marker_stop") ||
                !ids.Add(item.EventId)) continue;
            entries.AddLast((++Revision, new(AssistantDevice.Agv2, item.Kind, item.Kind, RecordSource.PcState,
                item.OccurredAt, item.EventId, AssistantParsing.WorkId(item.JobId), received)));
        }
        Trim(received);
    }

    internal AssistantRecord[] Read(DateTimeOffset now, long afterRevision)
    {
        Trim(now);
        var result = new List<AssistantRecord>();
        for (var entry = entries.Last; entry is not null && entry.Value.Revision > afterRevision; entry = entry.Previous)
            result.Add(entry.Value.Record);
        result.Reverse();
        return result.ToArray();
    }

    private void Trim(DateTimeOffset now)
    {
        while (entries.First is { } first &&
            (entries.Count > Capacity || first.Value.Record.ReceivedAt < now - Retention))
        {
            ids.Remove(first.Value.Record.Key);
            entries.RemoveFirst();
        }
    }

    internal void Clear()
    {
        HasResponse = false;
        entries.Clear();
        ids.Clear();
    }
}
