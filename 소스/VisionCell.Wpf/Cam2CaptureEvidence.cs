using System.Globalization;
using System.IO;
using System.Text.Json;

namespace VisionCell.Wpf;

internal sealed record Cam2TopFrames(string ProductId, DateTimeOffset CapturedAt, long? AppearanceFrame,
    long? QrFrame, string? QrStatus)
{
    internal bool SameFrame => AppearanceFrame.HasValue && AppearanceFrame == QrFrame;
    internal bool DifferentFrames => AppearanceFrame.HasValue && QrFrame.HasValue && AppearanceFrame != QrFrame;
}

internal sealed record Cam2TopCapture(Cam2TopFrames Frames, Dictionary<string, string> Images)
{
    internal string? Appearance => Images.GetValueOrDefault("annotated") ?? Images.GetValueOrDefault("original");
    internal string? Qr => Images.GetValueOrDefault("qr_annotated.png") ?? Images.GetValueOrDefault("qr_original.png");
}

// Resolve only evidence that the camera writer indexed for this occurrence.
internal static class Cam2CaptureEvidence
{
    internal static string? Top(string inspectionDirectory, string productId, DateTimeOffset capturedAt) =>
        ReadTop(inspectionDirectory, productId, capturedAt)?.Appearance;

    internal static Dictionary<string, string>? TopImages(string inspectionDirectory, string productId, DateTimeOffset capturedAt) =>
        ReadTop(inspectionDirectory, productId, capturedAt)?.Images;

    internal static Cam2TopCapture? ReadTop(string inspectionDirectory, string productId, DateTimeOffset capturedAt)
    {
        if (!SafeName(productId)) return null;
        string all = Path.Combine(inspectionDirectory, "captures", "all");
        foreach (var at in new[] { capturedAt, capturedAt.ToLocalTime(), capturedAt.ToUniversalTime() }
            .Select(t => t.ToString("yyyyMMdd_HHmmss_ffffff", CultureInfo.InvariantCulture)).Distinct())
        {
            string folder = Path.Combine(all, at + "_" + productId);
            string record = Path.Combine(folder, "result.json");
            if (!File.Exists(record)) continue;
            using var result = JsonDocument.Parse(File.ReadAllBytes(record));
            var root = result.RootElement;
            if (Text(root, "product_id") != productId || !Time(root, "captured_at", out var observed) || observed != capturedAt) continue;
            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("saved_images", out var saved) && saved.ValueKind == JsonValueKind.Object)
                foreach (var property in saved.EnumerateObject())
                    if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } file && SafeName(file))
                    {
                        string path = Path.Combine(folder, file);
                        if (File.Exists(path)) paths[property.Name] = path;
                    }
            long? qrFrame = root.TryGetProperty("qr_burst", out var burst) ? Sequence(burst) : null;
            string? qrStatus = root.TryGetProperty("qr", out var qr) ? Text(qr, "status") : null;
            return new(new(productId, observed, Sequence(root), qrFrame, qrStatus), paths);
        }
        return null;
    }

    internal static string? Side(string inspectionDirectory, DateTimeOffset occurredAt, double startedMono, double endedMono)
    {
        string log = Path.Combine(inspectionDirectory, "Side", "gauge_edge_comparison.jsonl");
        if (!File.Exists(log)) return null;
        using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var result = SideLine(inspectionDirectory, occurredAt, startedMono, endedMono, line);
            if (result.Matched) return File.Exists(result.Path) ? result.Path : null;
        }
        return null;
    }

    internal static (bool Matched, string? Path) SideLine(string inspectionDirectory, DateTimeOffset occurredAt,
        double startedMono, double endedMono, string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !Near(root, "started_mono", startedMono) ||
                !Near(root, "ended_mono", endedMono) || !Time(root, "logged_at", out var logged) ||
                (logged - occurredAt).Duration() > TimeSpan.FromMinutes(10)) return default;
            if (!root.TryGetProperty("representative", out var sample) || Text(sample, "image") is not { } name || !SafeName(name))
                return (true, null);
            return (true, Path.Combine(inspectionDirectory, "Side", "gauge_edge_evidence", name));
        }
        catch (JsonException) { return default; } // The camera may still be appending the last line.
    }

    private static bool SafeName(string value) => !string.IsNullOrWhiteSpace(value) && value is not ("." or "..") &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && Path.GetFileName(value) == value;

    private static string? Text(JsonElement root, string key) => root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Sequence(JsonElement root) => root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("frame_sequence", out var frame) && frame.ValueKind == JsonValueKind.Number &&
        frame.TryGetInt64(out long number) && number >= 0 ? number : null;

    private static bool Time(JsonElement root, string key, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(Text(root, key), CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

    private static bool Near(JsonElement root, string key, double expected) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out double actual) && Math.Abs(actual - expected) <= 0.001;
}
