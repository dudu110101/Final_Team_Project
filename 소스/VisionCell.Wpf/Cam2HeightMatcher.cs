using System.Text.Json.Serialization;

namespace VisionCell.Wpf;

internal sealed record Cam2AppearancePass(
    [property: JsonPropertyName("product_id")] string ProductId,
    [property: JsonPropertyName("started_mono")] double StartedAt,
    [property: JsonPropertyName("ended_mono")] double EndedAt);

internal sealed record Cam2HeightReading(double StartedAt, double EndedAt, decimal? Millimeters, string Label)
{
    internal string EventId { get; init; } = "C2S-" + Guid.NewGuid().ToString("N");
    internal DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.UtcNow;
}

internal sealed class Cam2HeightMatcher
{
    private readonly Queue<Cam2HeightReading> _readings = new();
    private readonly Dictionary<Cam2AppearancePass, (Cam2HeightReading? Reading, string? Note)> _matches = new();
    private readonly Dictionary<(string Product, DateTimeOffset At), Cam2AppearancePass> _assigned = new();
    private double? _coveredFrom;
    private double _observedThrough;
    private double? _activeSince;

    internal void Observe(Cam2HeightReading reading)
    {
        _readings.Enqueue(reading);
        if (_readings.Count > 256)
        {
            var expired = _readings.Dequeue();
            if (_coveredFrom is { } coveredFrom)
                _coveredFrom = Math.Max(coveredFrom, expired.EndedAt);
        }
    }

    internal void Advance(double observedAt, double? activeSince)
    {
        _coveredFrom ??= observedAt;
        _observedThrough = observedAt;
        _activeSince = activeSince;
    }

    internal void ResetCoverage()
    {
        _coveredFrom = null;
        _readings.Clear();
    }

    internal Cam2Inspection[] Merge(Cam2Inspection[] inspections, Cam2AppearancePass[] passes)
    {
        // A product can contain at most one complete height pass. Keep the decision once both
        // camera streams have passed that interval, including when the match is ambiguous.
        foreach (var pass in passes)
        {
            if (_matches.ContainsKey(pass) || _coveredFrom is not { } coveredFrom ||
                _observedThrough < pass.EndedAt ||
                (_activeSince is { } activeSince && activeSince <= pass.EndedAt))
                continue;

            if (coveredFrom > pass.StartedAt)
            {
                _matches[pass] = (null, "높이 결과 연결 불가");
                continue;
            }
            var candidates = _readings.Where(reading => Overlaps(reading, pass)).Take(2).ToArray();
            _matches[pass] = candidates.Length switch
            {
                0 => (null, "측정 결과 없음"),
                2 => (null, "높이 결과 중복"),
                _ when pass.StartedAt > candidates[0].StartedAt || candidates[0].EndedAt > pass.EndedAt ||
                    passes.Any(other => other != pass && Overlaps(candidates[0], other))
                    => (null, "높이 결과 연결 불가"),
                _ => (candidates[0], null)
            };
        }

        var visible = inspections.Select(r => (r.ProductId, r.CapturedAt)).ToHashSet();
        var available = passes.ToHashSet();
        foreach (var key in _assigned.Keys.Where(k => !visible.Contains(k) && !available.Contains(_assigned[k])).ToArray())
            _assigned.Remove(key);
        var claimed = _assigned.Values.ToHashSet();
        foreach (var pass in _matches.Keys.Where(p => !available.Contains(p) && !claimed.Contains(p)).ToArray())
            _matches.Remove(pass);

        // The upper camera sends the occurrence time on the result, and the time interval
        // on a separate pass. Bind only an unambiguous pair and retain it across polls.
        var unboundRows = inspections.Where(r => !_assigned.ContainsKey((r.ProductId, r.CapturedAt)))
            .ToLookup(r => r.ProductId);
        var unboundPasses = available.Where(p => !claimed.Contains(p)).ToLookup(p => p.ProductId);
        foreach (var group in unboundRows)
        {
            if (group.Count() != 1 || unboundPasses[group.Key].Count() != 1) continue;
            var row = group.First();
            _assigned[(row.ProductId, row.CapturedAt)] = unboundPasses[group.Key].First();
        }

        return inspections.Select(result =>
        {
            bool assigned = _assigned.TryGetValue((result.ProductId, result.CapturedAt), out var pass);
            if (!assigned || !_matches.TryGetValue(pass!, out var match))
                return result with
                {
                    HeightNote = _coveredFrom is null ? "측면 카메라 대기" : "측정 중",
                    HeightSettled = _coveredFrom is null && assigned
                };
            return result with { AppearancePass = pass, HeightSettled = true, HeightEventId = match.Reading?.EventId,
                HeightCapturedAt = match.Reading?.CapturedAt,
                HeightStartedMono = match.Reading?.StartedAt, HeightEndedMono = match.Reading?.EndedAt,
                HeightStatus = match.Reading?.Label, HeightMm = match.Reading?.Millimeters,
                HeightNote = match.Reading?.Label == "?" ? "측정값 확인 불가" : match.Note };
        }).ToArray();
    }

    private static bool Overlaps(Cam2HeightReading reading, Cam2AppearancePass pass) =>
        reading.StartedAt < pass.EndedAt && pass.StartedAt < reading.EndedAt;
}
