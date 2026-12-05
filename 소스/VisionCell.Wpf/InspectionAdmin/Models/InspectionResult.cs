namespace VisionCell.InspectionAdmin.Models;

public enum InspectionRunStatus { Completed, Rejected, Failed, Cancelled, Replayed }

public sealed record InspectionRequest(
    string CommandId, string ProductId, string? InspectionId = null, int TimeoutMs = 10000)
{
    public string EffectiveInspectionId => InspectionId ?? $"{CommandId}-INSP";
}

public sealed record InspectionResult(
    string CommandId, string ProductId, string InspectionId,
    DateTimeOffset StartedAt, DateTime? CapturedAt, DateTimeOffset FinishedAt,
    InspectionRecipe Recipe, CameraSettings Camera, VisionMeasurements Truth, VisionMeasurements Prediction,
    VisionJudgement TruthJudgement, VisionJudgement PredictedJudgement,
    double FrameMs, double InspectionMs, double TotalMs, string? ErrorCode = null,
    bool IsSimulation = true, string? ServerFinalJudgement = null, string? ImageUri = null,
    IReadOnlyList<bool>? ChannelResults = null)
{
    /// <summary>실제 어댑터용 변환. 정답은 미제공으로 남기며 비전 판정과 서버 판정은 수신값만 사용합니다.</summary>
    public static InspectionResult FromDevice(string commandId, string productId, string inspectionId,
        DateTimeOffset startedAt, DateTime? capturedAt, DateTimeOffset finishedAt, InspectionRecipe recipe,
        CameraSettings camera, VisionMeasurements measurements, VisionJudgement visionJudgement,
        double frameMs, double inspectionMs, double totalMs, string? errorCode = null,
        string? serverFinalJudgement = null, string? imageUri = null, IReadOnlyList<bool>? channelResults = null)
        => new(commandId, productId, inspectionId, startedAt, capturedAt, finishedAt, recipe, camera,
            VisionMeasurements.Unavailable("REFERENCE_NOT_PROVIDED"), measurements, VisionJudgement.INVALID,
            visionJudgement, frameMs, inspectionMs, totalMs, errorCode, false, serverFinalJudgement, imageUri, channelResults);

    public IReadOnlyList<bool> ChannelPassed => ChannelResults ?? new[] { false, false, false };
    public bool HasProblem => PredictedJudgement != VisionJudgement.OK;
    public string ResultLabel => InspectionPresentation.JudgementLabel(PredictedJudgement);
    public string TruthLabel => InspectionPresentation.JudgementLabel(TruthJudgement);
    public string RecipeLabel => Recipe.Label;
    public string Time => FinishedAt.ToString("HH:mm:ss");
}

public sealed record InspectionRunOutcome(
    InspectionRunStatus Status, string Code, string Message, InspectionResult? Result = null);
