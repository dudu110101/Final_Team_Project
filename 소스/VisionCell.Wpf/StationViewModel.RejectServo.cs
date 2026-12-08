namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    private RejectServoSettings _rejectSettings = RejectServoSettings.Load();
    private RejectServoRun? _rejectRun;
    private Task _rejectStopping = Task.CompletedTask;
    private readonly HashSet<string> _rejectProducts = new(StringComparer.Ordinal);
    private DateTimeOffset _rejectCaptureFrom;
    private DateTimeOffset _lastRejectCapture;
    private readonly Func<IRejectServoPort>? _connectRejectPort;
    private bool _rejectArming, _checkingEmergencyReset;
    // The last reject link attempt was refused because the e-stop button is still pressed.
    private bool _rejectButtonPressed;
    // Reset was confirmed while the button was pressed. Start re-checks the button before resuming.
    private bool _resumeAwaitsButtonRelease;
    private string? _rejectNotice;

    public string RejectServoStatus => _rejectNotice ??
        (_rejectSettings.Host.Length == 0 ? "배출 파이 미설정" : $"배출 파이 {_rejectSettings.Host} · 운전 시작 대기");

    internal RejectServoSettings RejectSettings => _rejectSettings;
    private bool RejectCamerasReady => Cam2.CameraReady && Cam2.IsHeightObserving && Cam2.Height.Connection.IsOnline;
    private bool RejectLinkReady => _rejectRun is { } run && run.Ready.IsCompletedSuccessfully && !run.Completion.IsCompleted;

    internal RejectServoSettings PrepareRejectSettings(string host, string key, int delayMs)
    {
        if (Running || _rejectRun is not null || _startingSupplyLine || _startingLoading || _rejectArming || !_rejectStopping.IsCompleted)
            throw new InvalidOperationException("라인을 정지한 뒤 배출 설정을 변경하세요.");
        if (!RejectServoSettings.IsValidDelay(delayMs))
            throw new ArgumentException($"배출 지연은 0~{RejectServoSettings.MaximumDelayMs} ms 범위로 입력하세요.");
        host = host.Trim();
        var settings = new RejectServoSettings(host, delayMs);
        if (host.Length == 0 && key.Length == 0) return settings;
        if (!RejectServoSettings.IsValidHost(host))
            throw new ArgumentException("파이 터미널에 표시된 Wi-Fi IPv4 주소를 입력하세요.");
        if (key.Length > 0) return settings.WithKey(key);
        if (host == _rejectSettings.Host && _rejectSettings.SharedKey() is not null)
            return settings with { ProtectedKey = _rejectSettings.ProtectedKey };
        throw new ArgumentException("파이에 입력한 16자 이상 공유 키를 입력하세요.");
    }

    internal void ConfigureRejectServo(string host, string key, int delayMs)
    {
        var settings = PrepareRejectSettings(host, key, delayMs);
        settings.Save();
        _rejectSettings = settings;
        SetRejectNotice(null);
    }

    private Task StartLineWithRejectServoAsync() => StartOrResumeLineAsync(palletResume: false);

    private async Task StartOrResumeLineAsync(bool palletResume)
    {
        if (!palletResume && (PalletExchangeActive || PalletDispatch.AwaitingReplacement))
        {
            _lineNotice = "팔레트 교체 대기 · CAM3에서 교체 상태를 확인하세요.";
            NotifyLineStatus();
            return;
        }
        if (_lineStopping || (_rejectSettings.Host.Length > 0 &&
            (_rejectArming || !_rejectStopping.IsCompleted || _stopWork is { IsCompleted: false }))) return;
        if (_resumingMainHold) return;
        bool held = Supply.Status?.MainPaused == true;
        if (held && Supply.Status?.OperatorPaused != true)
        {
            _lineNotice = "공급 실린더 왕복과 팔 복귀가 끝난 뒤 시작을 누르세요.";
            NotifyLineStatus();
            return;
        }
        int version = _stopVersion;
        _resumingMainHold = held;
        try { await StartWithCheckedRejectLinkAsync(version, held); }
        finally { if (held) _resumingMainHold = false; }
    }

    private async Task StartWithCheckedRejectLinkAsync(int version, bool held)
    {
        _lineStopCause = null;
        _lineStopIssues = [];
        _lineNotice = null;
        NotifyLineStatus();
        if (_rejectSettings.Host.Length == 0)
        {
            // The reject Pi also reports the e-stop button, so the line never runs without it.
            SetRejectNotice("배출 파이 미설정 · CAM2 → 배출 설정에서 Wi-Fi IP와 공유 키를 저장한 뒤 시작하세요.", line: true);
            return;
        }

        if (held && !RejectLinkReady && !(_rejectRun is null && _resumeAwaitsButtonRelease))
        {
            await StopForEmergencyAsync("일시정지 중 비상정지 감시 연결 끊김", "배출 파이와 공급부 상태를 확인하세요.");
            return;
        }
        if (!await OpenRejectRunAsync()) return;
        if (version != _stopVersion || (held && Supply.Status?.MainPaused != true)) return;
        if (!RejectLinkReady || !CanOperateEquipment || !RejectCamerasReady || _stopWork is { IsCompleted: false })
        {
            if (held) await StopForRejectFailureAsync("재개 전 운전 조건 해제", "카메라와 장비 경보를 확인하세요.");
            else await StopRejectServo();
            return;
        }
        try
        {
            if (held && _rejectRun is { } run)
            {
                await run.SetPausedAsync(false);
                if (version != _stopVersion || Supply.Status?.MainPaused != true || !CanOperateEquipment ||
                    !RejectCamerasReady || !RejectLinkReady) return;
                _rejectCaptureFrom = DateTimeOffset.UtcNow;
                _lastRejectCapture = default;
                _rejectProducts.Clear();
            }
            await StartLineAsync();
        }
        catch (OperationCanceledException) when (held) { }
        catch (Exception ex) when (held)
        {
            _lineNotice = "공급 재개 보류 · " + ex.Message;
            NotifyLineStatus();
        }
        finally
        {
            if (Stopped && held && version == _stopVersion && Supply.Status?.MainPaused == true && _rejectRun is { } monitor)
            {
                _lineStopRequested = true;
                try { await monitor.SetPausedAsync(true); }
                catch (OperationCanceledException) { }
                catch (Exception ex) when (RejectServoRun.IsLinkError(ex))
                { if (ReferenceEquals(monitor, _rejectRun)) await StopForEmergencyAsync("배출 파이 일시정지 확인 실패", ex.Message, button: ex is RejectServoEstopException); }
            }
            else if (Stopped && !_startingSupplyLine) await StopRejectServo();
        }
    }

    private async Task ConfirmEmergencyResetAsync()
    {
        if (_checkingEmergencyReset || _lineStopping || _loggingOut || _closing || !LoggedIn ||
            _rejectArming || !_rejectStopping.IsCompleted || CameraInterlockActive) return;
        int version = _stopVersion;
        if (Supply.PrepareEmergencyReset() is not { } confirm)
        {
            await StopLineAsync("비상정지 위치 확인 실패", "공급팔과 실린더의 정지 상태를 확인하세요.");
            return;
        }
        _checkingEmergencyReset = true;
        try
        {
            // A pressed button no longer blocks the reset. Start checks it again before resuming.
            bool linked = await OpenRejectRunAsync(startPaused: true);
            if (!linked && !_rejectButtonPressed) return;
            if (version != _stopVersion || _closing || _loggingOut || !LoggedIn) return;
            if (!EmergencyWarning || CameraInterlockActive || !RejectCamerasReady || (linked && !RejectLinkReady) || !confirm())
            {
                await StopLineAsync("비상정지 해제 확인 중 장비 상태 변경", "공급팔과 실린더를 확인하세요.");
                return;
            }
            _resumeAwaitsButtonRelease = !linked;
            EmergencyWarning = false;
            Changed();
        }
        finally
        {
            _checkingEmergencyReset = false;
            Changed(nameof(WarningDetail));
        }
    }

    private async Task<bool> OpenRejectRunAsync(bool startPaused = false)
    {
        if (_rejectRun is not null) return !startPaused && RejectLinkReady;
        if (!RejectCamerasReady)
        {
            SetRejectNotice("상단·측면 카메라가 연결된 뒤 시작하세요.", line: true);
            return false;
        }
        _rejectArming = true;
        _rejectButtonPressed = false;
        var run = new RejectServoRun(_rejectSettings, _connectRejectPort, startPaused);
        _rejectRun = run;
        SetRejectNotice("배출 파이 연결 확인 중");
        try
        {
            await run.Ready;
            if (!ReferenceEquals(run, _rejectRun)) return false;
            _ = ObserveRejectLinkAsync(run);
            if (!RejectLinkReady) return false;
            _resumeAwaitsButtonRelease = false;
            _rejectCaptureFrom = DateTimeOffset.UtcNow;
            _lastRejectCapture = default;
            SetRejectNotice(startPaused ? "비상정지 해제 확인 · 서보 출력 정지 · 시작 대기" :
                $"배출 파이 {_rejectSettings.Host} 연결 · {_rejectSettings.DelayMs} ms");
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception error) when (RejectServoRun.IsLinkError(error))
        {
            if (!ReferenceEquals(run, _rejectRun)) return false;
            await StopRejectServo();
            _rejectButtonPressed = error is RejectServoEstopException;
            if (startPaused && !_rejectButtonPressed)
                await StopLineAsync("비상정지 해제 확인 실패", error.Message);
            SetRejectNotice(_rejectButtonPressed
                ? "비상정지 버튼이 눌려 있습니다 · 버튼을 돌려 해제한 뒤 시작하세요."
                : $"배출 파이 연결 실패 · {error.Message}", line: true);
            return false;
        }
        finally
        {
            _rejectArming = false;
        }
    }

    private async Task ObserveRejectLinkAsync(RejectServoRun run)
    {
        try { await run.Completion; }
        catch (Exception error) when (RejectServoRun.IsLinkError(error))
        {
            if (!ReferenceEquals(run, _rejectRun)) return;
            if (error is RejectServoEstopException)
                await StopForEmergencyAsync("비상정지 버튼", "확인을 누르고, 버튼을 돌려 해제한 뒤 시작하세요.", button: true);
            else if (RejectServoRun.IsLinkLost(error))
                // Without the Pi link the e-stop button cannot be seen, so treat it as an emergency stop.
                await StopForEmergencyAsync(error is TimeoutException ? "배출 파이 응답 없음" : "배출 파이 연결 끊김", error.Message);
            else
                await StopForRejectFailureAsync("배출 파이 운전 오류", error.Message);
        }
    }

    private Task StopForEmergencyAsync(string cause, string? detail, bool button = false)
    {
        var mode = button && _startingSupplyLine && !CameraInterlockActive && RejectCamerasReady && Supply.CanHoldOnEmergency
            ? LineStopMode.EmergencyHold : LineStopMode.Abort;
        if (button && mode == LineStopMode.Abort && Supply.Status?.LineRunning == true)
            detail = string.Join(Environment.NewLine, new[] { detail,
                "공급 작업 중단 · 정지 시점의 팔과 실린더 상태를 확인한 뒤 복구하세요." }.OfType<string>());
        bool recordEmergency = Supply.Engaged && Supply.SessionOpen && !Supply.IsSimulation;
        EmergencyWarning = true;
        var stop = StopLineAsync(cause, detail, mode);
        if (detail is not null) SetRejectNotice($"{cause} · {detail}");
        if (recordEmergency) _cam1Telemetry.Fault("ESTOP");
        Changed();
        return stop;
    }

    private Task StopRejectServo()
    {
        if (_rejectRun is not { } run) return _rejectStopping;
        _rejectRun = null;
        run.Stop();
        _rejectProducts.Clear();
        _rejectStopping = FinishRejectStopAsync(run);
        SetRejectNotice("배출 예약 취소 · 운전 시작 대기");
        return _rejectStopping;
    }

    private static async Task FinishRejectStopAsync(RejectServoRun run)
    {
        try { await run.CloseAsync(); }
        catch (Exception error) when (RejectServoRun.IsLinkError(error)) { }
    }

    private void ObserveRejectResults()
    {
        if (_rejectRun is not { } run || _rejectArming || !RejectLinkReady || !Running ||
            _lineStopRequested || !CanOperateEquipment || !RejectCamerasReady) return;
        var ready = Cam2.RecentInspections
            .Where(row => row.HeightSettled && row.CapturedAt >= _rejectCaptureFrom &&
                !string.IsNullOrWhiteSpace(row.ProductId) && !_rejectProducts.Contains(row.ProductId) &&
                row.Verdict is "정상" or "불량")
            .OrderBy(row => row.CapturedAt)
            .ToArray();
        if (ready.Length == 0) return;
        var result = ready[0];
        if (ready.Length > 1 || result.CapturedAt < _lastRejectCapture)
        {
            _ = StopForRejectFailureAsync("배출 판정 순서 오류", "새 판정이 동시에 도착했거나 순서가 바뀌었습니다.");
            return;
        }
        _lastRejectCapture = result.CapturedAt;
        _rejectProducts.Add(result.ProductId);
        string command = result.Verdict == "정상" ? "OK" : "NG";
        TaskCompletionSource? receipt = Cam2.PlacementTrace.Aligned
            ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        run.Schedule(command, receipt);
        if (receipt is not null) Cam2.PlacementTrace.RecordRejectReceipt(result, receipt.Task);
        SetRejectNotice($"{result.ProductId} · {command} · {_rejectSettings.DelayMs} ms 후 전송 예약");
    }

    private void ObserveRejectInterlock()
    {
        if (Supply.Status?.EmergencyPaused == true && (CameraInterlockActive || !RejectCamerasReady))
        {
            _ = StopForRejectFailureAsync("비상정지 중 영상 확인 실패", "공급 작업을 중단했습니다. 카메라와 팔 위치를 확인하세요.");
            return;
        }
        if (_rejectRun is null) return;
        if (!Cam2.CameraReady)
            _ = StopForRejectFailureAsync(Cam2.Connection.IsLost ? "CAM2 상단 영상 끊김" : "CAM2 상단 영상 확인 중",
                Cam2.Detail ?? Cam2.Connection.Status);
        else if (!RejectCamerasReady)
            _ = StopForRejectFailureAsync(Cam2.Height.Connection.IsLost ? "CAM2 측면 영상 끊김" : "CAM2 측면 영상 확인 중",
                Cam2.Height.Status);
        else if (_checkingEmergencyReset && EmergencyWarning && !CameraInterlockActive) return;
        else if (!CanOperateEquipment && MainSupplyPaused)
            _ = StopForRejectFailureAsync("일시정지 중 운전 조건 해제", "카메라와 장비 경보를 확인하세요.");
        else if (!CanOperateEquipment) _ = StopRejectServo();
    }

    private void OnRejectCameraInterrupted()
    {
        if (_rejectRun is not null || Supply.Status?.EmergencyPaused == true)
            _ = StopForRejectFailureAsync("CAM2 측면 영상 끊김", Cam2.Height.Status);
    }

    private Task StopForRejectFailureAsync(string cause, string detail)
    {
        var stop = StopLineAsync(cause, detail);
        SetRejectNotice($"{cause} · {detail}");
        return stop;
    }

    private void SetRejectNotice(string? text, bool line = false)
    {
        _rejectNotice = text;
        Changed(nameof(RejectServoStatus));
        if (!line) return;
        _lineNotice = text;
        NotifyLineStatus();
    }
}
