namespace VisionCell.InspectionAdmin.Models;

public enum DriveState { Running, Paused, Stopped }

/// <summary>수신한 검사 결과와 세션 집계를 보관합니다.</summary>
public sealed class InspectionLine
{
    public static readonly Camera[] Cameras =
    [
        new(0, "상부 검사", "중심 정렬"),
        new(1, "측면 검사 · 좌", "좌측 치형"),
        new(2, "측면 검사 · 우", "우측 치형")
    ];

    private readonly List<Inspection> _records = [];
    private readonly int[] _cameraRejects = new int[Cameras.Length];
    public IReadOnlyList<Inspection> Records => _records;
    public Inspection Current => _records.FirstOrDefault() ?? Inspection.Empty;
    public int Total { get; private set; }
    public int Rejects { get; private set; }
    public int Failures { get; private set; }
    public int CameraRejects(int index) => _cameraRejects[index];
    public DriveState Drive { get; private set; } = DriveState.Stopped;
    public string DriveLabel => Drive switch
    {
        DriveState.Running => "가동 중",
        DriveState.Paused => "일시정지",
        _ => "정지"
    };

    public void SetDrive(DriveState state)
    {
        Drive = state;
    }

    public void AddResult(InspectionResult result)
    {
        if (result.IsSimulation) return;
        if (result.ChannelPassed.Count != Cameras.Length)
            throw new ArgumentException("카메라 채널 수와 결과 수가 다릅니다.", nameof(result));
        bool[] passed = result.ChannelPassed.ToArray();
        bool failed = result.PredictedJudgement == VisionJudgement.INVALID;
        if (failed) Failures++;
        else
        {
            for (int channel = 0; channel < passed.Length; channel++)
                if (result.ChannelResults != null && !passed[channel]) _cameraRejects[channel]++;
            if (result.PredictedJudgement == VisionJudgement.NG) Rejects++;
        }
        _records.Insert(0, new Inspection(++Total, result.CapturedAt ?? result.FinishedAt.LocalDateTime, passed,
            result.CommandId, result.ProductId, failed, imageUri: result.ImageUri,
            channelDataAvailable: result.ChannelResults != null, visionJudgement: result.PredictedJudgement));
        if (_records.Count > 80) _records.RemoveAt(_records.Count - 1);
    }
}
