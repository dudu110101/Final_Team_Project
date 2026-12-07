namespace Teaching.Core;

public static class LegacyMotion
{
    // Matches TeachingUno (formerly named TeachingMega) v1's integer rounding before writeMicroseconds().
    public static int PulseFromTenths(int angleTenths)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(angleTenths);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(angleTenths, 1800);
        return 1000 + (angleTenths * 1000 + 900) / 1800;
    }

    public static int SpeedFromDegrees(int degreesPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(degreesPerSecond, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(degreesPerSecond, 60);
        return (degreesPerSecond * 1000 + 90) / 180;
    }
}
