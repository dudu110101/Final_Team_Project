namespace VisionCell.Cam2Inspection;

/// <summary>
/// 측면 카메라 시작 규칙.
/// 카메라는 전원이 들어오면 자동 노출로 켜지므로, 저장된 수동값을 넣은 뒤 밝기가
/// 안정될 때까지 첫 프레임을 버리고 나서 검사·화면 표시를 시작합니다.
/// </summary>
internal static class SideCameraStartup
{
    /// <summary>반드시 맞아야 하는 항목(측면 높이 측정에 영향). 나머지(채도·색조)는 실패해도 기록만 남기고 연결합니다.</summary>
    internal static readonly IReadOnlySet<string> Essential =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "exposure", "gain", "white_balance", "contrast", "gamma", "brightness", "sharpness", "backlight_compensation"
        };

    /// <summary>밝기 안정 대기 최대 시간. 넘으면 연결은 유지하고 기록만 남깁니다.</summary>
    internal static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(3);
}

/// <summary>
/// 프레임 평균 밝기가 연속으로 비슷해질 때(=노출이 자리잡았을 때)를 판정합니다.
/// </summary>
internal sealed class SideBrightnessSettle
{
    internal const int MinimumFrames = 5;
    internal const int StablePairs = 3;
    private double? _previous;
    private int _stable;

    internal int Frames { get; private set; }
    internal double LastMean { get; private set; }

    /// <summary>프레임 평균 밝기(0~255)를 넣고, 안정되었으면 true.</summary>
    internal bool Add(double mean)
    {
        Frames++;
        LastMean = mean;
        bool close = _previous is { } previous && Math.Abs(mean - previous) <= Math.Max(2.0, previous * 0.02);
        _stable = close ? _stable + 1 : 0;
        _previous = mean;
        return Frames >= MinimumFrames && _stable >= StablePairs;
    }
}
