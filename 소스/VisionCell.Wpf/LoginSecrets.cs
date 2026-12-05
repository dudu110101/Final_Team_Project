using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace VisionCell.Wpf;

internal static class LoginSecrets
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "Login");

    private static string FileFor(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ArgumentException("잘못된 접속 설정 이름입니다.", nameof(key));
        return Path.Combine(Folder, key + ".bin");
    }

    public static string? Read(string key)
    {
        string path = FileFor(key);
        try
        {
            byte[] clear = ProtectedData.Unprotect(File.ReadAllBytes(path), Encoding.UTF8.GetBytes(key), DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(clear); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }
    }

    public static void Save(string key, string value)
    {
        string path = FileFor(key);
        Directory.CreateDirectory(Folder);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] clear = Encoding.UTF8.GetBytes(value);
        try
        {
            var encrypted = ProtectedData.Protect(clear, Encoding.UTF8.GetBytes(key), DataProtectionScope.CurrentUser);
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            File.Delete(temporary);
        }
    }
}
