namespace VisionCell.InspectionAdmin.Models;

public sealed record Camera(int Index, string Name, string Feature)
{
    public string Channel => $"CAM {Index + 1}";
    public bool Mirror => Index == 2;
}

public sealed record Verdict(bool Pass, bool IsFailed = false, bool HasData = true)
{
    public string Label => !HasData ? "미수집" : IsFailed ? "판정 불가" : Pass ? "정상" : "불량";
    public string Code => !HasData ? "미수집" : IsFailed ? "판정 불가" : Pass ? "OK 정상" : "NG 불량";
}

public sealed class Inspection
{
    public int Id { get; }
    public DateTime Captured { get; }
    public string Time => HasData ? Captured.ToString("HH:mm:ss") : "—";
    public bool HasData { get; }
    public string? ImageUri { get; }
    public static Inspection Empty { get; } = new(0, DateTime.MinValue, [false, false, false], hasData: false);
    public Verdict[] Results { get; }
    public Verdict Final { get; }
    public string? CommandId { get; }
    public string? ProductId { get; }
    // 기존 NG 상세 이동 바인딩을 보존합니다. 검사 수행 실패는 별도 속성입니다.
    public bool Failed => HasData && !Final.Pass && !Final.IsFailed;
    public bool ExecutionFailed => Final.IsFailed;
    public int FailedChannel => Array.FindIndex(Results, result => !result.Pass);

    public Inspection(int id, DateTime captured, bool[] passed, string? commandId = null, string? productId = null, bool executionFailed = false,
        bool hasData = true, string? imageUri = null, bool channelDataAvailable = true,
        VisionJudgement? visionJudgement = null)
    {
        Id = id;
        Captured = captured;
        CommandId = commandId;
        ProductId = productId;
        HasData = hasData; ImageUri = imageUri;
        Results = Array.ConvertAll(passed, pass => new Verdict(pass, executionFailed, hasData && channelDataAvailable));
        Final = new Verdict(visionJudgement.HasValue ? visionJudgement == VisionJudgement.OK : passed.All(value => value), executionFailed, hasData);
    }

}

public sealed record Frame(Camera Camera, Inspection Record, bool IsConnected, bool IsArchived = false, InspectionCameraFrame? LiveFrame = null)
{
    public bool LiveImageUnavailable => !IsConnected && !IsArchived;
    public Verdict Result => Record.Results[Camera.Index];
    public string Product => Record.HasData ? Record.ProductId ?? $"제품 #{Record.Id}" : "검사 기록 없음";
    public string? Image => IsArchived ? Record.ImageUri : IsConnected ? LiveFrame?.ImageUri : null;
    public string ImageTime => !IsArchived && LiveFrame != null ? LiveFrame.CapturedAt.LocalDateTime.ToString("HH:mm:ss") : Record.Time;
}
