using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin.Services;

public sealed class InspectionPerformanceMonitor
{
    private readonly List<PerformanceSample> _history = [];
    public long CompletedCount { get; private set; }
    public long FailedCount { get; private set; }
    public long CancelledCount { get; private set; }
    public IReadOnlyList<PerformanceSample> History => _history.AsEnumerable().Reverse().ToArray();
    public string FailureRate => CompletedCount + FailedCount == 0 ? "N/A"
        : $"{100.0 * FailedCount / (CompletedCount + FailedCount):F2}%";
    public void Record(InspectionResult result)
    {
        if (result.PredictedJudgement == VisionJudgement.INVALID) FailedCount++; else CompletedCount++;
        double cpu = Math.Clamp(result.Camera.Width * (double)result.Camera.Height / (640 * 480) * 7
            + result.Camera.Fps * 0.6 + result.InspectionMs / 100, 0, 100);
        _history.Add(new(result.CommandId, result.FinishedAt, result.FrameMs, result.InspectionMs,
            result.TotalMs, cpu, result.PredictedJudgement, result.ErrorCode));
        if (_history.Count > 200) _history.RemoveAt(0);
    }
    public void RecordCancellation() => CancelledCount++;
}
