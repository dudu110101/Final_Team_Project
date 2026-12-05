using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Teaching.Core;

internal static class CameraProfileStore
{
    private const int FileLimit = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8,
    };

    private sealed record Bindings(string ProjectSha256, Dictionary<Guid, CameraProfile> Locations);

    internal static string PathFor(string projectPath) => projectPath + ".camera.json";

    internal static async Task ReadAsync(string path, Stream projectFile, TeachingProject project)
    {
        try
        {
            var metadata = PathFor(path);
            if (!File.Exists(metadata))
                return;
            using var file = new FileStream(metadata, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            if (file.Length is 0 or > FileLimit)
                return;
            var saved = await JsonSerializer.DeserializeAsync<Bindings>(file, Json).ConfigureAwait(false);
            if (saved?.Locations is not { Count: <= 1000 } entries || entries.Values.Any(p => p is not { IsValid: true }))
                return;
            projectFile.Position = 0;
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(projectFile).ConfigureAwait(false));
            if (saved.ProjectSha256 != digest)
                return;
            foreach (var location in project.Locations)
                location.CameraProfile = entries.GetValueOrDefault(location.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // The v5 data is still usable for manual teaching. Unverified metadata stays detached.
        }
    }

    internal static async Task WriteAsync(string path, byte[] projectBytes, Dictionary<Guid, CameraProfile> entries,
        string? backupPath)
    {
        var metadata = PathFor(path);
        var replacing = File.Exists(metadata);
        var backupMetadata = backupPath is null ? null : PathFor(backupPath);
        if (!replacing && backupMetadata is not null)
            File.Delete(backupMetadata);
        if (entries.Count == 0 && !replacing)
            return;
        var bindings = new Bindings(Convert.ToHexString(SHA256.HashData(projectBytes)), entries);
        var temp = metadata + $".{Guid.NewGuid():N}.tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(bindings, Json);
            await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
            if (replacing && backupMetadata is not null)
                File.Replace(temp, metadata, backupMetadata);
            else
                File.Move(temp, metadata, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
