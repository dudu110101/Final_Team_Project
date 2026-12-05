using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using VisionCell.Wpf.Models;

namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    private sealed record Agv1Credential(string Address, string DeviceId)
    {
        internal Uri Endpoint => new(Address);
        internal void Save() => LoginSecrets.Save("agv1-esp", JsonSerializer.Serialize(this));

        internal static Agv1Credential? Read()
        {
            if (LoginSecrets.Read("agv1-esp") is { } json)
            {
                try
                {
                    var saved = JsonSerializer.Deserialize<Agv1Credential>(json);
                    if (saved is { Address: not null } && !string.IsNullOrWhiteSpace(saved.DeviceId) &&
                        Agv1EspClient.ParseAddress(saved.Address) is { } endpoint)
                        return new(endpoint.AbsoluteUri, saved.DeviceId);
                }
                catch (JsonException) { }
            }
            return Agv1EspClient.ParseAddress(LoginSecrets.Read("agv1-esp-address") ?? "") is { } previous
                ? new(previous.AbsoluteUri, "AGV1") : null;
        }

        // A previous release used a Raspberry Pi bridge. Its server ID remains meaningful for the ESP.
        internal static string? ReadPreviousDeviceId()
        {
            if (LoginSecrets.Read("agv1-fixed") is not { } json) return null;
            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.TryGetProperty("DeviceId", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
            }
            catch (JsonException) { return null; }
        }
    }

    private readonly SemaphoreSlim _agvSettings = new(1, 1);
    private string _agv1DeviceId = ReadAgv1ConnectionSettings().DeviceId;
    private readonly SemaphoreSlim _agv1Control = new(1, 1);
    private Agv1EspClient? _agv1Link;
    private Agv1Snapshot? _agv1Snapshot;
    private bool _agv1Online, _agv1SendingStart, _agv1SendingStop, _agv1MotionPossible;
    private string _agv1Notice = "";

    public string Agv1Notice => _agv1Notice;
    public bool CanStartAgv1 => CanOperateEquipment && _agv1Link is not null && _agv1Online &&
        _agv1Snapshot?.CanStart == true && !_agv1SendingStart && !_agv1SendingStop && !_agv1MotionPossible;
    public bool CanStopAgv1 => LoggedIn && !_closing && !_loggingOut && _agv1Link is not null &&
        !_agv1SendingStop && (_agv1SendingStart || _agv1MotionPossible);

    internal static (string Address, string DeviceId) ReadAgv1ConnectionSettings()
    {
        var saved = Agv1Credential.Read();
        return (saved?.Address ?? "192.168.1.38", saved?.DeviceId ?? Agv1Credential.ReadPreviousDeviceId() ?? "AGV1");
    }

    internal async Task SetAgv1ConnectionAsync(string address, string deviceId)
    {
        var endpoint = Agv1EspClient.ParseAddress(address) ??
            throw new InvalidDataException("ESP-01 IP 주소 또는 HTTP URL을 입력하세요.");
        deviceId = deviceId.Trim();
        if (deviceId.Length == 0) throw new InvalidDataException("중앙 서버에 등록된 AGV 1 장비 ID를 입력하세요.");
        await _agvSettings.WaitAsync();
        try
        {
            var (otherEndpoint, otherId) = ReadAgv2ConnectionSettings();
            CheckAgvIdentity(endpoint, deviceId, otherEndpoint, otherId ?? "AGV2");
            var settings = new Agv1Credential(endpoint.AbsoluteUri, deviceId);
            if (DeviceCommunicationEnabled) await ConnectAgv1Async(settings);
            else { settings.Save(); _agv1DeviceId = deviceId; }
        }
        finally { _agvSettings.Release(); }
    }


    private void StartSavedAgv1Connection()
    {
        if (Agv1Credential.Read() is not { } saved || _agv1Link is not null) return;
        _agv1DeviceId = saved.DeviceId;
        _agv1Link = new(saved.Endpoint);
        _agv1EventRecorder.ResetObservation();
        Fleet[0].EnableAgv1Live(reset: false);
        SetAgv1Notice("ESP-01 응답 확인 중");
        _ = PollAgv1Async();
    }

    private async Task ConnectAgv1Async(Agv1Credential settings)
    {
        Uri endpoint = settings.Endpoint;
        if (!DeviceCommunicationEnabled || _deviceSession is not { } session)
            throw new InvalidOperationException("로그인한 후 AGV 1에 연결하세요.");
        var cancellation = session.Token;
        await _agv1Control.WaitAsync(cancellation);
        try
        {
            var previous = _agv1Link;
            if (previous is not null && (previous.Address != endpoint || _agv1DeviceId != settings.DeviceId) &&
                (_agv1MotionPossible || _agv1SendingStart || _agv1SendingStop))
                throw new InvalidOperationException("AGV 1 일시정지를 확인한 후 주소를 변경하세요.");

            var candidate = new Agv1EspClient(endpoint);
            try
            {
                var status = await candidate.ReadAsync(cancellation);
                cancellation.ThrowIfCancellationRequested();
                bool changed = previous?.Address != endpoint || _agv1DeviceId != settings.DeviceId;
                settings.Save();
                if (previous is not null) _palletDispatch?.Cancel();
                _agv1DeviceId = settings.DeviceId;
                _agv1Link = candidate;
                if (changed) _agv1EventRecorder.ResetObservation();
                Fleet[0].EnableAgv1Live(reset: changed);
                ApplyAgv1(status);
            }
            catch
            {
                if (!ReferenceEquals(_agv1Link, candidate)) candidate.Dispose();
                throw;
            }
            previous?.Dispose();
        }
        finally { _agv1Control.Release(); }
    }

    private async Task PollAgv1Async()
    {
        if (_palletDispatch is not null || !DeviceCommunicationEnabled || _deviceSession is not { } session ||
            _agv1Link is not { } link || !_agv1Control.Wait(0)) return;
        var cancellation = session.Token;
        try
        {
            var status = await link.ReadAsync(cancellation);
            if (!cancellation.IsCancellationRequested) ApplyAgv1(status);
        }
        catch (Exception error) when (Agv1ConnectionError(error))
        {
            if (!cancellation.IsCancellationRequested) MarkAgv1ConnectionLost("ESP-01 응답 없음");
        }
        finally { _agv1Control.Release(); }
    }

    private void ApplyAgv1(Agv1Snapshot snapshot)
    {
        if (_palletRunToken is int run && (run != snapshot.Token || (!snapshot.Active && !FullPalletDispatch.Docked(snapshot, run)) || snapshot.Fault is not null))
            _palletDispatch?.Cancel();
        _agv1Snapshot = snapshot;
        _agv1Online = true;
        _agv1MotionPossible = snapshot.Active;
        _agv1EventRecorder.Observe(snapshot, DateTimeOffset.Now, _agv1DeviceId);
        Fleet[0].ApplyAgv1(snapshot);
        SetAgv1Notice(snapshot.Fault == "line_lost" ? "AGV 1 라인 이탈 · 차량 위치를 확인하세요." : "");
    }

    private void MarkAgv1ConnectionLost(string message)
    {
        _palletDispatch?.Cancel();
        _agv1Online = false;
        Fleet[0].LoseAgv1Connection();
        SetAgv1Notice(message);
    }

    private void SetAgv1Notice(string message)
    {
        _agv1Notice = message;
        Changed(nameof(Agv1Notice));
        NotifyAgv1Controls();
        Changed(nameof(Footer));
    }

    private void NotifyAgv1Controls()
    {
        Changed(nameof(CanStartAgv1));
        Changed(nameof(CanStopAgv1));
    }

    private async Task<Agv1Snapshot?> StartAgv1Async(Func<bool>? claimPallet = null, CancellationToken dispatch = default)
    {
        if (!CanStartAgv1 || _deviceSession is not { } session || _agv1Link is null) return null;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(session.Token, dispatch);
        var cancellation = source.Token;
        _agv1SendingStart = true;
        SetAgv1Notice("AGV 1 시작 요청 중");
        try
        {
            await _agv1Control.WaitAsync(cancellation);
            try
            {
                if (!CanOperateEquipment || _agv1SendingStop || _stopWork is { IsCompleted: false } ||
                    _agv1Link is not { } link) return null;
                var ready = await link.ReadAsync(cancellation);
                ApplyAgv1(ready);
                cancellation.ThrowIfCancellationRequested();
                if (!ready.CanStart || !CanOperateEquipment || _agv1SendingStop || _stopWork is { IsCompleted: false }) return null;
                if (claimPallet is not null && (ready.State is not ("idle" or "completed") ||
                    ready.Fault is not null || !claimPallet())) return null;

                _agv1MotionPossible = true;
                var answer = await link.DriveAsync(true, ready.Token, cancellation);
                if (!answer.Active) throw new InvalidDataException("AGV 1 시작 응답을 확인하세요.");
                ApplyAgv1(answer);
                return answer;
            }
            finally { _agv1Control.Release(); }
        }
        catch (Exception error) when (Agv1ConnectionError(error))
        {
            if (!cancellation.IsCancellationRequested)
            {
                MarkAgv1ConnectionLost(_agv1MotionPossible ? "AGV 1 시작 응답 미확인 · 차량 상태를 확인하세요."
                    : "AGV 1 시작 요청 실패 · ESP-01 연결을 확인하세요.");
            }
            if (claimPallet is not null) throw;
            return null;
        }
        finally
        {
            _agv1SendingStart = false;
            SetAgv1Notice(_agv1Notice == "AGV 1 시작 요청 중" ? "" : _agv1Notice);
        }
    }

    private Task _agv1StopWork = Task.CompletedTask;

    private Task StopAgv1Async()
    {
        _palletDispatch?.Cancel();
        if (_agv1SendingStop) return _agv1StopWork;
        if (_agv1Link is null) return Task.CompletedTask;
        return _agv1StopWork = PauseAgv1Async();
    }

    private async Task PauseAgv1Async()
    {
        _agv1SendingStop = true;
        SetAgv1Notice("AGV 1 일시정지 요청 중");
        await _agv1Control.WaitAsync();
        try
        {
            if (_agv1Link is not { } link)
            {
                SetAgv1Notice("");
                return;
            }

            if (!_agv1MotionPossible && !_agv1SendingStart && !_agv1Online)
            {
                SetAgv1Notice("ESP-01 응답 확인 전");
                return;
            }
            var latest = _agv1Snapshot ?? await link.ReadAsync(CancellationToken.None);
            Agv1Snapshot answer;
            try { answer = await link.DriveAsync(false, latest.Token, CancellationToken.None); }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden)
            {
                latest = await link.ReadAsync(CancellationToken.None);
                answer = latest.Active ? await link.DriveAsync(false, latest.Token, CancellationToken.None) : latest;
            }
            if (answer.Active) throw new InvalidDataException("AGV 1이 일시정지 상태를 보내지 않았습니다.");
            ApplyAgv1(answer);
        }
        catch (Exception error) when (Agv1ConnectionError(error))
        {
            MarkAgv1ConnectionLost("AGV 1 일시정지 미확인 · 차량에서 정지를 확인하세요.");
            throw new InvalidOperationException(Agv1Notice, error);
        }
        finally
        {
            _agv1Control.Release();
            _agv1SendingStop = false;
            SetAgv1Notice(_agv1Notice);
        }
    }

    private async Task PauseAgv1FromScreenAsync()
    {
        try { await StopAgv1Async(); }
        catch (InvalidOperationException) { /* The detail panel shows the unconfirmed stop. */ }
    }

    private void ReleaseAgv1Connection()
    {
        _agv1Link?.Dispose();
        _agv1Link = null;
        _agv1Snapshot = null;
        _agv1EventRecorder.ResetObservation();
        _agv1MotionPossible = false;
        _agv1Online = false;
        if (Fleet[0].IsLive) MarkAgv1ConnectionLost("로그인 후 연결");
    }

    internal static bool Agv1ConnectionError(Exception error) =>
        error is InvalidDataException or IOException or UnauthorizedAccessException or CryptographicException or
            HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException;
}
