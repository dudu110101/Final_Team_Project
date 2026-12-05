namespace VisionCell.Wpf;

// Camera snapshots repeat the latest 80 products. Keep one top record and one
// settled decision per occurrence, plus independent raw side readings even if unmatched.
internal sealed class Cam2InspectionJournal(Func<Cam2WorkEvent, bool> store)
{
    private readonly HashSet<(string, DateTimeOffset)> _tops = new();
    private readonly HashSet<(string, DateTimeOffset)> _finals = new();
    private Dictionary<(string, DateTimeOffset), Cam2Inspection> _visible = new();
    private readonly Dictionary<string, Cam2WorkEvent> _retry = new();

    internal void Side(Cam2HeightReading reading) => Capture(Cam2WorkEvent.Side(reading));

    internal void Observe(IReadOnlyList<Cam2Inspection> rows)
    {
        foreach (var unsaved in _retry.Values.ToArray())
            if (store(unsaved)) _retry.Remove(unsaved.EventId);

        var current = new Dictionary<(string, DateTimeOffset), Cam2Inspection>();
        foreach (var row in rows.Reverse())
        {
            if (string.IsNullOrWhiteSpace(row.ProductId) || row.CapturedAt == default ||
                row.Status is not ("PASS" or "DEFECT")) continue;
            var occurrence = (row.ProductId, row.CapturedAt);
            current[occurrence] = row;
            if (_tops.Add(occurrence)) Capture(Cam2WorkEvent.Top(row));
            if (row.HeightSettled) Complete(row);
        }

        // A product can leave the history, or the operator can stop the session before
        // the side verdict arrives. Preserve the actual final state without guessing a height.
        foreach (var (occurrence, row) in _visible)
        {
            if (current.ContainsKey(occurrence)) continue;
            Complete(row with { HeightNote = row.HeightSettled ? row.HeightNote : "높이 결과 연결 불가" });
            _tops.Remove(occurrence);
            _finals.Remove(occurrence);
        }
        _visible = current;
    }

    private void Complete(Cam2Inspection row)
    {
        if (_finals.Add((row.ProductId, row.CapturedAt))) Capture(Cam2WorkEvent.Final(row));
    }

    private void Capture(Cam2WorkEvent item)
    {
        if (!store(item)) _retry[item.EventId] = item;
    }
}
