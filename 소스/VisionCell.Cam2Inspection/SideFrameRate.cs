namespace VisionCell.Cam2Inspection;

internal sealed record SideFrameRateEvent(int? RequestedFps, string Outcome, double? MeasuredFps = null, string? Detail = null);

internal sealed class SideFrameRateModeException(string message, Exception inner) : IOException(message, inner);

internal static class SideFrameRate
{
    internal const int Target = 30;
    private const double MinimumMeasuredFps = 25;

    internal static (T Camera, bool HighRate) Open<T>(bool tryHighRate, Func<bool, T> open, Func<T, double> probe,
        Action<SideFrameRateEvent> log) where T : class, IDisposable
    {
        if (tryHighRate)
        {
            T? candidate = null;
            try
            {
                candidate = open(true);
                double rate = probe(candidate);
                if (rate >= MinimumMeasuredFps)
                {
                    log(new(Target, "selected", rate, "order=legacy"));
                    T selected = candidate;
                    candidate = null;
                    return (selected, true);
                }
                log(new(Target, "below_target", rate));
            }
            catch (SideFrameRateModeException error)
            {
                log(new(Target, "unavailable", Detail: error.Message));
            }
            finally
            {
                candidate?.Dispose();
            }
        }

        T baseline = open(false);
        log(new(null, tryHighRate ? "default_fallback" : "default_selected"));
        return (baseline, false);
    }
}
