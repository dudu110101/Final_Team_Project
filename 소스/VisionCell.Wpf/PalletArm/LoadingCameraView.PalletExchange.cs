using System.Diagnostics;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace VisionCell.Wpf.PalletArm;

public partial class LoadingCameraView
{
    private PalletDockReference? _dockReference;
    private bool ExchangePending => _recoveredPalletFull || _station?.PalletDispatch.AwaitingReplacement == true;
    private bool ExchangeActive => _station?.PalletExchangeActive == true;
    private string DockGeometry(BitmapSource frame) => JsonSerializer.Serialize(new
    {
        frame.PixelWidth, frame.PixelHeight, Pallet = _quad, Cells = Enumerable.Range(1, 6).Select(i => _regions[i].Corners.Select(p => new[] { p.X, p.Y }))
    });

    private async Task CaptureStartingPalletAsync(CancellationToken token)
    {
        _dockReference = null;
        SetActionStatus("운전 시작 · CAM3에서 현재 팔레트 위치 확인 중");
        var seated = new PalletDockCapture();
        await CheckDockFramesAsync(frame => seated.Observe(DockGeometry(frame), frame,
            PalletDockReference.SampleRims(frame, _quad)), token, 1, "CAM3 시작 영상에서 팔레트 기준을 확인할 수 없습니다.");
        token.ThrowIfCancellationRequested();
        _dockReference = new PalletDockReference(seated.Geometry!, null, seated.Samples!);
    }

    private bool SixEmpty(BitmapSource frame) => Enumerable.Range(1, 6).All(i => Classify(i, frame) == PalletOccupancy.Empty);

    private async Task CheckDockFramesAsync(Func<BitmapSource, bool> match, CancellationToken token,
        int requiredFrames, string timeoutMessage)
    {
        var last = CurrentFrame();
        var watch = Stopwatch.StartNew();
        int successive = 0;
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(150, token);
            var frame = CurrentFrame() ?? throw new InvalidOperationException("CAM3 영상 수신 중단");
            if (ReferenceEquals(frame, last)) continue;
            last = frame;
            successive = match(frame) ? successive + 1 : 0;
            if (successive == requiredFrames) return;
        }
        throw new InvalidOperationException(timeoutMessage);
    }

    private async Task VerifySeatedAsync(CancellationToken token)
    {
        if (_dockReference is not { Distinguishable: true } reference)
            throw new InvalidOperationException("시작 영상과 이송 중 영상을 구분할 수 없습니다. AGV 정차와 빈 팔레트 위치를 확인하세요.");
        await CheckDockFramesAsync(frame => reference.Matches(DockGeometry(frame), PalletDockReference.SampleRims(frame, _quad)) &&
            SixEmpty(frame), token, 3, "CAM3에서 처음 위치의 빈 팔레트를 확인할 수 없습니다.");
    }

    private async Task HandleFullPalletAsync(StationViewModel station)
    {
        if (station.PalletExchangeActive) return;
        _recoveredPalletFull = true;
        _autoArmed = false;
        if (_view is not { } view) return;
        var expected = _lastLoadingPose?.ToArray();
        string key = Token;
        async Task VerifyRetreat(CancellationToken t)
        {
            t.ThrowIfCancellationRequested();
            if (_view != view || !_connectionRequested || !_connected || !_sensorHealthy || !IsEnabled || Token != key || _poses is not { } poses ||
                expected is null || !Enumerable.Range(1, 6).Any(slot => poses.PlacementIssue(slot) is null &&
                    expected.SequenceEqual(poses.Placement(slot, 2100)[^1].Target)))
                throw new InvalidOperationException("적재팔의 저장된 후퇴 자세를 확인할 수 없습니다.");
            if (!expected.SequenceEqual(await station.PalletArm.CheckAsync(key, t)))
                throw new InvalidOperationException("적재팔의 현재 명령 위치가 후퇴 자세와 다릅니다.");
            t.ThrowIfCancellationRequested();
            _pausedIdlePose = expected;
        }
        void Report(string message)
        {
            if (_view != view) return;
            SetActionStatus(message);
            station.ReportPalletExchange(message);
        }
        var away = new PalletDockCapture();
        if (_dockReference is { } previous) _dockReference = previous with { Absent = null };
        void ObserveAway()
        {
            if (_view != view || _dockReference is not { Absent: null } seated || CurrentFrame() is not { } frame) return;
            string geometry = DockGeometry(frame);
            if (geometry != seated.Geometry || !away.Observe(geometry, frame, PalletDockReference.SampleRims(frame, _quad))) return;
            var candidate = seated with { Absent = away.Samples };
            if (candidate.Distinguishable) _dockReference = candidate;
        }
        try
        {
            await station.ExchangePalletAsync(view.Token, VerifyRetreat, VerifySeatedAsync, () =>
                RecordReplacement(Enumerable.Repeat(PalletOccupancy.Empty, 6).ToArray()), Report, ObserveAway);
        }
        catch (OperationCanceledException) { if (_view == view) Report("팔레트 자동 교체 중단 · 정차와 팔레트 확인 후 수동 재개"); }
        catch (Exception ex) { if (_view == view) Report("팔레트 교체 확인 필요 · " + ex.Message); }
        finally { if (_view == view) RefreshActions(); }
    }

    private void RecordReplacement(PalletOccupancy[] states)
    {
        _station!.PalletDispatch.ConfirmEmpty();
        _recoveredPalletFull = false;
        _localPalletCycle = Guid.NewGuid().ToString("N");
        _lastVerifiedCells = states;
        _station.Cam3Events.IdentifyPallet(null);
        EmitEvent("PALLET_REPLACED", "CONFIRMED", "교체 후 빈 팔레트 확인", "CAMERA");
    }
}
