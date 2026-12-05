using VisionCell.Supply;

namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    private bool _loadingActive, _loadingArmed, _loadingStopped;

    // Per-card process status under each CAM. These are observed states, never a timer-driven imitation.
    public string SupplyProcessStatus => !SupplyCameraConnected ? "연결 대기 중" : $"공급부 · {SupplyPhase(Supply.Status)}";
    public string LoadingProcessStatus => LoadingCameraFeed.State != FeedState.Online ? "연결 대기 중" : _loadingStopped ? "적재 정지" :
        _loadingActive ? "적재 중" : "적재부 · 적재 대기 중";

    internal static string SupplyPhase(SupplyStatus? status)
    {
        if (status is null) return "공급 대기 중";
        if (status.Phase == "정지됨") return "정지";
        if (!status.Running) return "공급 대기 중";
        return status.Phase switch
        {
            "CAM1 영상 재개 대기" => "영상 복구 · 시작 대기",
            "복귀 · 집게 열기" or "복귀 · 팔 먼저 들어 올리기" or "복귀 · 받침대 초기 위치로" => status.Phase,
            "집기 준비 중" or "집는 중" or "이동 중" or "내려놓는 중" or "실린더 왕복 중" => "기어 공급 중",
            "다음 공급 허가 대기" => "공급 허가 대기 중",
            "투입구 감지 대기" => "투입구 감지 대기",
            "투입구가 비기를 기다리는 중" => "투입구 대기 중",
            _ => "다음 기어 확인 중"
        };
    }

    internal void SetLoadingProcess(bool active, bool armed, bool stopped = false)
    {
        if ((_loadingActive, _loadingArmed, _loadingStopped) == (active, armed, stopped)) return;
        (_loadingActive, _loadingArmed, _loadingStopped) = (active, armed, stopped);
        Changed(nameof(LoadingProcessStatus));
    }
}
