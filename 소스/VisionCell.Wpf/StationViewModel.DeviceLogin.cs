using System.IO;
using System.Text.Json;

namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    private CancellationTokenSource? _deviceSession;
    internal bool DeviceCommunicationEnabled => LoggedIn && !_loggingOut && !_closing;
    internal event Action? DeviceSessionEnded;

    internal void StartDeviceConnections()
    {
        if (!DeviceCommunicationEnabled || _deviceSession is not null) return;
        _deviceSession = new CancellationTokenSource();
        _ = LoadCam2StatisticsAsync();
        _ = ConnectSavedSupplyAsync(_deviceSession.Token);
        StartSavedAgv1Connection();
        _ = ConnectSavedAgv2Async(_deviceSession.Token);
    }

    private async Task ConnectSavedSupplyAsync(CancellationToken session)
    {
        try
        {
            await Supply.LoadAsync();
            if (session.IsCancellationRequested || !Supply.CanConnect) return;
            var token = Supply.TokenForEndpoint;
            if (token.Length == 0)
            {
                Supply.Report("CAM1 연결 설정에서 공급부 Pi 토큰을 한 번 등록하세요.", warning: true);
                return;
            }
            await Supply.ConnectAsync(token, session);
        }
        catch (Exception error)
        {
            if (!session.IsCancellationRequested) Supply.Report("CAM1 연결 실패 · " + error.Message, warning: true);
        }
    }

    private async Task ConnectSavedAgv2Async(CancellationToken session)
    {
        while (!session.IsCancellationRequested && _agv2Link == null)
        {
            try
            {
                var credential = Agv2Credential.Read();
                if (credential is null)
                {
                    SetAgv2Notice("AGV 2 연결에서 라파 토큰을 한 번 등록하세요.");
                }
                else
                {
                    _agv2ReportingId = credential.DeviceId;
                    if (!Fleet[1].IsLive) Fleet[1].ResetLive();
                    await ConnectAgv2Async(credential, onlyIfDisconnected: true);
                    return;
                }
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested) { return; }
            catch (Exception error) when (Agv2ConnectionError(error))
            {
                if (!session.IsCancellationRequested)
                    SetAgv2Notice("AGV 2 연결 대기 · 자동 재확인 · " + error.Message);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), session); }
            catch (OperationCanceledException) when (session.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private sealed record Agv2Credential(string Token, string DeviceId, string? Address = null)
    {
        internal Uri Endpoint => Agv2BridgeClient.ParseAddress(Address ?? "") ?? Agv2BridgeClient.DefaultAddress;

        internal void Save() => LoginSecrets.Save("agv2-fixed", JsonSerializer.Serialize(this));

        internal static Agv2Credential? Read()
        {
            var saved = LoginSecrets.Read("agv2-fixed");
            if (saved is null) return null;
            try
            {
                var result = JsonSerializer.Deserialize<Agv2Credential>(saved);
                return result is { Token.Length: >= 32 } && !string.IsNullOrWhiteSpace(result.DeviceId) ? result : null;
            }
            catch (JsonException) { return null; }
        }
    }

    internal static (Uri Address, string? DeviceId) ReadAgv2ConnectionSettings()
    {
        var saved = Agv2Credential.Read();
        return (saved?.Endpoint ?? Agv2BridgeClient.DefaultAddress, saved?.DeviceId);
    }

    internal async Task SetAgv2CredentialAsync(string address, string token, string deviceId)
    {
        var endpoint = Agv2BridgeClient.ParseAddress(address) ??
            throw new InvalidDataException("라파 IP 주소를 입력하세요. 예: 192.168.1.16 또는 192.168.1.16:8092");
        await _agvSettings.WaitAsync();
        try
        {
            if (token.Length == 0) token = Agv2Credential.Read()?.Token ?? "";
            ValidateAgvCredential(token, deviceId);
            var (otherAddress, otherId) = ReadAgv1ConnectionSettings();
            CheckAgvIdentity(endpoint, deviceId, Agv1EspClient.ParseAddress(otherAddress)!, otherId);
            var credential = new Agv2Credential(token, deviceId, endpoint.AbsoluteUri);
            if (DeviceCommunicationEnabled) await ConnectAgv2Async(credential);
            else credential.Save();
        }
        finally { _agvSettings.Release(); }
    }

    private static void ValidateAgvCredential(string token, string deviceId)
    {
        if (token.Length < 32 || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ||
            string.IsNullOrWhiteSpace(deviceId))
            throw new InvalidDataException("라파에서 확인한 연결 토큰과 중앙 서버의 AGV 장비 ID를 입력하세요.");
    }

    internal static void CheckAgvIdentity(Uri endpoint, string deviceId, Uri other, string otherDeviceId)
    {
        if (endpoint == other || string.Equals(deviceId, otherDeviceId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("AGV 1과 AGV 2에 서로 다른 주소와 장비 ID를 지정하세요.");
    }

    private void ReleaseDeviceSession()
    {
        _deviceSession?.Cancel();
        _deviceSession?.Dispose();
        _deviceSession = null;
        DeviceSessionEnded?.Invoke();
        ReleaseAgv1Connection();
        _agv2Link?.Dispose();
        _agv2Link = null;
        _agv2ReportingId = null;
        Agv2LiveNotice = "라파·서버 연결 대기";
        _agv2Journal = null;
        _agv2Cursor = 0;
        if (Fleet[1].IsLive) Fleet[1].LoseLiveConnection();
        SetAgv2TimingsWritable(false);
        SetAgv2Notice("로그인 후 연결");
    }
}
