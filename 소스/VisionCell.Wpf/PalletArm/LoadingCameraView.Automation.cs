using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace VisionCell.Wpf.PalletArm;

public partial class LoadingCameraView
{
    private readonly ObservableCollection<string> _history = [];
    private readonly string _logSession = Guid.NewGuid().ToString("N")[..8];
    private static readonly string LogFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "Logs");
    private bool _autoArmed;
    private bool _waitingForSensorClear;
    private bool _sensorHealthy;
    private bool _lastPickupDetected;
    private string? _sensorError;
    private int _confirmed;
    private bool _loadingOperation;
    private bool _placementNeedsReview;
    private bool _recoveredPalletFull;
    private int? _pendingPlacementCheck;
    private int[]? _retreatPose;
    private int? _heldSlot;
    private int[]? _heldPose;
    private bool _resumeHeldPlacement;
    private int[]? _lastLoadingPose;
    private int[]? _pausedIdlePose;
    private bool _supplyCameraPaused;
    private PalletOccupancy[]? _lastVerifiedCells;

    private void RequirePlacementReview()
    {
        _placementNeedsReview = true;
        _heldSlot = null;
        _heldPose = null;
        _resumeHeldPlacement = false;
        _pendingPlacementCheck = null;
        _retreatPose = null;
        _pausedIdlePose = null;
    }

    private string? AutomaticIssue(bool cameraReady)
    {
        if (_station?.CanOperateEquipment == false) return "카메라 연결과 경보 상태를 확인하세요.";
        if (!_connected) return "로봇팔 연결을 확인하세요.";
        if (!_sensorHealthy) return "Mega D22 센서 응답을 확인하세요.";
        if (!cameraReady) return "CAM 3 영상 수신을 확인하세요.";
        if (_poses is not { } poses) return "자세 JSON을 불러오세요.";
        if (poses.PickupIssue is { } pickup) return pickup;
        if (poses.PickupCheckIssue is { } pickupCheck) return pickupCheck;
        if (_reference is null) return "팔레트 고정 기준 설정을 확인하세요.";
        for (int slot = 1; slot <= 6; slot++)
        {
            if (poses.PlacementIssue(slot) is { } issue) return $"{slot}번 칸 · {issue}";
            if (!HasRegion(slot)) return $"{slot}번 칸의 고정 영역 설정을 확인하세요.";
        }
        return null;
    }

    private async void StartAutomatic(object sender, RoutedEventArgs e)
    {
        if (_autoArmed || _operation is not null || !IsEnabled || ExchangePending || ExchangeActive) return;
        if (AutomaticIssue(CurrentFrame() is not null) is { } issue)
        {
            SetActionStatus(issue);
            return;
        }
        if (_placementNeedsReview || _pendingPlacementCheck.HasValue || _heldSlot.HasValue)
        {
            if (MessageBox.Show(Window.GetWindow(this),
                "중단된 적재 작업이 있습니다. 팔이 안전한 대기 위치에 있고 집게가 비었으며 중단된 기어와 팔레트 상태를 확인했나요?",
                "적재부 위치 확인", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (_station?.CanOperateEquipment != true) return;
            RequirePlacementReview();
            _placementNeedsReview = false;
            _pendingPlacementCheck = null;
            _retreatPose = null;
            _pausedIdlePose = _lastLoadingPose;
            SetActionStatus("중단 작업 현장 확인 완료 · 메인 시작을 누르세요.");
            return;
        }
        if (_station?.LoadingResumePending == true)
        {
            SetActionStatus("공급부 일시정지 · 재개는 메인 시작을 누르세요.");
            return;
        }
        await ExecuteAsync("CAM3 자동 운전 준비", async (ct, _) =>
        {
            await CaptureStartingPalletAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (!IsEnabled || !_connectionRequested || _station?.LoadingResumePending != false || ExchangePending || ExchangeActive)
                throw new InvalidOperationException("운전 상태가 바뀌었습니다. CAM3와 공급부 상태를 확인하세요.");
            if (AutomaticIssue(CurrentFrame() is not null) is { } startIssue)
                throw new InvalidOperationException(startIssue);
            _autoArmed = true;
            SetActionStatus("제품 대기 · 센서 감지 시 자동 집기");
        });
    }

    private void StopAutomatic(object sender, RoutedEventArgs e)
    {
        _station?.CancelPalletExchange();
        StopArmed("운전 정지 · 후속 명령 중단, 벨트와 서보 전원 유지");
    }

    private void StopArmed(string message)
    {
        _station?.Cam2.PlacementTrace.Reset();
        if (_autoArmed || _operation is not null) EmitEvent("AUTOMATION_STOPPED", "STOPPED", message);
        _autoArmed = false;
        _operation?.Cancel();
        SetActionStatus(message);
        RefreshActions();
    }

    private async Task CheckSensorAsync()
    {
        if (!_connectionRequested || !IsEnabled || _checking || !_connected || _operation is not null ||
            _view is not { } view || _station is not { DeviceCommunicationEnabled: true } station) return;

        string token = Token;
        _checking = true;
        try
        {
            bool detected = await station.PalletArm.ReadPickupSensorAsync(token, view.Token);
            if (_view != view || Token != token || !station.DeviceCommunicationEnabled || !IsEnabled || _operation is not null) return;
            bool pickupWasClear = _sensorHealthy && !_lastPickupDetected;
            _sensorHealthy = true;
            _lastPickupDetected = detected;
            if (detected && !_autoArmed) station.Cam2.PlacementTrace.Reset();
            _sensorError = null;
            if (!detected) _waitingForSensorClear = false;
            SensorStatus.Text = detected ? "D22 · 물체 감지" : "D22 · 감지 해제";
            if (_autoArmed && detected && _waitingForSensorClear)
                SensorStatus.Text += " · 센서 해제 대기";
            RefreshActions();
            if (CurrentFrame() is null || station.LoadingResumePending) return;
            if (_autoArmed && _resumeHeldPlacement && _heldSlot is int held && _poses is { } saved)
            {
                if (station.Supply.Status?.LineRunning != true)
                {
                    RequirePlacementReview();
                    StopArmed("공급 운전 중단 · 적재부 팔과 기어를 확인하세요.");
                    return;
                }
                await ExecuteAsync($"{held}번 칸 · 중단된 적재 이어서 확인", async (ct, progress) =>
                {
                    var actual = await station.PalletArm.CheckAsync(token, ct);
                    if (_heldPose is null || !actual.SequenceEqual(_heldPose) ||
                        (await ReadStableOccupancyAsync(ct))[held - 1] != PalletOccupancy.Empty ||
                        await PickupSensorVerifier.ReadStableAsync(t => station.PalletArm.ReadPickupSensorAsync(token, t), ct))
                        throw new InvalidOperationException("집기 위치 또는 적재 칸 상태가 달라졌습니다. 팔과 기어를 확인하세요.");
                    ct.ThrowIfCancellationRequested();
                    await PlaceAndConfirmAsync(station, saved, held, token, ct, progress);
                }, loading: true);
                return;
            }
            if (!_autoArmed || !detected || _waitingForSensorClear || _poses is not { } poses) return;

            // A sensor already occupied at startup cannot identify a newly inspected gear.
            if (!pickupWasClear) station.Cam2.PlacementTrace.Reset();
            _waitingForSensorClear = true;
            await ExecuteAsync("센서 물체 감지 · 자동 집기 요청",
                (ct, progress) => AutomaticCycle(station, poses, token, ct, progress), loading: true);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            if (_view != view || Token != token) return;
            _sensorHealthy = false;
            station.CancelPalletExchange();
            station.Cam2.PlacementTrace.Reset();
            SensorStatus.Text = "센서 응답 오류 · Mega와 라파 중계 버전을 확인하세요.";
            if (_autoArmed) StopArmed(SensorStatus.Text);
            else if (_sensorError != ex.Message) RecordEvent(SensorStatus.Text);
            _sensorError = ex.Message;
            RefreshActions();
        }
        finally { _checking = false; }
    }

    private async Task AutomaticCycle(StationViewModel station, PalletPoseFile poses, string token,
        CancellationToken ct, Action<string> progress)
    {
        _pickupPallet = station.Cam3Events.CurrentPallet;
        if (_eventOperationId is { } operation)
            station.Cam2.PlacementTrace.BeginPickup(operation, station.RejectSettings.Host.Length > 0);
        SetActionStatus("집기 전 · 팔레트 1~6번 빈 칸 확인 중");
        var before = await ReadStableOccupancyAsync(ct);
        if (_lastVerifiedCells is { } previous && !before.SequenceEqual(previous))
        {
            // An unreported exchange or manual change can invalidate the pallet identity.
            station.Cam3Events.IdentifyPallet(null);
            _pickupPallet = null;
        }
        int slot = Array.FindIndex(before, state => state == PalletOccupancy.Empty) + 1;
        _eventSlot = slot == 0 ? null : slot;
        EmitEvent("PALLET_INSPECTED", "CONFIRMED", "집기 전 6칸 확인", "CAMERA",
            occupancy: before.Select(state => state.ToString()).ToArray());
        if (slot == 0)
        {
            station.Cam2.PlacementTrace.Reset();
            _autoArmed = false;
            SetActionStatus("팔레트 가득 참 · 자동 집기 종료");
            if (FullPalletDispatch.IsFull(before))
                _ = HandleFullPalletAsync(station);
            return;
        }

        SetActionStatus($"집기 전 · {slot}번 빈 칸을 적재 대상으로 확정");
        await PickupWithVerificationAsync(station, poses, slot, token, ct, progress);
        ct.ThrowIfCancellationRequested();
        await PlaceAndConfirmAsync(station, poses, slot, token, ct, progress, before);
    }

    private async Task PlaceAndConfirmAsync(StationViewModel station, PalletPoseFile poses, int slot,
        string token, CancellationToken ct, Action<string> progress, PalletOccupancy[]? before = null)
    {
        RequirePlacementReview();
        _eventSlot = slot;
        SetActionStatus($"자동 공정 · 집기 전에 확정한 {slot}번 칸 적재 중");
        _eventPhase = "적재";
        EmitEvent("PLACEMENT_STARTED", "STARTED", $"{slot}번 칸 적재 시작");
        _retreatPose = await station.PalletArm.MoveAsync(poses, slot, token, ct, progress);
        _lastLoadingPose = _retreatPose;
        _pendingPlacementCheck = slot;
        _placementNeedsReview = false;
        SetActionStatus($"후퇴 후 · {slot}번 칸 적재 확인 중");
        PalletOccupancy[] result = await ReadStableOccupancyAsync(ct);
        EmitEvent("PLACEMENT_INSPECTED", IsOccupied(result[slot - 1]) ? "SUCCESS" : "FAILED",
            "후퇴 후 적재 칸 확인", "CAMERA", occupancy: result.Select(state => state.ToString()).ToArray());
        if (!IsOccupied(result[slot - 1]))
            throw new InvalidOperationException($"{slot}번 칸에서 적재 물체가 확인되지 않았습니다. 팔과 제품을 확인하세요.");
        _pendingPlacementCheck = null;
        _retreatPose = null;
        _lastVerifiedCells = result;
        if (before is not null && !OnlyTargetFilled(before, result, slot))
        {
            station.Cam3Events.IdentifyPallet(null);
            station.Cam2.PlacementTrace.Reset();
        }
        ConfirmPlacement(slot, automatic: before is not null);
        if (FullPalletDispatch.IsFull(result))
        {
            _autoArmed = false;
            SetActionStatus("팔레트 가득 참 · 자동 집기 종료");
            _ = HandleFullPalletAsync(station);
        }
    }

    private async Task PickupWithVerificationAsync(StationViewModel station, PalletPoseFile poses, int slot, string token,
        CancellationToken ct, Action<string> progress)
    {
        int maxAttempts = RetryPickup.IsChecked == true ? 2 : 1;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            _eventAttempt = attempt;
            EmitEvent(attempt == 1 ? "PICKUP_STARTED" : "PICKUP_RETRY", "STARTED", $"집기 시도 {attempt}회");
            SetActionStatus("집기 전 · D22 적외선 물체 감지 확인 중");
            if (!await ReadD22())
                throw new InvalidOperationException("집기 전 D22 감지가 해제돼 자동 집기를 중단했습니다.");

            SetActionStatus(attempt == 1 ? "자동 집기 실행 중" : "재시도 1/1 · 집기 실행 중");
            RequirePlacementReview();
            await station.PalletArm.MoveAsync(poses, null, token, ct, progress);
            _heldPose = await station.PalletArm.MoveAsync(poses, null, token, ct, progress, pickupCheck: true);
            _lastLoadingPose = _heldPose;
            _heldSlot = slot;
            _placementNeedsReview = false;

            SetActionStatus("집기 확인 자세 · D22 적외선으로 제품 잔류 확인 중");
            await Task.Delay(700, ct);
            if (!await ReadD22())
            {
                _lastPickupDetected = false;
                _waitingForSensorClear = false;
                SensorStatus.Text = "D22 · 감지 해제";
                VerificationStatus.Text = "D22 감지 해제 확인 · 자동 적재 진행";
                EmitEvent("PICKUP_VERIFIED", "INFERRED_SUCCESS", "D22 감지 해제에 따른 집기 추정 · 실제 파지 직접 측정 아님", "D22", "HIGH");
                RecordEvent(VerificationStatus.Text);
                return;
            }

            RequirePlacementReview();
            SensorStatus.Text = "D22 · 물체 감지 · 집기 실패";
            VerificationStatus.Text = "집기 확인 자세에서 D22가 물체를 계속 감지합니다.";
            EmitEvent("PICKUP_VERIFIED", "FAILED", VerificationStatus.Text, "D22", "LOW");
            RecordEvent(VerificationStatus.Text);
        }
        throw new InvalidOperationException("집기 실패 · D22 물체 감지 유지로 적재를 중단했습니다.");

        Task<bool> ReadD22() => PickupSensorVerifier.ReadStableAsync(
            sensorToken => station.PalletArm.ReadPickupSensorAsync(token, sensorToken), ct);
    }

    private static bool IsOccupied(PalletOccupancy state) => state == PalletOccupancy.Occupied;

    internal static bool OnlyTargetFilled(PalletOccupancy[] before, PalletOccupancy[] after, int slot)
    {
        if (slot is < 1 or > 6 || before.Length != 6 || after.Length != 6 ||
            before[slot - 1] != PalletOccupancy.Empty || !IsOccupied(after[slot - 1])) return false;
        for (int i = 0; i < 6; i++)
            if (before[i] == PalletOccupancy.Unknown || (i != slot - 1 && before[i] != after[i])) return false;
        return true;
    }

    private async void ConfirmReplacement(object sender, RoutedEventArgs e)
    {
        if (_autoArmed || ExchangeActive || _station is not { } station || !station.CanConfirmManualExchange) return;
        if (MessageBox.Show(Window.GetWindow(this), "AGV가 정차했고 빈 팔레트가 적재 위치에 바르게 놓였나요?",
            "팔레트 교체 확인", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await ExecuteAsync("교체한 팔레트의 6칸 확인 중", async (ct, _) =>
        {
            var states = await ReadStableOccupancyAsync(ct);
            if (states.Length == 6 && states.All(state => state == PalletOccupancy.Empty))
            {
                ct.ThrowIfCancellationRequested();
                if (!station.CanConfirmManualExchange) throw new InvalidOperationException("AGV 또는 설비 상태가 바뀌었습니다.");
                RecordReplacement(states);
            }
            SetActionStatus(states.Any(IsOccupied)
                ? "제품이 감지된 칸이 있습니다. 팔레트를 확인하세요."
                : "빈 팔레트 확인 완료 · 자동 운전 시작을 누르세요.");
        });
    }

    private async void Activate(object sender, RoutedEventArgs e)
    {
        if (!_connected || _autoArmed || _operation is not null ||
            _station is not { } station || !IsValidHeader(Token)) return;
        if (MessageBox.Show(Window.GetWindow(this), "축을 하나씩 활성화합니다. 팔이 움직일 수 있습니다. 시작할까요?",
            "모터 활성화", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        if (!_connected || !IsValidHeader(Token)) return;
        await ExecuteAsync("모터 활성화 중", async (ct, _) =>
        {
            await station.PalletArm.ActivateAsync(Token, ct);
            ct.ThrowIfCancellationRequested();
            SetActionStatus("6축 활성화 응답 확인됨");
        });
    }

    private async Task ExecuteAsync(string status, Func<CancellationToken, Action<string>, Task> work, bool loading = false)
    {
        if (_operation is not null || !IsEnabled || _station?.CanOperateEquipment != true || _view is not { } view) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(view.Token);
        _operation = operation;
        _loadingOperation = loading;
        BeginEventOperation(status);
        SetActionStatus(status);
        RefreshActions();
        try
        {
            await work(operation.Token, update => Dispatcher.Invoke(() =>
            {
                if (_view == view && !operation.IsCancellationRequested) SetActionStatus(update);
            }));
            FinishEventOperation("COMPLETED", "작업 절차 종료 · 실제 적재 성공은 PLACEMENT_VERIFIED로 구분");
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            if (loading) _station?.Cam2.PlacementTrace.Reset();
            FinishEventOperation("CANCELLED", "후속 명령 취소");
            if (_view == view) SetActionStatus("후속 명령 중단 · 현재 위치를 영상에서 확인하세요.");
        }
        catch (InvalidOperationException ex)
        {
            if (_heldSlot.HasValue) RequirePlacementReview();
            FinishEventOperation("FAILED", ex.Message);
            if (_view == view) StopArmed(ex.Message);
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            if (loading) _station?.Cam2.PlacementTrace.Reset();
            if (_heldSlot.HasValue || _pendingPlacementCheck.HasValue) RequirePlacementReview();
            FinishEventOperation("FAILED", ConnectionError(ex));
            RecordConnectivity(false, ex);
            if (_view == view)
            {
                string detail = ConnectionError(ex);
                _autoArmed = false;
                UpdateConnection(FeedState.Offline, detail);
                SetActionStatus("후속 명령 중단 · " + detail);
            }
        }
        finally
        {
            _operation = null;
            _loadingOperation = false;
            if (_view is not null) RefreshActions();
        }
    }

    private void ConfirmPlacement(int slot, bool automatic = false)
    {
        _eventSlot = slot;
        string? key = automatic && _eventOperationId is { } operation
            ? _station?.Cam2.PlacementTrace.VerifyPlacement(operation) : null;
        string? pallet = key is not null && ReferenceEquals(_pickupPallet, _station?.Cam3Events.CurrentPallet)
            ? _pickupPallet?.Id : null;
        EmitEvent("PLACEMENT_VERIFIED", "SUCCESS", $"{slot}번 칸 영상 감지 확인", "CAMERA",
            cam2FinalEventId: key, placementPalletId: pallet);
        if (key is not null) _station?.ProductArchive?.RecordPlacement(key, pallet, slot);
        VerificationStatus.Text = $"{slot}번 칸 · 영상 감지 확인";
        SessionCount.Text = $"이번 실행 적재 확인 · {++_confirmed}개";
        SetActionStatus($"{slot}번 적재 명령 및 영상 확인 완료");
    }

    private void SetActionStatus(string message)
    {
        ActionStatus.Text = message;
        RecordEvent(message);
    }

    private void RecordEvent(string message)
    {
        EmitEvent("STAGE_UPDATE", message.Contains("목표 명령값 응답 확인", StringComparison.Ordinal) ? "COMMAND_ACK" : "INFO", message);
        var now = DateTimeOffset.Now;
        _history.Insert(0, $"{now:HH:mm:ss} · {message}");
        if (_history.Count > 100) _history.RemoveAt(100);

        try
        {
            Directory.CreateDirectory(LogFolder);
            string line = JsonSerializer.Serialize(new { time = now, message });
            File.AppendAllText(Path.Combine(LogFolder, $"pallet-{now:yyyyMMdd}-{_logSession}.jsonl"),
                line + Environment.NewLine);
            LogStorageStatus.Text = "단계별 기록 자동 저장 중";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStorageStatus.Text = "기록 파일 저장 실패 · " + ex.Message;
        }
    }

    private void OpenLogFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(LogFolder);
            Process.Start(new ProcessStartInfo(LogFolder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            LogStorageStatus.Text = "폴더 열기 실패 · " + ex.Message;
        }
    }
}
