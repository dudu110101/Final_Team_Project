namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    internal FullPalletDispatch PalletDispatch { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "AgvDispatch"));
    private CancellationTokenSource? _palletDispatch;
    private int? _palletRunToken;

    internal async Task DispatchFullPalletAsync(Action<string> report, CancellationToken operation,
        Func<Func<CancellationToken, Task<Agv1Snapshot>>, int, CancellationToken, Task>? onReturn = null, Action? observeAway = null)
    {
        if (_palletDispatch is not null) return;
        if (_deviceSession is not { } session || _agv1Link is not { } first || !CanStartAgv1 ||
            _agv1Snapshot?.State is not ("idle" or "completed") || _lineStopping)
        {
            report("팔레트 만재 · AGV 1 실차 연결과 출발 대기 상태를 확인하세요.");
            return;
        }
        var second = _agv2Link;
        var priorJob = Fleet[1].LiveReading?.JobId;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(operation, session.Token);
        var token = source.Token;
        _palletDispatch = source;
        bool duplicate = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var accepted = await StartAgv1Async(() =>
            {
                duplicate = !PalletDispatch.TryClaim();
                return !duplicate;
            }, token);
            token.ThrowIfCancellationRequested();
            if (accepted is null)
            {
                report(duplicate ? "이미 출발 요청한 팔레트입니다. 교체 후 빈 팔레트를 확인하세요."
                    : "팔레트 만재 · AGV 1이 새 운행을 시작할 수 없습니다.");
                return;
            }
            _palletRunToken = accepted.Token;
            report("팔레트 만재 · AGV 1 출발 요청 접수, 첫 주행 동작 확인 중");
            await FullPalletDispatch.WaitForDepartureAsync(accepted, ReadFirstAsync,
                () => report("AGV 1 주행 시작 확인 · 3초 후 AGV 2 출발 요청"), token);
            try
            {
                bool sent = await RequestAgv2DriveAsync(true,
                    (link, ct) => VerifySecondAsync(link, accepted.Token, ct), token);
                report(sent ? "AGV 2 출발 요청 접수" : "AGV 2 자동 출발 보류 · 차량 연결과 운행 상태를 확인하세요.");
            }
            catch (Exception ex) when (onReturn is not null && !token.IsCancellationRequested && Agv2ConnectionError(ex))
            {
                report("AGV 2 출발 확인 필요 · " + ex.Message);
            }
            if (onReturn is not null)
            {
                report("팔레트 교체 중 · AGV 1 마지막 마커 정차 대기");
                while (true)
                {
                    await Task.Delay(250, token);
                    var state = await ReadFirstAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (FullPalletDispatch.Docked(state, accepted.Token)) break;
                    FullPalletDispatch.RequireSameRun(state, accepted.Token);
                    if (state.State != "running") throw new InvalidOperationException("AGV 1 운행 중단 · 교체 상태를 확인하세요.");
                }
                await onReturn(ReadFirstAsync, accepted.Token, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            report("팔레트 이송 순서 취소 · 두 차량의 현재 상태를 확인하세요.");
            if (onReturn is not null) throw;
        }
        catch (Exception error) when (Agv1ConnectionError(error) || Agv2ConnectionError(error))
        {
            report($"팔레트 이송 확인 필요 · {error.Message}");
            if (onReturn is not null) throw;
        }
        finally
        {
            _palletRunToken = null;
            _palletDispatch = null;
        }

        async Task<Agv1Snapshot> ReadFirstAsync(CancellationToken ct)
        {
            await _agv1Control.WaitAsync(ct);
            try
            {
                if (!ReferenceEquals(first, _agv1Link) || !_agv1Online)
                    throw new InvalidOperationException("AGV 1 연결이 변경되었습니다.");
                Agv1Snapshot state;
                try { state = await first.ReadAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested && Agv1ConnectionError(ex))
                {
                    MarkAgv1ConnectionLost("AGV 1 교체 운행 응답 미확인");
                    throw;
                }
                ct.ThrowIfCancellationRequested();
                ApplyAgv1(state);
                ct.ThrowIfCancellationRequested();
                if (state.Token == _palletRunToken && state.State == "running" && state.Fault is null && state.Marker is 1 or 2)
                    observeAway?.Invoke();
                return state;
            }
            finally { _agv1Control.Release(); }
        }

        async Task VerifySecondAsync(Agv2BridgeClient link, int expectedRun, CancellationToken ct)
        {
            if (!ReferenceEquals(link, second))
                throw new InvalidOperationException("AGV 2 연결이 변경되었습니다.");
            var ready = await link.ReadAsync(_agv2Journal, _agv2Cursor, ct);
            if (ready.State is not ("idle" or "completed") || ready.JobId != priorJob)
                throw new InvalidOperationException("AGV 2가 출발 대기 상태가 아니거나 다른 운행을 시작했습니다.");
            var firstNow = await ReadFirstAsync(ct);
            ct.ThrowIfCancellationRequested();
            FullPalletDispatch.RequireSameRun(firstNow, expectedRun);
            if (firstNow.State != "running") throw new InvalidOperationException("AGV 1의 주행이 확인되지 않았습니다.");
        }
    }
}
