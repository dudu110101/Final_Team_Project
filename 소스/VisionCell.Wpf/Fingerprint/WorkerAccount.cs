using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace VisionCell.Wpf;

// 로그인에 성공한 작업자. Client는 서버 세션을 가진 연결이며, 넘겨받은 쪽이 닫습니다.
internal sealed record WorkerSignIn(Uri Address, CentralServerClient Client, ServerSession Session, string Username);

// 화면과 무관한 작업자 로그인 절차.
internal static class WorkerAccount
{
    internal static async Task<bool> ConfirmAdministratorAsync(Uri address, string username, string password,
        CancellationToken cancellation)
    {
        var signIn = await SignInAsync(address, client => client.LoginAsync(username, password, cancellation), cancellation);
        try { return string.Equals(signIn.Session.Role, "ADMIN", StringComparison.Ordinal); }
        finally { await CloseAsync(signIn.Client); }
    }

    internal static Task<WorkerSignIn> FingerAsync(Uri address, string deviceId, string secret, int slot, CancellationToken cancellation) =>
        SignInAsync(address, client => client.FingerprintLoginAsync(deviceId, secret, slot, cancellation), cancellation);

    private static async Task<WorkerSignIn> SignInAsync(Uri address,
        Func<CentralServerClient, Task<ServerSession>> login, CancellationToken cancellation)
    {
        var client = new CentralServerClient(address);
        try
        {
            var session = await login(client);
            var account = await client.ReadAccountAsync(cancellation);
            if (string.IsNullOrWhiteSpace(session.UserId) || session.UserId != account.UserId || session.Role != account.Role || string.IsNullOrWhiteSpace(account.Username))
                throw new InvalidDataException("중앙 서버의 작업자 계정 정보를 확인하세요.");
            return new(address, client, session, account.Username);
        }
        catch
        {
            await CloseAsync(client);
            throw;
        }
    }

    internal static async Task CloseAsync(CentralServerClient client)
    {
        using (client)
        {
            try { await client.LogoutAsync(); }
            catch (Exception error) when (IsExpected(error)) { }
        }
    }

    internal static bool IsExpected(Exception error) => error is HttpRequestException or OperationCanceledException
        or JsonException or InvalidDataException or IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException;

    internal static string Explain(Exception error, bool finger) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => finger
            ? "등록되지 않은 지문이거나 장치 비밀값이 서버와 다릅니다. 관리자 설정에서 센서 정보를 확인하세요."
            : "아이디 또는 비밀번호를 확인하세요.",
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "실패가 반복돼 60초 동안 잠겼습니다.",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => "이 계정에는 권한이 없습니다.",
        HttpRequestException { StatusCode: HttpStatusCode.Conflict } => "이 번호는 다른 작업자에게 연결돼 있습니다.",
        HttpRequestException { StatusCode: { } status } => $"서버가 HTTP {(int)status}로 응답했습니다.",
        HttpRequestException => "서버에 연결할 수 없습니다. 주소와 서버 실행 상태를 확인하세요.",
        OperationCanceledException => "서버 응답 시간이 초과됐습니다.",
        JsonException or InvalidDataException => "서버 응답 형식을 확인하세요.",
        _ => error.Message
    };
}
