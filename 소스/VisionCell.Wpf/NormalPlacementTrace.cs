using System.Diagnostics;

namespace VisionCell.Wpf;

// All mutations run on the station dispatcher. The serial worker only completes
// a per-command receipt, which is sampled when the D22 pickup starts.
internal sealed class NormalPlacementTrace
{
    private sealed class Passage(Cam2AppearancePass pass)
    {
        internal Cam2AppearancePass Pass { get; } = pass;
        internal string? Key;
        internal string? Verdict;
        internal Task? RejectReceipt;
    }

    private readonly Queue<Passage> _belt = new();
    private int? _generation;
    private long _lastSequence;
    private double _since, _lastExit;
    private bool _liveLine;
    private string? _operation, _picked;
    internal bool Aligned { get; private set; }
    internal static double Now => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

    internal void Reset()
    {
        Aligned = false;
        _belt.Clear();
        _operation = _picked = null;
    }

    internal void LoseCamera()
    {
        Reset();
        _generation = null;
    }

    internal void SetLineRunning(bool live, double now)
    {
        if (!live)
        {
            Reset();
        }
        else if (!_liveLine)
        {
            _since = _lastExit = now;
            Aligned = _generation.HasValue;
        }
        _liveLine = live;
    }

    internal void Observe(int? generation, long count, IReadOnlyList<Cam2AppearancePass> newestFirst,
        IReadOnlyList<Cam2Inspection> inspections)
    {
        if (generation is null) { LoseCamera(); return; }
        long added = count - _lastSequence;
        if (_generation != generation || added < 0 || added > newestFirst.Count) Reset();
        _generation = generation;
        _lastSequence = count;
        if (!Aligned) return;
        for (int i = (int)added - 1; i >= 0; i--)
        {
            var pass = newestFirst[i];
            // CAM2 can deliver a pre-run pass in a delayed status update.
            if (pass.EndedAt <= _since) continue;
            if (!_liveLine || !double.IsFinite(pass.StartedAt) || !double.IsFinite(pass.EndedAt) ||
                pass.StartedAt < _lastExit || pass.EndedAt <= pass.StartedAt ||
                string.IsNullOrWhiteSpace(pass.ProductId) || _belt.Count >= 80)
            {
                Reset();
                return;
            }
            _lastExit = pass.EndedAt;
            _belt.Enqueue(new Passage(pass));
        }

        foreach (var row in inspections)
        {
            if (row.AppearancePass is not { } pass || !row.HeightSettled) continue;
            var entry = _belt.FirstOrDefault(p => p.Pass == pass);
            if (entry is null) continue;
            string key = Cam2WorkEvent.FinalEventId(row);
            if (entry.Key is not null && (entry.Key != key || entry.Verdict != row.Verdict))
            {
                Reset();
                return;
            }
            entry.Key = key;
            entry.Verdict = row.Verdict;
        }
    }

    internal void RecordRejectReceipt(Cam2Inspection row, Task receipt)
    {
        if (row.AppearancePass is { } pass && _belt.FirstOrDefault(p => p.Pass == pass) is { } entry)
            entry.RejectReceipt = receipt;
    }

    internal void BeginPickup(string operation, bool requireServoReceipt)
    {
        if (!Aligned) return;
        // An unacknowledged reject could itself have reached D22. Never skip it.
        while (_belt.TryPeek(out var head) && head.Verdict == "불량" && head.RejectReceipt?.IsCompletedSuccessfully == true)
            _belt.Dequeue();
        if (!_liveLine || _operation is not null || !_belt.TryDequeue(out var next) ||
            next.Key is null || next.Verdict != "정상" || (requireServoReceipt && next.RejectReceipt?.IsCompletedSuccessfully != true))
        {
            Reset();
            return;
        }
        _operation = operation;
        _picked = next.Key;
    }

    internal string? VerifyPlacement(string operation)
    {
        if (_operation != operation) return null;
        string? key = _picked;
        _picked = _operation = null;
        return key;
    }
}
