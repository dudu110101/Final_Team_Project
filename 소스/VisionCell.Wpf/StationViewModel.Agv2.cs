using System.IO;
using System.ComponentModel;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Input;

namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    private readonly SemaphoreSlim _agv2Control = new(1, 1);
    private readonly CancellationTokenSource _agv2Lifetime = new();
    private Agv2BridgeClient? _agv2Link;
    private string? _agv2Journal;
    private (string Address, string DeviceId, string Journal, long Cursor)? _lastAgv2Delivery;
    private long _agv2Cursor;
    private bool _agv2Polling, _agv2Sending, _agv2Starting;
    private bool _agv2TimingsWritable, _agv2SavingTimings;
    private long _agv2TimingRevision;
    private Agv2Timings? _agv2Timings;
    private string _agv2TimingsNotice = "AGV 2 연결 후 설정할 수 있습니다.";
    private string _agv2Notice = "로그인 후 연결";
    private string _agv2RecordNotice = "중앙 서버 연결 후 운행 이력 전송";

    public string Agv2Notice => _agv2Notice;
    public string Agv2RecordNotice => _agv2RecordNotice;
    public IReadOnlyList<Agv2TimingRow> Agv2TimingRows { get; } =
        [new("설비 출발"), new("하차 후"), new("빈 팔레트 픽업 후")];
    public IReadOnlyList<Agv2ForkAngleRow> Agv2ForkAngleRows { get; } =
        [new("설비 출발"), new("불량 적재대에 내려놓기"), new("빈 팔레트 들기"), new("설비에 내려놓기")];
    public ICommand SaveAgv2TimingsCommand { get; }
    public bool CanEditAgv2Timings => _agv2TimingsWritable && !_agv2SavingTimings;
    public bool CanEditAgv2ForkAngles => CanEditAgv2Timings && _agv2Timings?.ForkAngles is not null;
    public string Agv2TimingsNotice => _agv2TimingsNotice;

    private async Task ConnectAgv2Async(Agv2Credential credential, bool onlyIfDisconnected = false)
    {
        if (!DeviceCommunicationEnabled || _deviceSession is not { } session)
        {
            if (onlyIfDisconnected) return;
            throw new InvalidOperationException("다시 로그인한 후 AGV 2 연결을 확인하세요.");
        }
        var cancellation = session.Token;
        await _agv2Control.WaitAsync(cancellation);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (onlyIfDisconnected && _agv2Link != null) return;
            if (_agv2Link is { } current && current.Address != credential.Endpoint &&
                (_agv2Starting || Fleet[1].IsRunning))
                throw new InvalidOperationException("AGV 2를 정지한 뒤 주소를 변경하세요.");
            var candidate = new Agv2BridgeClient(credential.Endpoint, credential.Token, credential.DeviceId);
            Agv2Snapshot snapshot;
            try
            {
                snapshot = await candidate.ReadAsync(null, 0, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (_agv2Link is { } live && live.Address != candidate.Address &&
                    (_agv2Starting || Fleet[1].IsRunning))
                    throw new InvalidOperationException("AGV 2를 정지한 뒤 주소를 변경하세요.");
                if (!onlyIfDisconnected) credential.Save();
            }
            catch { candidate.Dispose(); throw; }
            if (_agv2Link is { } previous && (previous.Address != candidate.Address || previous.DeviceId != candidate.DeviceId))
                ClearAssistantAgvHistory();
            _agv2Link?.Dispose();
            if (_agv2Link is not null) _palletDispatch?.Cancel();
            _agv2Link = candidate;
            _agv2ReportingId = candidate.DeviceId;
            Fleet[1].ResetLive();
            SetAgv2TimingsNotice(snapshot.Timings switch
            {
                null => "라파 중계를 업데이트하면 주행 설정을 저장할 수 있습니다.",
                { ForkAngles: null } => "라파 중계를 업데이트하면 지게 각도를 설정할 수 있습니다.",
                _ => "정지 상태에서 저장하면 다음 출발부터 적용됩니다."
            });
            ApplyAgv2(snapshot);
        }
        finally { _agv2Control.Release(); }
    }

    private void ApplyAgv2(Agv2Snapshot snapshot, bool applyTimings = true)
    {
        _agv2Journal = snapshot.JournalId;
        _agv2Cursor = snapshot.Cursor;
        if (_lastAgv2Delivery is { } delivery && delivery.DeviceId == _agv2Link?.DeviceId && delivery.Journal == snapshot.JournalId)
            _lastAgv2Delivery = (delivery.Address, delivery.DeviceId, delivery.Journal, Math.Max(delivery.Cursor, snapshot.Cursor));
        Fleet[1].ApplyLive(snapshot);
        if (applyTimings)
        {
            LoadAgv2Timings(snapshot.Timings);
            SetAgv2TimingsWritable(snapshot.CanChangeTimings);
        }
        Changed(nameof(Footer));
        SetAgv2Notice(snapshot.Detail ?? "라파 응답 수신 중");
        ObserveAssistantAgv2(snapshot);
    }

    private async Task PollAgv2Async()
    {
        if (_agv2Polling || !DeviceCommunicationEnabled || _agv2Link is not { } link) return;
        _agv2Polling = true;
        var timingRevision = _agv2TimingRevision;
        try
        {
            var snapshot = await link.ReadAsync(_agv2Journal, _agv2Cursor, _agv2Lifetime.Token);
            if (ReferenceEquals(link, _agv2Link) &&
                (_agv2Journal != snapshot.JournalId || snapshot.Cursor >= _agv2Cursor))
                ApplyAgv2(snapshot, timingRevision == _agv2TimingRevision);
        }
        catch (Exception error) when (Agv2ConnectionError(error))
        {
            if (ReferenceEquals(link, _agv2Link) && !_closing)
            {
                Fleet[1].LoseLiveConnection();
                if (!PalletExchangeActive) _palletDispatch?.Cancel();
                SetAgv2TimingsWritable(false);
                Changed(nameof(Footer));
                SetAgv2Notice("라파 응답 확인 필요 · " + error.Message);
            }
        }
        finally { _agv2Polling = false; }
    }

    private void LoadAgv2Timings(Agv2Timings? timings)
    {
        if (_agv2Timings == timings) return;
        _agv2Timings = timings;
        Agv2TimingRows[0].Load(timings?.StartReverse, timings?.StartTurn);
        Agv2TimingRows[1].Load(timings?.UnloadReverse, timings?.UnloadTurn);
        Agv2TimingRows[2].Load(timings?.PickupReverse, timings?.PickupTurn);
        var angles = timings?.ForkAngles;
        Agv2ForkAngleRows[0].Load(angles?.Departure);
        Agv2ForkAngleRows[1].Load(angles?.Unload);
        Agv2ForkAngleRows[2].Load(angles?.Pickup);
        Agv2ForkAngleRows[3].Load(angles?.Home);
        Changed(nameof(CanEditAgv2ForkAngles));
    }

    private void SetAgv2TimingsWritable(bool writable)
    {
        if (_agv2TimingsWritable == writable) return;
        _agv2TimingsWritable = writable;
        Agv2SettingsAvailabilityChanged();
    }

    private void Agv2SettingsAvailabilityChanged()
    {
        Changed(nameof(CanEditAgv2Timings));
        Changed(nameof(CanEditAgv2ForkAngles));
    }

    private void SetAgv2TimingsNotice(string notice)
    {
        _agv2TimingsNotice = notice;
        Changed(nameof(Agv2TimingsNotice));
    }

    private async Task SaveAgv2TimingsAsync()
    {
        if (!CanEditAgv2Timings || _agv2Link is not { } link) return;
        var values = new List<double>(6);
        foreach (var row in Agv2TimingRows)
        {
            foreach (var text in new[] { row.Reverse, row.Turn })
            {
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                    !double.IsFinite(value) || value is < 0.1 or > 10)
                {
                    SetAgv2TimingsNotice("각 시간은 0.10~10.00초로 입력하세요.");
                    return;
                }
                values.Add(value);
            }
        }
        Agv2ForkAngles? angles = null;
        if (CanEditAgv2ForkAngles)
        {
            var degrees = new List<int>(4);
            foreach (var row in Agv2ForkAngleRows)
            {
                if (!int.TryParse(row.Angle, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ||
                    value is < 90 or > 120)
                {
                    SetAgv2TimingsNotice("지게 각도는 90~120°의 정수로 입력하세요.");
                    return;
                }
                degrees.Add(value);
            }
            angles = new Agv2ForkAngles(degrees[0], degrees[1], degrees[2], degrees[3]);
            if (Math.Min(angles.Departure, angles.Pickup) <= Math.Max(angles.Unload, angles.Home))
            {
                SetAgv2TimingsNotice("출발·픽업 각도는 두 하차 각도보다 높아야 합니다.");
                return;
            }
        }
        _agv2SavingTimings = true;
        Agv2SettingsAvailabilityChanged();
        try
        {
            var token = _agv2Lifetime.Token;
            await _agv2Control.WaitAsync(token);
            try
            {
                if (_closing || !_agv2TimingsWritable || !ReferenceEquals(link, _agv2Link)) return;
                var requested = new Agv2Timings(values[0], values[1], values[2], values[3], values[4], values[5], angles);
                ++_agv2TimingRevision;
                var saved = await link.SaveTimingsAsync(requested, token);
                ++_agv2TimingRevision;
                LoadAgv2Timings(saved);
                SetAgv2TimingsNotice(angles is null
                    ? "시간 저장됨 · 지게 각도 설정은 라파 중계 업데이트 필요"
                    : "라파에 저장됨 · 다음 출발부터 적용");
            }
            finally { _agv2Control.Release(); }
        }
        catch (Exception error) when (Agv2ConnectionError(error))
        {
            if (!_closing) SetAgv2TimingsNotice($"저장 확인 필요 · {error.Message}");
        }
        finally
        {
            _agv2SavingTimings = false;
            Agv2SettingsAvailabilityChanged();
        }
    }

    private async Task<bool> RequestAgv2DriveAsync(bool start,
        Func<Agv2BridgeClient, CancellationToken, Task>? verifyDispatch = null, CancellationToken dispatch = default)
    {
        if (start && (_agv2Starting || Fleet[1].IsRunning || !CanOperateEquipment)) return false;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_agv2Lifetime.Token, dispatch);
        var token = source.Token;
        if (start) _agv2Starting = true;
        try
        {
            if (start)
            {
                await _agv2Control.WaitAsync(token);
                try
                {
                    if (!CanOperateEquipment || _agv2Link is not { } link ||
                        (verifyDispatch is null && !Fleet[1].IsOnline)) return false;
                    if (verifyDispatch is not null) await verifyDispatch(link, token);
                    token.ThrowIfCancellationRequested();
                    if (!CanOperateEquipment) return false;
                    await link.RequestAsync(true, token);
                    SetAgv2Notice("출발 요청 접수 · 라파 응답 확인 중");
                }
                finally { _agv2Control.Release(); }
                await PollAgv2Async();
            }
            else await StopAgv2Async();
            return true;
        }
        catch (Exception error) when (Agv2ConnectionError(error))
        {
            SetAgv2Notice((start ? "출발 요청 확인 필요 · " : "정지 확인 필요 · ") + error.Message);
            if (verifyDispatch is not null) throw;
            return false;
        }
        finally { if (start) _agv2Starting = false; }
    }

    private async Task StopAgv2Async()
    {
        _palletDispatch?.Cancel();
        if (_agv2Link is null) return;
        await _agv2Control.WaitAsync(_agv2Lifetime.Token);
        try
        {
            if (_agv2Link is not { } link) return;
            var token = _agv2Lifetime.Token;
            await link.RequestAsync(false, token);
            SetAgv2Notice("정지 요청 접수 · 모터 정지 명령 확인 중");
            for (int retry = 0; retry < 15; retry++)
            {
                var snapshot = await link.ReadAsync(_agv2Journal, _agv2Cursor, token);
                if (_agv2Journal != snapshot.JournalId || snapshot.Cursor >= _agv2Cursor)
                    ApplyAgv2(snapshot);
                if (snapshot.State == "idle" || (!snapshot.Active && snapshot.MotorStopped == true))
                    return;
                if (snapshot.State == "fault") break;
                await Task.Delay(300, token);
            }
            throw new InvalidOperationException("라파에서 모터 정지 명령을 확인할 수 없습니다.");
        }
        finally { _agv2Control.Release(); }
    }

    internal async Task ForwardAgv2EventsAsync(CentralServerClient server, ServerDevice[] devices, CancellationToken token)
    {
        if (_agv2Sending || !DeviceCommunicationEnabled || _agv2Link is not { } link || token.IsCancellationRequested) return;
        if (!ServerDevice.IsRegistered(devices, link.DeviceId, "AGV"))
        {
            SetAgv2RecordNotice($"{link.DeviceId} (AGV) 미확인 · 서버_최초장비등록.ps1에서 장비 등록을 확인하세요.");
            return;
        }
        _agv2Sending = true;
        try
        {
            if (_agv2Journal is not { } journal) return;
            _lastAgv2Delivery = (server.ServerAddress, link.DeviceId, journal, _agv2Cursor);
            string notice = await Agv2WorkDelivery.ForwardAsync(server, link.DeviceId, journal,
                (source, cursor, ct) => link.ReadAsync(source, cursor, ct), token);
            if (ReferenceEquals(link, _agv2Link) && !_closing) SetAgv2RecordNotice(notice);
        }
        catch (Exception error) when (Agv2ConnectionError(error))
        {
            if (!token.IsCancellationRequested && !_closing)
                SetAgv2RecordNotice("서버 전송 대기 · 라파에 이력 보관");
        }
        finally { _agv2Sending = false; }
    }

    // Real-time position for the server: called from the 2-second server sync. Only while the AGV 2 Raspberry Pi really answers
    // When the Pi stops answering, report the lost connection to the server.
    private bool _agv2LiveSending;
    private string? _agv2ReportingId;
    internal string Agv2LiveNotice { get; private set; } = "라파·서버 연결 대기";
    internal async Task SendAgv2LiveAsync(CentralServerClient server, ServerDevice[] devices, CancellationToken token)
    {
        if (_agv2LiveSending || !DeviceCommunicationEnabled || _agv2ReportingId is not { } id || token.IsCancellationRequested) return;
        if (!ServerDevice.IsRegistered(devices, id, "AGV"))
        {
            Agv2LiveNotice = $"{id} 서버 장비 등록 대기";
            return;
        }
        _agv2LiveSending = true;
        try
        {
            var report = Fleet[1].LiveReport();
            if (await server.SendAgv2LiveAsync(id, report, token) && _agv2ReportingId == id)
                Agv2LiveNotice = $"{(report is null ? "오프라인" : "실시간 상태")} 서버 수신 확인 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception error) when (Agv2ConnectionError(error))
        {
            if (!token.IsCancellationRequested && _agv2ReportingId == id)
                Agv2LiveNotice = error is HttpRequestException { StatusCode: { } code }
                    ? $"실시간 상태 전송 미확인 · 서버 응답 HTTP {(int)code}"
                    : "실시간 상태 전송 미확인 · 다음 조회에서 재시도";
        }
        finally { _agv2LiveSending = false; }
    }

    private void SetAgv2Notice(string notice)
    {
        if (notice == _agv2Notice) return;
        _agv2Notice = notice;
        Changed(nameof(Agv2Notice));
    }

    private void SetAgv2RecordNotice(string notice)
    {
        if (notice == _agv2RecordNotice) return;
        _agv2RecordNotice = notice;
        Changed(nameof(Agv2RecordNotice));
    }

    private static bool Agv2ConnectionError(Exception error) => error is
        HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or OperationCanceledException;

    private async Task FinishAgv2Async(Func<Agv2BridgeClient, string, long, CancellationToken, Task>? flush)
    {
        _agv2Lifetime.Cancel();
        using var link = _agv2Link;
        _agv2Link = null;
        if (flush is null) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            if (link is not null && _agv2Journal is { } journal) await flush(link, journal, _agv2Cursor, limit.Token);
            else if (_lastAgv2Delivery is { } saved)
                Agv2WorkDelivery.RememberOutstanding(saved.Address, saved.DeviceId, saved.Journal, saved.Cursor);
        }
        catch (Exception error) when (Agv2ConnectionError(error))
        { SetAgv2RecordNotice("미전송 운행 이력 라파 보관 · 다음 연결에서 재전송"); }
    }
}

public sealed class Agv2ForkAngleRow(string stage) : INotifyPropertyChanged
{
    public string Stage { get; } = stage;
    public string Angle { get; set; } = "";

    internal void Load(int? angle)
    {
        Angle = angle?.ToString(CultureInfo.InvariantCulture) ?? "";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Angle)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class Agv2TimingRow(string stage) : INotifyPropertyChanged
{
    public string Stage { get; } = stage;
    public string Reverse { get; set; } = "";
    public string Turn { get; set; } = "";

    internal void Load(double? reverse, double? turn)
    {
        Reverse = reverse?.ToString("0.00#########", CultureInfo.InvariantCulture) ?? "";
        Turn = turn?.ToString("0.00#########", CultureInfo.InvariantCulture) ?? "";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
