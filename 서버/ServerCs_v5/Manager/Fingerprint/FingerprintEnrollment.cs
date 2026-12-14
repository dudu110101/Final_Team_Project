using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ServerManager;

// 지문 등록 대상. Slot은 지금 고른 센서에 연결된 번호, OtherSensor는 다른 센서에 연결돼 있을 때 그 장치 ID입니다.
internal sealed record FingerprintAccount(string UserId, string Username, string Role, int? Slot, string? OtherSensor)
{
    public override string ToString() => $"{Username}  ·  {(Role == "ADMIN" ? "라인 관리자" : "작업자")}  ·  " +
        (Slot is { } slot ? $"등록됨 (센서 {slot}번)" : OtherSensor is { } sensor ? $"다른 센서에 등록됨 ({sensor})" : "미등록");
}

internal sealed class EnrollmentException(string message) : Exception(message);

// 중앙 서버 PC에 꽂은 지문센서에 지문을 저장하고, 서버 API(라인 관리자 로그인 필요)로 계정과 센서 번호를 연결합니다.
// DB는 목록을 읽을 때만 열고, 바꾸는 일은 서버에 맡깁니다. 비밀번호와 로그인 토큰은 저장하지 않습니다.
internal static class FingerprintEnrollment
{
    internal static Func<string, FpLink> Opener = FpLink.Open;

    private static SqliteConnection OpenReadOnly(string dbFile)
    {
        if (!File.Exists(dbFile)) throw new EnrollmentException("DB 파일이 없습니다: " + dbFile);
        var text = new SqliteConnectionStringBuilder { DataSource = dbFile, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 3, Pooling = false }.ToString();
        var con = new SqliteConnection(text);
        con.Open();
        return con;
    }

    internal static List<string> ReadSensors(string dbFile)
    {
        using var con = OpenReadOnly(dbFile);
        using var command = con.CreateCommand();
        command.CommandText = "SELECT device_id FROM devices WHERE device_type='FINGERPRINT' ORDER BY device_id";
        using var reader = command.ExecuteReader();
        var list = new List<string>();
        while (reader.Read()) list.Add(reader.GetString(0));
        return list;
    }

    internal static List<FingerprintAccount> ReadAccounts(string dbFile, string sensorId)
    {
        using var con = OpenReadOnly(dbFile);
        using var command = con.CreateCommand();
        command.CommandText = @"SELECT u.user_id,u.username,u.role,f.sensor_id,f.sensor_slot_id FROM users u
            LEFT JOIN fingerprints f ON f.user_id=u.user_id AND f.status='ACTIVE'
            WHERE u.is_active=1 AND u.role IN ('ADMIN','OPERATOR') ORDER BY u.role, u.username";
        using var reader = command.ExecuteReader();
        var list = new List<FingerprintAccount>();
        while (reader.Read())
        {
            string? sensor = reader.IsDBNull(3) ? null : reader.GetString(3);
            bool here = sensor == sensorId;
            list.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                here ? reader.GetInt32(4) : null, sensor is not null && !here ? sensor : null));
        }
        return list;
    }

    // 이 센서에서 서버가 사용 중으로 보는 번호 -> 계정
    private static Dictionary<int, (string UserId, string Username)> ActiveSlots(string dbFile, string sensorId)
    {
        using var con = OpenReadOnly(dbFile);
        using var command = con.CreateCommand();
        command.CommandText = @"SELECT f.sensor_slot_id,u.user_id,u.username FROM fingerprints f JOIN users u ON u.user_id=f.user_id
            WHERE f.sensor_id=$s AND f.status='ACTIVE'";
        command.Parameters.AddWithValue("$s", sensorId);
        using var reader = command.ExecuteReader();
        var map = new Dictionary<int, (string, string)>();
        while (reader.Read()) map[reader.GetInt32(0)] = (reader.GetString(1), reader.GetString(2));
        return map;
    }

    // 성공하면 안내 문구를 돌려주고, 사용자에게 알릴 실패는 EnrollmentException으로 던집니다.
    internal static async Task<string> RunAsync(Uri server, string dbFile, string adminName, string adminPassword,
        FingerprintAccount account, string sensorId, string port, Action<string> progress, CancellationToken cancellation)
    {
        using var http = new HttpClient { BaseAddress = server, Timeout = TimeSpan.FromSeconds(8) };
        try
        {
            progress("라인 관리자 계정을 확인하는 중입니다.");
            await LoginAsync(http, adminName, adminPassword, cancellation);
            try
            {
                var used = ActiveSlots(dbFile, sensorId);
                int? previous = used.Where(pair => pair.Value.UserId == account.UserId).Select(pair => (int?)pair.Key).FirstOrDefault();

                progress($"{port} 지문센서에 연결하는 중입니다.");
                using var link = await OpenSensorAsync(port, cancellation);
                int slot = await StoreAsync(link, used, account, progress, cancellation);

                progress("서버에 연결하는 중입니다.");
                try
                {
                    using var response = await http.PutAsJsonAsync($"users/{Uri.EscapeDataString(account.UserId)}/fingerprint",
                        new Dictionary<string, object> { ["device_id"] = sensorId, ["registration_id"] = slot }, CancellationToken.None);
                    if (!response.IsSuccessStatusCode)
                        throw new EnrollmentException($"서버가 지문 연결을 거절했습니다 (HTTP {(int)response.StatusCode}).");
                }
                catch
                {
                    // 서버에 연결하지 못한 지문이 센서에 남으면 같은 손가락을 다시 등록할 수 없으므로 지웁니다.
                    await Task.Run(() => link.Delete(slot));
                    throw;
                }
                if (previous is { } old && old != slot) await Task.Run(() => link.Delete(old));
                return $"지문 등록 완료: {account.Username} (센서 {slot}번).\n이 센서를 작업자 PC에 옮겨 꽂으면 지문으로 로그인할 수 있습니다.";
            }
            finally { await LogoutAsync(http); }
        }
        catch (HttpRequestException)
        {
            throw new EnrollmentException("중앙 서버에 연결할 수 없습니다. 먼저 '서버 실행'을 눌러 주세요.");
        }
        catch (OperationCanceledException)
        {
            throw new EnrollmentException(cancellation.IsCancellationRequested ? "등록을 취소했습니다." : "서버 응답 시간이 초과됐습니다.");
        }
        catch (JsonException) { throw new EnrollmentException("서버 응답 형식을 확인하세요."); }
        catch (SqliteException ex) { throw new EnrollmentException("DB를 읽지 못했습니다. " + ex.Message); }
    }

    // 서버에서 계정의 지문 연결을 먼저 해제하고(바로 로그인 불가), 센서를 쓸 수 있으면 센서의 지문도 지웁니다.
    // 서버는 해제할 때 그 계정의 로그인 세션도 끝냅니다.
    internal static async Task<string> DeleteAsync(Uri server, string dbFile, string adminName, string adminPassword,
        FingerprintAccount account, string sensorId, string port, Action<string> progress, CancellationToken cancellation)
    {
        using var http = new HttpClient { BaseAddress = server, Timeout = TimeSpan.FromSeconds(8) };
        try
        {
            progress("라인 관리자 계정을 확인하는 중입니다.");
            await LoginAsync(http, adminName, adminPassword, cancellation);
            try
            {
                int? slot = ActiveSlots(dbFile, sensorId).Where(pair => pair.Value.UserId == account.UserId)
                    .Select(pair => (int?)pair.Key).FirstOrDefault();

                progress("서버에서 지문 등록을 해제하는 중입니다.");
                using (var response = await http.DeleteAsync($"users/{Uri.EscapeDataString(account.UserId)}/fingerprint", cancellation))
                    if (!response.IsSuccessStatusCode)
                        throw new EnrollmentException($"서버가 삭제를 거절했습니다 (HTTP {(int)response.StatusCode}).");

                string done = $"지문 삭제 완료: {account.Username}. 이제 이 지문으로 로그인할 수 없습니다.";
                if (slot is not { } stored)
                    return done + "\n다른 센서에 등록했던 지문은 그 센서 안에 남아 있습니다.";
                string left = $"\n센서 {stored}번의 지문은 센서에 남아 있습니다. 같은 손가락을 다시 등록하면 자동으로 지우고 저장합니다.";
                if (port.Length == 0) return done + left;
                try
                {
                    progress($"{port} 지문센서에서 지우는 중입니다.");
                    using var link = await OpenSensorAsync(port, cancellation);
                    return await Task.Run(() => link.Delete(stored)) ? done + $"\n센서 {stored}번의 지문도 지웠습니다." : done + left;
                }
                // 서버 해제는 이미 끝났으므로, 센서 쪽 실패는 안내만 합니다.
                catch (Exception ex) when (ex is EnrollmentException or IOException or UnauthorizedAccessException
                    or InvalidOperationException or TimeoutException or OperationCanceledException)
                {
                    return done + left + (ex is EnrollmentException ? "\n" + ex.Message : "");
                }
            }
            finally { await LogoutAsync(http); }
        }
        catch (HttpRequestException)
        {
            throw new EnrollmentException("중앙 서버에 연결할 수 없습니다. 먼저 '서버 실행'을 눌러 주세요.");
        }
        catch (OperationCanceledException)
        {
            throw new EnrollmentException(cancellation.IsCancellationRequested ? "삭제를 취소했습니다."
                : "서버 응답 시간이 초과됐습니다. 목록에서 삭제됐는지 확인하세요.");
        }
        catch (JsonException) { throw new EnrollmentException("서버 응답 형식을 확인하세요."); }
        catch (SqliteException ex) { throw new EnrollmentException("DB를 읽지 못했습니다. " + ex.Message); }
    }

    private static async Task LoginAsync(HttpClient http, string name, string password, CancellationToken cancellation)
    {
        using var response = await http.PostAsJsonAsync("auth/login",
            new Dictionary<string, string> { ["username"] = name, ["password"] = password }, cancellation);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new EnrollmentException("라인 관리자 계정 이름 또는 비밀번호를 확인하세요.");
        if (!response.IsSuccessStatusCode)
            throw new EnrollmentException($"서버 로그인에 실패했습니다 (HTTP {(int)response.StatusCode}).");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
        var root = body.RootElement;
        if (!root.TryGetProperty("access_token", out var token) || token.GetString() is not { Length: > 0 } bearer)
            throw new EnrollmentException("서버 로그인 응답에 세션 토큰이 없습니다.");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (!root.TryGetProperty("role", out var role) || role.GetString() != "ADMIN")
        {
            await LogoutAsync(http);
            throw new EnrollmentException("라인 관리자(ADMIN) 계정으로만 지문을 등록하거나 삭제할 수 있습니다.");
        }
    }

    private static async Task LogoutAsync(HttpClient http)
    {
        try { using var response = await http.PostAsync("auth/logout", null); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
    }

    private static async Task<FpLink> OpenSensorAsync(string port, CancellationToken cancellation)
    {
        FpLink? link = null;
        try
        {
            link = await Task.Run(() => Opener(port), cancellation);
            var hello = await Task.Run(() => link.Handshake(cancellation), cancellation);
            if (!hello.Ok) throw new EnrollmentException(hello.Message);
            return link;
        }
        catch (UnauthorizedAccessException)
        {
            link?.Dispose();
            throw new EnrollmentException($"{port}를 다른 프로그램이 사용 중입니다. 이 PC에서 작업자 프로그램이나 아두이노 시리얼 모니터가 켜져 있으면 닫고 다시 시도하세요.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or TimeoutException)
        {
            link?.Dispose();
            throw new EnrollmentException($"{port} 지문센서를 사용할 수 없습니다. 센서를 이 PC에 꽂고 포트를 다시 고르세요. ({ex.Message})");
        }
        catch
        {
            link?.Dispose();
            throw;
        }
    }

    // 서버에서 쓰지 않는 번호에 지문을 저장하고 그 번호를 돌려줍니다.
    private static async Task<int> StoreAsync(FpLink link, Dictionary<int, (string UserId, string Username)> used,
        FingerprintAccount account, Action<string> progress, CancellationToken cancellation)
    {
        int slot = 1;
        try
        {
            for (int attempt = 0; attempt < 40; attempt++)
            {
                while (used.ContainsKey(slot)) slot++;
                var stored = await Task.Run(() => link.Enroll(slot, progress, cancellation));
                if (stored.Ok) return slot;
                if (stored.Reason == "SLOT_USED") { slot++; continue; }
                if (stored.Reason == "ALREADY_ENROLLED" && stored.Existing is { } existing)
                {
                    if (used.TryGetValue(existing, out var owner))
                        throw new EnrollmentException(owner.UserId == account.UserId
                            ? $"이 손가락은 이미 {owner.Username} 계정에 등록돼 있습니다 (센서 {existing}번). 그대로 사용하면 됩니다."
                            : $"이 손가락은 {owner.Username} 계정에 등록된 지문입니다. 다른 손가락을 사용하세요.");
                    // 서버가 쓰지 않는 번호에 남은 지문(시험 등록 등)은 지우고 다시 받습니다.
                    if (!await Task.Run(() => link.Delete(existing)))
                        throw new EnrollmentException($"센서 {existing}번에 남은 지문을 지우지 못했습니다.");
                    progress($"센서에 남아 있던 사용하지 않는 지문({existing}번)을 지웠습니다.");
                    await Task.Delay(1500, cancellation);
                    slot = Math.Min(slot, existing);
                    continue;
                }
                throw new EnrollmentException(stored.Message);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            throw new EnrollmentException("지문센서와의 통신이 끊겼습니다. 연결을 확인하고 다시 시도하세요. (" + ex.Message + ")");
        }
        throw new EnrollmentException("센서에서 빈 번호를 찾지 못했습니다.");
    }
}
