using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin.Services;

/// <summary>검사 실행 계약. 장치 어댑터에서 받은 검사 상태와 결과를 전달합니다.</summary>
public interface IInspectionService : IDisposable
{
    InspectionState State { get; }
    bool IsBusy { get; }
    string? ErrorCode { get; }
    IReadOnlyList<InspectionTransition> History { get; }
    event Action<InspectionTransition>? StateChanged;
    bool Prepare();
    bool ResetError();
    void Stop();
    Task<InspectionRunOutcome> InspectAsync(InspectionRequest request, CancellationToken cancellation = default);
}
