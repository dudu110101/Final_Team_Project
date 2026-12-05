namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    private CancellationTokenSource? _palletExchange;
    private CancellationToken _palletReturnToken;
    internal bool PalletExchangeActive => _palletExchange is not null;
    internal Func<CancellationToken, Task>? CheckPalletBeforeRestart { get; private set; }
    internal bool PalletResumeAuthorized => _palletExchange is { IsCancellationRequested: false } &&
        !_palletReturnToken.IsCancellationRequested && CheckPalletBeforeRestart is not null && _stopMode == LineStopMode.PalletExchange && CanOperateEquipment;

    internal bool CanConfirmManualExchange => CanOperateEquipment && !PalletExchangeActive && !_lineStopping &&
        !Running && !_agv1SendingStart && !_agv1MotionPossible;

    internal void ReportPalletExchange(string message)
    {
        if (_stopMode != LineStopMode.PalletExchange || _lineStopCause is null) return;
        _lineNotice = message;
        NotifyLineStatus();
    }

    internal void CancelPalletExchange() => _palletExchange?.Cancel();

    internal async Task ExchangePalletAsync(CancellationToken view, Func<CancellationToken, Task> verifyRetreat,
        Func<CancellationToken, Task> verifySeated, Action replaced, Action<string> report, Action? observeAway = null)
    {
        if (PalletExchangeActive) return;
        if (_lineStopping || !CanOperateEquipment)
        {
            PalletDispatch.MarkFull();
            report("팔레트 만재 · 정지 해제 후 교체 상태를 확인하세요.");
            return;
        }
        bool fromMain = _startingSupplyLine && Running && Supply.CanPauseMainLine && RejectLinkReady;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(view, _deviceSession?.Token ?? view);
        _palletExchange = source;
        var ct = source.Token;
        try
        {
            var stop = StopLineAsync("팔레트 6칸 만재", "공급·컨베이어 정지 확인 중", LineStopMode.PalletExchange);
            PalletDispatch.MarkFull();
            await stop;
            ct.ThrowIfCancellationRequested();
            if (_lineStopIssues.Length > 0 || !CanOperateEquipment || StopLoadingAsync is null)
                throw new InvalidOperationException("설비 정지 확인 필요 · " + string.Join(" · ", _lineStopIssues));
            if (Supply.Engaged)
            {
                // The supply controller can finish an in-flight cylinder stroke before it acknowledges HOLD.
                var wait = System.Diagnostics.Stopwatch.StartNew();
                while (fromMain && !Supply.PalletHoldConfirmed && CanOperateEquipment && RejectLinkReady &&
                    Supply.Status is { LineRunning: true, MainPaused: true, EmergencyPaused: false } &&
                    wait.Elapsed < TimeSpan.FromMinutes(1))
                    await Task.Delay(100, ct);
                ct.ThrowIfCancellationRequested();
                if (!fromMain || !Supply.PalletHoldConfirmed)
                    throw new InvalidOperationException("공급팔 정지를 확인할 수 없습니다.");
            }
            await verifyRetreat(ct);
            ct.ThrowIfCancellationRequested();
            await DispatchFullPalletAsync(report, ct, async (read, run, token) =>
            {
                async Task VerifyDock(CancellationToken t)
                {
                    token.ThrowIfCancellationRequested();
                    if (!FullPalletDispatch.Docked(await read(t), run))
                        throw new InvalidOperationException("AGV 1 마지막 마커 정차 상태가 달라졌습니다.");
                    token.ThrowIfCancellationRequested();
                }
                await VerifyDock(token);
                report("AGV 1 복귀 · CAM3에서 빈 팔레트 6칸과 안착 위치 확인 중");
                await verifySeated(token);
                token.ThrowIfCancellationRequested();
                await verifyRetreat(token);
                await VerifyDock(token);
                if (!CanOperateEquipment || _lineStopping || _stopMode != LineStopMode.PalletExchange || !Stopped)
                    throw new InvalidOperationException("설비 상태가 바뀌었습니다. 팔레트 교체 상태를 확인하세요.");
                if (!fromMain)
                {
                    replaced();
                    report("빈 팔레트 교체 자동 확인 완료 · 적재부 정지 중");
                    _lineStopCause = null;
                    NotifyLineStatus();
                    return;
                }
                if (!_startingSupplyLine || !CanOperateEquipment || !RejectCamerasReady || !RejectLinkReady ||
                    !Supply.PalletHoldConfirmed)
                    throw new InvalidOperationException("공급·적재부 재개 조건을 다시 확인하세요.");
                _palletReturnToken = token;
                CheckPalletBeforeRestart = async t =>
                {
                    await verifySeated(t);
                    await VerifyDock(t);
                };
                await StartOrResumeLineAsync(palletResume: true);
                token.ThrowIfCancellationRequested();
                if (!Running || Supply.Status is not { LineRunning: true, MainPaused: false })
                    throw new InvalidOperationException(_lineNotice ?? "자동 재개 보류 · 메인 시작 조건을 확인하세요.");
                replaced();
                report("빈 팔레트 교체 완료 · 공급·적재 이어서 운전 중");
            }, observeAway);
        }
        finally
        {
            CheckPalletBeforeRestart = null;
            _palletReturnToken = default;
            _palletExchange = null;
        }
    }
}
