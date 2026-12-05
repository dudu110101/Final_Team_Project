using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace VisionCell.Wpf;

internal sealed record ServerAccount(string UserId, string Username, string Role);
internal sealed record FingerprintSlot(int RegistrationId, string? CurrentDeviceId, int? CurrentRegistrationId);

// 중앙 서버 V5의 지문 API. 지문 로그인 토큰은 아이디·비밀번호 로그인 토큰과 같게 쓰입니다.
internal sealed partial class CentralServerClient
{
    internal async Task<ServerSession> FingerprintLoginAsync(string deviceId, string secret, int slot, CancellationToken cancellation)
    {
        using var response = await _http.PostAsJsonAsync("auth/fingerprint",
            new { DeviceId = deviceId, DeviceSecret = secret, RegistrationId = slot }, Json, cancellation);
        var session = await ReadAsync<ServerSession>(response, cancellation);
        if (string.IsNullOrWhiteSpace(session.AccessToken))
            throw new InvalidDataException("서버 로그인 응답에 세션 토큰이 없습니다.");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return session;
    }

    internal Task<ServerAccount> ReadAccountAsync(CancellationToken cancellation) =>
        GetAsync<ServerAccount>("auth/me", cancellation);

    // 설정 창에서 장치 비밀값이 서버와 맞는지 확인할 때만 씁니다(읽기 전용).
    internal async Task<FingerprintSlot> FingerprintSlotAsync(string deviceId, string secret, int? startFrom, CancellationToken cancellation)
    {
        var body = new Dictionary<string, object> { ["device_id"] = deviceId, ["device_secret"] = secret };
        if (startFrom is { } start) body["start_from"] = start;
        using var response = await _http.PostAsJsonAsync("auth/me/fingerprint/slot", body, cancellation);
        await ThrowIfSecretRejectedAsync(response, cancellation);
        return await ReadAsync<FingerprintSlot>(response, cancellation);
    }

    // 이 요청의 401은 "로그인이 끊김"과 "장치 비밀값이 틀림" 두 가지입니다. 내 정보가 조회되면 비밀값 문제입니다.
    private async Task ThrowIfSecretRejectedAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.StatusCode != HttpStatusCode.Unauthorized) return;
        using var account = await _http.GetAsync("auth/me", cancellation);
        if (account.IsSuccessStatusCode) throw new DeviceSecretException();
        if (account.StatusCode == HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("서버 로그인이 끊겼습니다. 로그아웃한 뒤 다시 로그인하세요.");
    }
}

internal sealed class DeviceSecretException() : InvalidOperationException(
    "장치 비밀값 또는 장치 ID가 서버와 다릅니다. 관리자 메뉴의 [지문센서 설정]에서 발급받은 값을 다시 입력하세요.");
