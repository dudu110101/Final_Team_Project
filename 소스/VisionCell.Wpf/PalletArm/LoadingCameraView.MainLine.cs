using System.Windows;

namespace VisionCell.Wpf.PalletArm;

public partial class LoadingCameraView
{
    private string? MainStartIssue() =>
        ExchangePending && _station?.PalletResumeAuthorized != true ? "팔레트 가득 참 · 교체 후 CAM3에서 빈 팔레트를 확인하세요." :
        _heldSlot.HasValue && _station?.LoadingResumePending != true ? "적재부 집기 작업 중단 · CAM3에서 팔과 기어를 확인하세요." :
        _placementNeedsReview ? "팔 위치 미확인 · CAM3에서 팔과 기어를 확인한 뒤 자동 운전 시작에서 확인하세요." :
        _operation is not null || _beltBusy ? "다른 동작이 실행 중입니다." :
        _autoArmed ? null : AutomaticIssue(CurrentFrame() is not null);

    private async Task StartFromMainAsync()
    {
        if (MainStartIssue() is { } issue) throw new InvalidOperationException(issue);
        if (_view is not { } view || _station is not { } station)
            throw new InvalidOperationException("CAM3 장비 연결을 확인하세요.");
        using var source = CancellationTokenSource.CreateLinkedTokenSource(view.Token);
        _operation = source;
        RefreshActions();
        try
        {
            bool resuming = station.LoadingResumePending;
            if (!resuming && !_pendingPlacementCheck.HasValue && !station.PalletExchangeActive)
                await CaptureStartingPalletAsync(source.Token);
            source.Token.ThrowIfCancellationRequested();
            if (_autoArmed) return;
            if (resuming || _pendingPlacementCheck.HasValue)
            {
                var expected = _heldSlot.HasValue ? _heldPose : _pendingPlacementCheck.HasValue ? _retreatPose : _pausedIdlePose;
                var current = await station.PalletArm.CheckAsync(Token, source.Token);
                if (expected is null || !current.SequenceEqual(expected))
                {
                    RequirePlacementReview();
                    throw new InvalidOperationException("적재부 정지 위치의 명령값이 일치하지 않습니다. CAM3에서 팔과 기어를 확인하세요.");
                }
                if (_heldSlot is int held)
                {
                    if (MessageBox.Show(Window.GetWindow(this),
                        $"적재부 팔이 집기 확인 위치에 있고 집게에 기어가 있으며 {held}번 칸까지 경로가 비어 있나요?",
                        "적재부 재개 확인", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                        throw new InvalidOperationException("적재부 재개 확인 대기");
                    source.Token.ThrowIfCancellationRequested();
                    if (_heldSlot != held || (await ReadStableOccupancyAsync(source.Token))[held - 1] != PalletOccupancy.Empty ||
                        await PickupSensorVerifier.ReadStableAsync(t => station.PalletArm.ReadPickupSensorAsync(Token, t), source.Token))
                        throw new InvalidOperationException("센서나 적재 칸 상태가 달라졌습니다. 적재부를 확인하세요.");
                    _resumeHeldPlacement = true;
                }
                if (_pendingPlacementCheck is int slot)
                {
                    SetActionStatus($"{slot}번 칸 · 중단된 적재 결과를 영상으로 확인 중");
                    var cells = await ReadStableOccupancyAsync(source.Token);
                    if (!IsOccupied(cells[slot - 1]))
                    {
                        RequirePlacementReview();
                        throw new InvalidOperationException($"{slot}번 칸의 기어를 확인할 수 없습니다. CAM3에서 팔과 팔레트를 확인하세요.");
                    }
                    _pendingPlacementCheck = null;
                    _retreatPose = null;
                    BeginEventOperation($"{slot}번 칸 · 중단 후 영상 재확인");
                    _eventPhase = "적재";
                    ConfirmPlacement(slot);
                    FinishEventOperation("COMPLETED", "중단 후 적재 칸 영상 확인 완료");
                    if (FullPalletDispatch.IsFull(cells))
                    {
                        _recoveredPalletFull = true;
                        station.PalletDispatch.MarkFull();
                        throw new InvalidOperationException("팔레트 가득 참 · 교체 후 CAM3에서 빈 팔레트를 확인하세요.");
                    }
                }
                if (resuming && !station.LoadingResumeReady)
                    throw new InvalidOperationException("공급부 영상과 팔 위치를 다시 확인하세요.");
            }
            else
            {
                SetActionStatus("메인 시작 · 모터 활성화 확인 중");
                await station.PalletArm.ActivateAsync(Token, source.Token);
                EmitEvent("MOTORS_ENABLED", "COMMAND_ACK", "6축 활성화 응답 확인 · 실제 위치 도착 직접 측정 아님");
            }
            source.Token.ThrowIfCancellationRequested();
            bool exchange = station.PalletExchangeActive;
            if (exchange)
            {
                if (!station.PalletResumeAuthorized || station.CheckPalletBeforeRestart is not { } verify)
                    throw new InvalidOperationException("팔레트 교체 재개 승인 취소");
                await verify(source.Token);
                if (!station.PalletResumeAuthorized) throw new OperationCanceledException();
            }
            await station.PalletArm.SetBeltAsync(true, Token, source.Token);
            source.Token.ThrowIfCancellationRequested();
            if ((exchange && !station.PalletResumeAuthorized) || !station.CanOperateEquipment || !station.LoggedIn || !_connectionRequested || (resuming && !station.LoadingResumeReady))
                throw new OperationCanceledException("운전 시작이 취소되었습니다.");
            _waitingForSensorClear = false;
            _autoArmed = true;
            BeltStatus.Text = "벨트 구동 응답 확인";
            EmitEvent("BELT_STARTED", "COMMAND_ACK", BeltStatus.Text);
            SetActionStatus("메인 운전 · 제품 대기 · 센서 감지 시 자동 집기");
        }
        catch
        {
            _autoArmed = false;
            _resumeHeldPlacement = false;
            // A cancelled RUN can already have reached the board: request STOP separately.
            try { await station.PalletArm.SetBeltAsync(false, Token, view.Token); }
            catch { BeltStatus.Text = "벨트 정지 상태 미확인 · 현장 확인 필요"; }
            throw;
        }
        finally
        {
            if (ReferenceEquals(_operation, source)) _operation = null;
            RefreshActions();
        }
    }

    private async Task StopFromMainAsync()
    {
        bool paused = _station?.MainSupplyPaused == true && _station.LoadingPlacementInterrupted == false;
        if (!paused && _heldSlot.HasValue) RequirePlacementReview();
        StopArmed(paused ? "메인 일시정지 · 시작 대기" : "메인 정지 · 자동 운전과 후속 로봇 명령 중단");
        if (!_connected || _view is not { } view || _station is not { } station)
        {
            if (ExchangeActive) throw new InvalidOperationException("CAM3 벨트 정지 응답을 확인할 수 없습니다.");
            return;
        }
        try
        {
            await station.PalletArm.SetBeltAsync(false, Token, view.Token);
            BeltStatus.Text = "메인 정지 · 벨트 정지 응답 확인";
            EmitEvent("BELT_STOPPED", "COMMAND_ACK", BeltStatus.Text);
        }
        catch
        {
            BeltStatus.Text = "벨트 정지 상태 미확인 · 현장 확인 필요";
            throw;
        }
    }
}
