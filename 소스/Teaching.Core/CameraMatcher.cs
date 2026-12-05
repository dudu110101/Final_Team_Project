namespace Teaching.Core;

public sealed record CameraProfile(string Source, string Setup)
{
    internal bool IsValid => Source is { Length: > 0 and <= 512 } && !Source.Any(char.IsControl)
        && Setup is { Length: > 0 and <= 80 } && !string.IsNullOrWhiteSpace(Setup) && !Setup.Any(char.IsControl);
}

public enum CameraMatchState { NoDetection, MultipleObjects, Incompatible, Unregistered, AmbiguousPositions, Matched }

public sealed record CameraMatchResult(CameraMatchState State, DetectedCircle? Detection = null,
    GearLocation? Location = null, double? ErrorPixels = null);

public static class CameraMatcher
{
    public const int MaximumTolerancePixels = 100;

    public static CameraMatchResult Match(CameraProfile profile, int width, int height, int tolerancePixels,
        IReadOnlyList<DetectedCircle> circles, IReadOnlyList<GearLocation> locations)
    {
        if (tolerancePixels is < 0 or > MaximumTolerancePixels)
            throw new ArgumentOutOfRangeException(nameof(tolerancePixels));
        if (circles.Count == 0)
            return new(CameraMatchState.NoDetection);
        if (circles.Count > 1)
            return new(CameraMatchState.MultipleObjects);

        var detection = circles[0];
        GearLocation? candidate = null;
        var compatible = false;
        double distanceSquared = 0;
        foreach (var location in locations)
        {
            var point = location.Point;
            if (location.CameraProfile != profile || point.Width != width || point.Height != height)
                continue;
            compatible = true;
            var dx = (double)point.X - detection.X;
            var dy = (double)point.Y - detection.Y;
            var squared = dx * dx + dy * dy;
            if (squared > tolerancePixels * tolerancePixels)
                continue;
            if (candidate is not null)
                return new(CameraMatchState.AmbiguousPositions, detection);
            candidate = location;
            distanceSquared = squared;
        }
        if (candidate is not null)
            return new(CameraMatchState.Matched, detection, candidate, Math.Sqrt(distanceSquared));
        return new(!compatible && locations.Count > 0 ? CameraMatchState.Incompatible : CameraMatchState.Unregistered, detection);
    }
}
