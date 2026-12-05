namespace Teaching.Core;

public sealed record JointLimit(int MinUs, int MaxUs, int InitialUs, int MaxUsPerSecond);

public sealed record MotionSettings(JointLimit[] Limits, int StepMs = 300, int InitMs = 1200)
{
    public const int MinPulseUs = 544;
    public const int MaxPulseUs = 2400;
    public const int MaxSpeedUsPerSecond = 1000;
    public static MotionSettings Default => new(Enumerable.Repeat(
        new JointLimit(1000, 2000, LegacyMotion.PulseFromTenths(900), 200), 6).ToArray());

    internal MotionSettings CheckedCopy()
    {
        if (StepMs is < 100 or > 60000 || InitMs is < 100 or > 60000)
            throw new TeachingException("INVALID", "단계 조절 및 초기 자세 이동 시간은 100~60000ms로 설정하세요.");
        if (Limits is not { Length: 6 })
            throw new TeachingException("INVALID", "여섯 모터의 펄스 제한을 설정하세요.");
        for (var axis = 0; axis < Limits.Length; axis++)
        {
            var limit = Limits[axis];
            if (limit is null || limit.MinUs < MinPulseUs || limit.MaxUs > MaxPulseUs
                || limit.MinUs > limit.InitialUs || limit.InitialUs > limit.MaxUs)
                throw new TeachingException("INVALID", $"M{axis + 1}의 최소·초기·최대 펄스를 544~2400µs 안에서 확인하세요.");
            if (limit.MaxUsPerSecond is < 1 or > MaxSpeedUsPerSecond)
                throw new TeachingException("INVALID", $"M{axis + 1}의 최대 속도는 1~1000µs/초로 설정하세요.");
        }
        return this with { Limits = [.. Limits] };
    }

    internal void CheckTarget(int[] targetUs)
    {
        for (var axis = 0; axis < 6; axis++)
        {
            var limit = Limits[axis];
            if (targetUs[axis] < limit.MinUs || targetUs[axis] > limit.MaxUs)
                throw new TeachingException("LIMIT", $"M{axis + 1} 목표 펄스가 {limit.MinUs}~{limit.MaxUs}µs 한계를 벗어납니다.");
        }
    }
}

public enum MotorMode { Offline, Connecting, Off, Idle, Moving, Jogging, Halted, Waiting, Stopping, Fault }

public sealed record MotorSnapshot(MotorMode Mode, int[]? PositionUs, bool Fresh, bool CanInitialize,
    bool CanMove, bool CanRecord, bool CanStop, string Message, bool CanJog = false, bool CanRecover = false);
