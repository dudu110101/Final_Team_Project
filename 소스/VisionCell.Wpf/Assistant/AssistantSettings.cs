using System.Text.Json;
using System.Text.RegularExpressions;

namespace VisionCell.Wpf.Assistant;

internal sealed record AssistantSettings(bool Enabled, Uri BaseUrl, string Model, int TimeoutSeconds)
{
    internal static readonly AssistantSettings Default = new(true, new Uri("http://localhost:11434"),
        "qwen3:4b-instruct-2507-q4_K_M", 30);

    internal static AssistantSettings Load(string path)
    {
        try { return Parse(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Default; }
    }

    internal static AssistantSettings Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            bool enabled = root.TryGetProperty("enabled", out var use) ? use.GetBoolean() : Default.Enabled;
            string? url = root.TryGetProperty("baseUrl", out var address) ? address.GetString() : Default.BaseUrl.AbsoluteUri;
            string? model = root.TryGetProperty("model", out var tag) ? tag.GetString() : Default.Model;
            int timeout = root.TryGetProperty("timeoutSeconds", out var seconds) ? seconds.GetInt32() : Default.TimeoutSeconds;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp ||
                !uri.IsLoopback || uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0 ||
                model is null || !Regex.IsMatch(model, @"\A[a-zA-Z0-9][a-zA-Z0-9_.:/-]{0,99}\z") ||
                model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) || model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) ||
                timeout is < 1 or > 120)
                return Default;
            return new(enabled, uri, model, timeout);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { return Default; }
    }
}
