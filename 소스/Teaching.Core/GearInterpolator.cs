using System.Numerics;

namespace Teaching.Core;

public sealed record InterpolatedGearPlan(GearPoint Point, IReadOnlyList<GearLocation> References,
    IReadOnlyList<TaughtPose> Pickup, IReadOnlyList<TaughtPose> Transit, IReadOnlyList<TaughtPose> Dropoff, bool IsExact);

public static class GearInterpolator
{
    private readonly record struct Pixel(long X, long Y);
    private readonly record struct Edge(int A, int B);
    private readonly record struct Triangle(int A, int B, int C);
    private readonly record struct WeightedVertex(int Index, long Weight);
    private sealed record GearRoute(IReadOnlyList<TaughtPose> Pickup, IReadOnlyList<TaughtPose> Transit,
        IReadOnlyList<TaughtPose> Dropoff);

    public static InterpolatedGearPlan Plan(TeachingProject project, CameraProfile profile, GearPoint detection)
    {
        if (!profile.IsValid || !IsValidPixel(detection))
            throw Input("현재 카메라 프로필과 영상의 중심 좌표를 확인하세요.");

        var locations = project.Locations.Where(location => location.CameraProfile == profile
            && location.Point.Width == detection.Width && location.Point.Height == detection.Height)
            .OrderBy(location => location.Point.X).ThenBy(location => location.Point.Y).ToArray();
        for (var index = 0; index < locations.Length; index++)
        {
            if (!IsValidPixel(locations[index].Point))
                throw Input($"‘{locations[index].Name}’의 저장 좌표가 현재 영상 범위를 벗어났습니다.");
            if (index > 0 && locations[index].Point == locations[index - 1].Point)
                throw Input($"‘{locations[index - 1].Name}’과(와) ‘{locations[index].Name}’의 저장 좌표가 중복됩니다.");
        }

        var exact = Array.Find(locations, location => location.Point == detection);
        if (exact is not null)
        {
            var route = SavedRoute(project, exact);
            return new(detection, [exact], route.Pickup.Select(CopyPose).ToArray(),
                route.Transit.Select(CopyPose).ToArray(), route.Dropoff.Select(CopyPose).ToArray(), IsExact: true);
        }

        // A new draft can be edited without becoming a reference for neighboring coordinates.
        locations = locations.Where(location => location.Draft.Count == 0 || location.Pickup.Count > 0).ToArray();
        if (locations.Length < 3)
            throw Input("보간하려면 같은 카메라 프로필과 해상도로 저장한 기어 위치가 3개 이상 필요합니다.");
        var pixels = locations.Select(location => new Pixel(location.Point.X, location.Point.Y)).ToArray();
        if (pixels.Skip(2).All(pixel => Orientation(pixels[0], pixels[1], pixel) == 0))
            throw Input("저장한 기어 좌표가 한 직선에 있습니다. 삼각형을 이루는 위치를 저장하세요.");

        var vertices = FindTriangle(pixels, new(detection.X, detection.Y));
        var references = vertices.Select(vertex => locations[vertex.Index]).ToArray();
        try
        {
            var routes = references.Select(reference => IncludeLift(SavedRoute(project, reference))).ToArray();
            var weights = vertices.Select(vertex => vertex.Weight).ToArray();
            var pickup = MergeSteps(routes.Select(route => route.Pickup).ToArray(), "집기", weights);

            // A complete shared route that starts after lifting is explicitly taught in the shared lists.
            if (project.Transit.Count > 0 && project.Dropoff.Count > 0 && !IsLift(project.Transit[0].Name))
            {
                ValidatePoses(project.Transit, transit: true);
                ValidatePoses(project.Dropoff, transit: false);
                return new(detection, references, pickup, project.Transit.Select(CopyPose).ToArray(),
                    project.Dropoff.Select(CopyPose).ToArray(), IsExact: false);
            }
            if (routes.Any(route => route.Transit.Count == 0))
                throw Input("들어 올린 다음에 사용할 중간 경유 자세를 기록하세요.");
            var liftedPulses = routes.All(HoldsLiftDuringTurn) ? pickup[^1].PositionUs : null;
            var moveM5AfterLift = liftedPulses is not null
                && routes.Any(route => route.Pickup[^1].PositionUs[4] != route.Transit[0].PositionUs[4]);
            var transit = MergeSteps(routes.Select(route => route.Transit).ToArray(), "경유", transit: true,
                holdAfterLift: liftedPulses, moveM5AfterLift: moveM5AfterLift);
            var dropoff = MergeSteps(routes.Select(route => route.Dropoff).ToArray(), "내려놓기");
            return new(detection, references, pickup, transit, dropoff, IsExact: false);
        }
        catch (TeachingException ex)
        {
            var names = string.Join(" · ", references.Select(reference => reference.Name));
            throw new TeachingException(ex.Code, $"{ex.Message} 기준 위치 · {names}", ex);
        }
    }

    private static bool IsValidPixel(GearPoint point) => point is { Width: > 0 and <= 8192, Height: > 0 and <= 8192 }
        && point.X >= 0 && point.X < point.Width && point.Y >= 0 && point.Y < point.Height;

    private static GearRoute SavedRoute(TeachingProject project, GearLocation location)
    {
        var transit = project.TransitFor(location);
        var dropoff = project.DropoffFor(location);
        if (location.Draft.Count > 0 || location.Pickup.Count == 0 || transit.Count == 0 || dropoff.Count == 0)
            throw Input($"‘{location.Name}’의 집기, 경유, 내려놓기 순서를 저장하세요.");
        ValidatePoses(location.Pickup, transit: false);
        ValidatePoses(transit, transit: true);
        ValidatePoses(dropoff, transit: false);
        return new(location.Pickup, transit, dropoff);
    }

    private static void ValidatePoses(IReadOnlyList<TaughtPose> poses, bool transit)
    {
        foreach (var pose in poses)
        {
            if (pose.PositionUs is not { Length: 6 } || pose.PositionUs.Any(us =>
                us is < MotionSettings.MinPulseUs or > MotionSettings.MaxPulseUs)
                || pose.MoveMs is < 100 or > 60000 || pose.WaitMs is < 0 or > 60000)
                throw Input($"‘{pose.Name}’의 저장 펄스와 이동·대기 시간을 확인하세요.");
            MotorGroup.ValidateOrder(pose.MotorGroups, pose.Name, transit);
        }
    }

    private static GearRoute IncludeLift(GearRoute route)
    {
        var lift = route.Transit[0];
        if (IsLift(lift.Name))
        {
            // When taught as transit, the lift already holds the preceding pickup's M6 command.
            lift = CopyPose(lift);
            lift.PositionUs[5] = route.Pickup[^1].PositionUs[5];
            return new([.. route.Pickup, lift], route.Transit.Skip(1).ToArray(), route.Dropoff);
        }
        if (route.Pickup.Count > 1 && IsLift(route.Pickup[^1].Name)
            && route.Pickup[^1].PositionUs[5] != route.Pickup[^2].PositionUs[5])
            throw Input("‘들어 올리기’의 M6 저장 펄스가 직전 집기 자세와 다릅니다. 들어 올리는 동안의 닫힘 값을 확인하세요.");
        return route;
    }

    private static bool IsLift(string name) => new string(name.Where(ch => !char.IsWhiteSpace(ch)).ToArray()) == "들어올리기";

    private static bool HoldsLiftDuringTurn(GearRoute route)
    {
        var lift = route.Pickup[^1];
        var turn = route.Transit[0];
        return IsLift(lift.Name) && string.Concat(turn.Name.Where(c => !char.IsWhiteSpace(c))) == "중간위치"
            && lift.PositionUs.AsSpan(1, 3).SequenceEqual(turn.PositionUs.AsSpan(1, 3))
            && lift.PositionUs[5] == turn.PositionUs[5]
            && (lift.PositionUs[4] == turn.PositionUs[4] || turn.MotorGroups.Count == 0
                || turn.MotorGroups.Any(group => group.Motors.Contains(1) && group.Motors.Contains(5)));
    }

    private static bool SamePickupName(string first, string second) => first.Trim() == second.Trim()
        || (IsLift(first) && IsLift(second));

    private static TaughtPose[] MergeSteps(IReadOnlyList<TaughtPose>[] sequences, string section,
        long[]? weights = null, bool transit = false, int[]? holdAfterLift = null, bool moveM5AfterLift = false)
    {
        var first = sequences[0];
        if (sequences.Any(poses => poses.Count != first.Count))
            throw Input($"보간 기준 위치의 {section} 단계 수가 서로 다릅니다.");

        var result = new TaughtPose[first.Count];
        for (var step = 0; step < first.Count; step++)
        {
            var poses = sequences.Select(sequence => sequence[step]).ToArray();
            var target = CopyPose(first[step]);
            var lift = step == 0 ? holdAfterLift : null;
            foreach (var pose in poses.Skip(1))
            {
                if (weights is not null)
                {
                    if (!SamePickupName(pose.Name, target.Name))
                        throw Input($"보간 기준 위치의 {section} {step + 1}단계 이름이 서로 다릅니다.");
                    if (pose.PositionUs[5] != target.PositionUs[5])
                        throw Input($"{section} {step + 1}단계 ‘{target.Name}’의 M6 저장 펄스가 서로 다릅니다.");
                }
                else
                {
                    var motorCount = lift is not null ? 1 : transit ? 5 : 6;
                    if (!pose.PositionUs.AsSpan(0, motorCount).SequenceEqual(target.PositionUs.AsSpan(0, motorCount))
                        || (lift is not null && moveM5AfterLift && pose.PositionUs[4] != target.PositionUs[4]))
                        throw Input($"보간 기준 위치의 {section} {step + 1}단계 목표가 서로 다릅니다. 공통 경로를 확인하세요.");
                }

                if (pose.MotorGroups.Count != target.MotorGroups.Count)
                    throw IncompatibleMotorOrder(section, step);
                for (var index = 0; index < pose.MotorGroups.Count; index++)
                {
                    var group = pose.MotorGroups[index];
                    var merged = target.MotorGroups[index];
                    if (group.Motors.Length != merged.Motors.Length || !group.Motors.All(merged.Motors.Contains))
                        throw IncompatibleMotorOrder(section, step);
                    target.MotorGroups[index] = merged with
                    {
                        MoveMs = Math.Max(merged.MoveMs, group.MoveMs),
                        WaitMs = Math.Max(merged.WaitMs, group.WaitMs),
                    };
                }

                target.MoveMs = Math.Max(target.MoveMs, pose.MoveMs);
                target.WaitMs = Math.Max(target.WaitMs, pose.WaitMs);
            }

            if (weights is not null)
            {
                var area = weights.Sum();
                for (var motor = 0; motor < 5; motor++)
                {
                    var weightedPulse = 0L;
                    for (var index = 0; index < weights.Length; index++)
                        weightedPulse += weights[index] * poses[index].PositionUs[motor];
                    target.PositionUs[motor] = (int)((weightedPulse + area / 2) / area);
                }
            }
            if (lift is not null)
            {
                lift.AsSpan(1, moveM5AfterLift ? 3 : 4).CopyTo(target.PositionUs.AsSpan(1));
                target.PositionUs[5] = lift[5];
            }
            result[step] = target;
        }
        return result;
    }

    private static TeachingException IncompatibleMotorOrder(string section, int step) =>
        Input($"보간 기준 위치의 {section} {step + 1}단계 모터 실행 그룹 또는 순서가 서로 다릅니다.");

    private static TaughtPose CopyPose(TaughtPose source) => new()
    {
        Name = source.Name, PositionUs = (int[])source.PositionUs.Clone(), MoveMs = source.MoveMs, WaitMs = source.WaitMs,
        MotorGroups = source.MotorGroups.Select(group => group with { Motors = (int[])group.Motors.Clone() }).ToList(),
    };

    private static WeightedVertex[] FindTriangle(Pixel[] samples, Pixel detection)
    {
        // A supertriangle with vertices outside every circle through three supported integer pixels
        // keeps even nearly collinear convex hull edges when the supertriangle is removed.
        const long extent = 10_000_000_000_000;
        var count = samples.Length;
        Pixel[] points = [.. samples, new(-extent, -extent), new(extent, -extent), new(0, extent)];
        var triangles = new List<Triangle> { new(count, count + 1, count + 2) };
        var boundary = new HashSet<Edge>();

        // Incremental Delaunay triangulation. Sorted insertion makes co-circular ties deterministic.
        for (var index = 0; index < count; index++)
        {
            boundary.Clear();
            triangles.RemoveAll(triangle =>
            {
                if (!InCircle(triangle, points, index, count))
                    return false;

                ToggleEdge(triangle.A, triangle.B);
                ToggleEdge(triangle.B, triangle.C);
                ToggleEdge(triangle.C, triangle.A);
                return true;
            });

            foreach (var edge in boundary.OrderBy(edge => edge.A).ThenBy(edge => edge.B))
            {
                var orientation = Orientation(points[edge.A], points[edge.B], points[index]);
                if (orientation > 0)
                    triangles.Add(new(edge.A, edge.B, index));
                else if (orientation < 0)
                    triangles.Add(new(edge.B, edge.A, index));
            }
        }

        foreach (var triangle in triangles)
        {
            if (HasSuperVertex(triangle, count))
                continue;
            var a = (long)Orientation(points[triangle.B], points[triangle.C], detection);
            var b = (long)Orientation(points[triangle.C], points[triangle.A], detection);
            var c = (long)Orientation(points[triangle.A], points[triangle.B], detection);
            if (a >= 0 && b >= 0 && c >= 0)
            {
                WeightedVertex[] vertices = [new(triangle.A, a), new(triangle.B, b), new(triangle.C, c)];
                return vertices.OrderBy(vertex => vertex.Index).ToArray();
            }
        }
        throw Input("감지한 기어가 저장 위치의 보간 범위 밖에 있습니다.");

        void ToggleEdge(int first, int second)
        {
            var edge = new Edge(Math.Min(first, second), Math.Max(first, second));
            if (!boundary.Add(edge))
                boundary.Remove(edge);
        }
    }

    private static bool HasSuperVertex(Triangle triangle, int count) =>
        triangle.A >= count || triangle.B >= count || triangle.C >= count;

    private static Int128 Orientation(Pixel a, Pixel b, Pixel c) =>
        (Int128)(b.X - a.X) * (c.Y - a.Y) - (Int128)(b.Y - a.Y) * (c.X - a.X);

    private static bool InCircle(Triangle triangle, Pixel[] points, int index, int count)
    {
        var p = points[index];
        var ax = points[triangle.A].X - p.X;
        var ay = points[triangle.A].Y - p.Y;
        var bx = points[triangle.B].X - p.X;
        var by = points[triangle.B].Y - p.Y;
        var cx = points[triangle.C].X - p.X;
        var cy = points[triangle.C].Y - p.Y;

        if (HasSuperVertex(triangle, count))
            return InCircleDeterminant<BigInteger>(ax, ay, bx, by, cx, cy) >= 0;
        return InCircleDeterminant(ax, ay, bx, by, cx, cy) >= 0;
    }

    private static T InCircleDeterminant<T>(T ax, T ay, T bx, T by, T cx, T cy) where T : INumber<T> =>
        (ax * ax + ay * ay) * (bx * cy - by * cx)
        - (bx * bx + by * by) * (ax * cy - ay * cx)
        + (cx * cx + cy * cy) * (ax * by - ay * bx);

    private static TeachingException Input(string message) => new("INPUT", message);
}
