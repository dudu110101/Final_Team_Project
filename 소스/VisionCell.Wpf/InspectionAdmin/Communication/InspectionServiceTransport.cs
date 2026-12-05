using VisionCell.InspectionAdmin.Models;
using VisionCell.InspectionAdmin.Services;

namespace VisionCell.InspectionAdmin.Communication;

public interface IInspectionCommandTransport
{
    Task<InspectionRunOutcome> SendInspectAsync(InspectionRequest request, CancellationToken cancellation = default);
    void RequestStatus();
}

/// <summary>등록된 서비스에 전달하며 소켓·서버를 직접 만들지 않습니다.</summary>
public sealed class InspectionServiceTransport(IInspectionStationService inspection) : IInspectionCommandTransport
{
    public Task<InspectionRunOutcome> SendInspectAsync(InspectionRequest request, CancellationToken cancellation = default)
    {
        inspection.PrepareForRequest(request);
        return inspection.InspectAsync(request, cancellation);
    }
    public void RequestStatus() => inspection.RequestStatus();
}
