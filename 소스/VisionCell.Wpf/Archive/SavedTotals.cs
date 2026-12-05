namespace VisionCell.Wpf.Archive;

internal sealed record SavedTotals(long Total, long Good, long Bad)
{
    public double YieldPercent
    {
        get
        {
            if (Total != 0L)
            {
                return 100.0 * (double)Good / (double)Total;
            }
            return 0.0;
        }
    }

    public double RejectPercent
    {
        get
        {
            if (Total != 0L)
            {
                return 100.0 * (double)Bad / (double)Total;
            }
            return 0.0;
        }
    }
}
