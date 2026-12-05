using System.Text.Json.Serialization;

namespace Teaching.Core;

public sealed record MotorGroup(int[] Motors,
    [property: JsonPropertyName("move_ms")] int MoveMs,
    [property: JsonPropertyName("wait_ms")] int WaitMs)
{
    public static string FormatMotors(IEnumerable<int> motors) =>
        string.Join("·", motors.Order().Select(motor => $"M{motor}"));

    public static void ValidateOrder(IReadOnlyList<MotorGroup> groups, string poseName, bool transit)
    {
        if (groups is null || groups.Count > 6)
            throw Invalid(poseName, "모터 실행 그룹은 최대 6개입니다.");
        var seen = new HashSet<int>();
        foreach (var group in groups)
        {
            if (group?.Motors is not { Length: >= 1 and <= 6 } || group.Motors.Any(motor => motor is < 1 or > 6))
                throw Invalid(poseName, "각 그룹에서 M1~M6 중 모터를 선택하세요.");
            if (group.MoveMs is < 100 or > 60000 || group.WaitMs is < 0 or > 60000)
                throw Invalid(poseName, "그룹의 이동 시간은 100~60000ms, 대기는 0~60000ms입니다.");
            foreach (var motor in group.Motors)
            {
                if (transit && motor == 6)
                    throw Invalid(poseName, "경유에서 M6은 집기 완료값을 유지합니다. M6을 실행 그룹에서 빼세요.");
                if (!seen.Add(motor))
                    throw Invalid(poseName, $"M{motor}이(가) 중복됩니다. 다른 목표로 다시 이동하려면 티칭 자세를 추가하세요.");
            }
        }
    }

    public static void ValidateCoverage(IReadOnlyList<MotorGroup> groups, TaughtPose pose, bool transit, int[] startUs)
    {
        if (groups.Count == 0)
            return;
        var included = groups.SelectMany(group => group.Motors).ToHashSet();
        var missing = Enumerable.Range(1, transit ? 5 : 6).Where(motor =>
            !included.Contains(motor) && pose.PositionUs[motor - 1] != startUs[motor - 1]).ToArray();
        if (missing.Length > 0)
            throw Invalid(pose.Name, $"{FormatMotors(missing)}의 시작 출력과 저장 목표가 다릅니다. 실행 그룹에 포함시키세요.");
    }

    private static TeachingException Invalid(string pose, string message) =>
        new("INPUT", $"‘{pose}’ 모터 실행 순서 · {message}");
}
