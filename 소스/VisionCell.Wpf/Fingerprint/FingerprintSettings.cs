using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VisionCell.Wpf;

// %LOCALAPPDATA%\VisionCell\fingerprint.json. 장치 비밀값은 현재 Windows 사용자만 풀 수 있게 암호화해 저장합니다.
internal sealed record FingerprintSettings(string Server, string Port, string DeviceId, string ProtectedSecret)
{
    internal static string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "fingerprint.json");

    internal const string DefaultServer = "http://192.168.0.178:8004";
    internal static FingerprintSettings Empty => new(DefaultServer, "", "FP-1", "");

    internal Uri? Address => ParseAddress(Server);

    // 서버가 발급하는 장치 비밀값은 32바이트를 URL용 Base64로 적은 43자입니다.
    internal static bool LooksLikeSecret(string? text) => text is { Length: 43 } &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static Uri? ParseAddress(string text) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out var address) && address.Scheme is "http" or "https" &&
        address.AbsolutePath == "/" && address.UserInfo.Length + address.Query.Length + address.Fragment.Length == 0
            ? address : null;

    // 저장된 비밀값이 없거나 다른 Windows 사용자의 것이면 null입니다.
    internal string? Secret()
    {
        if (ProtectedSecret.Length == 0) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(ProtectedSecret), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }

    internal static string Protect(string secret) => Convert.ToBase64String(
        ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));

    internal static FingerprintSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return Empty;
            var saved = JsonSerializer.Deserialize<FingerprintSettings>(File.ReadAllText(FilePath));
            return saved is null ? Empty : new(saved.Server ?? DefaultServer, saved.Port ?? "", saved.DeviceId ?? "FP-1", saved.ProtectedSecret ?? "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return Empty; }
    }

    internal void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
