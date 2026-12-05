namespace VisionCell.Supply;

public sealed record SupplyReport(Guid Session, int Gear, DateTimeOffset Started, bool Continuous,
    string Outcome = "미완료", DateTimeOffset? Ended = null, string? Detail = null, DateTimeOffset? CylinderStarted = null)
{
    public bool IsSimulation { get; init; }
    public string? ErrorCode { get; init; }
}

internal sealed class SupplyAttempt
{
    private SupplyReport report;
    private readonly Action<SupplyReport> changed;

    private SupplyAttempt(SupplyReport report, Action<SupplyReport> changed)
    {
        this.report = report;
        this.changed = changed;
    }

    internal static SupplyAttempt Begin(Guid session, int gear, bool continuous, bool simulation, Action<SupplyReport> changed)
    {
        var report = new SupplyReport(session, gear, DateTimeOffset.Now, continuous) { IsSimulation = simulation };
        changed(report);
        return new SupplyAttempt(report, changed);
    }

    internal void NoteCylinderStart()
    {
        if (report.Ended.HasValue || report.CylinderStarted.HasValue) return;
        report = report with { CylinderStarted = DateTimeOffset.Now };
        changed(report);
    }

    internal void Finish()
    {
        if (report.Ended.HasValue) return;
        report = report with { Outcome = "투입 감지·왕복 시간 종료", Ended = DateTimeOffset.Now };
        changed(report);
    }

    internal void Interrupt(string reason, string? errorCode = null)
    {
        if (report.Ended.HasValue) return;
        report = report with { Ended = DateTimeOffset.Now, Detail = reason, ErrorCode = errorCode };
        changed(report);
    }
}
