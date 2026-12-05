namespace Teaching.Core;

public sealed record NearestGear(DetectedCircle Detection, InterpolatedGearPlan Plan);

public static class NearestGearSelector
{
    public static NearestGear? Select(TeachingProject project, CameraProfile profile, GearPoint origin,
        IReadOnlyList<DetectedCircle> detections, int clearancePixels = 10, Func<DetectedCircle, bool>? eligible = null)
        => InPickupOrder(project, profile, origin, detections, clearancePixels, eligible).FirstOrDefault();

    public static IEnumerable<NearestGear> InPickupOrder(TeachingProject project, CameraProfile profile, GearPoint origin,
        IReadOnlyList<DetectedCircle> detections, int clearancePixels = 10, Func<DetectedCircle, bool>? eligible = null)
    {
        if (clearancePixels < 0 || origin.Width <= 0 || origin.Height <= 0 ||
            origin.X < 0 || origin.X >= origin.Width || origin.Y < 0 || origin.Y >= origin.Height)
            throw new TeachingException("INPUT", "영상 안에 로봇팔 기준점을 지정하세요.");
        foreach (var candidate in detections.OrderBy(d => Distance(d.X, d.Y, origin.X, origin.Y))
                     .ThenBy(d => d.Y).ThenBy(d => d.X))
        {
            if (eligible is not null && !eligible(candidate)) continue;
            var gap = clearancePixels;
            if (candidate.Radius <= 0 || candidate.X < 0 || candidate.X >= origin.Width ||
                candidate.Y < 0 || candidate.Y >= origin.Height) continue;
            if (detections.Count(other =>
                Distance(candidate.X, candidate.Y, other.X, other.Y) <=
                (long)(candidate.Radius + other.Radius + gap) * (candidate.Radius + other.Radius + gap)) > 1)
                continue;
            InterpolatedGearPlan plan;
            try
            {
                plan = GearInterpolator.Plan(project, profile, new(candidate.X, candidate.Y, origin.Width, origin.Height));
            }
            catch (TeachingException) { continue; } // Unsupported taught paths are excluded from automatic selection.
            yield return new(candidate, plan);
        }
    }

    public static long Distance(int x1, int y1, int x2, int y2) =>
        ((long)x1 - x2) * ((long)x1 - x2) + ((long)y1 - y2) * ((long)y1 - y2);
}
