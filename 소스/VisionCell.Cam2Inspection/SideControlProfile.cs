using System.Text.Json;
using System.Text.Json.Nodes;

namespace VisionCell.Cam2Inspection;

internal sealed record SideControlProfile(string DeviceId, string? UsbInterface, Dictionary<string, CameraControlValue> Values)
{
    internal const string DefaultKey = "camera_controls";
    internal const string HighRateKey = "camera_controls_30fps";

    internal static SideControlProfile? Load(string path, string key = DefaultKey)
    {
        if (InspectionJson.Load(path)[key] is not { } node)
            return null;
        var profile = node.Deserialize<SideControlProfile>(InspectionJson.Options);
        if (profile is null || string.IsNullOrEmpty(profile.DeviceId) || profile.Values is not { Count: > 0 } ||
            profile.Values.Any(entry => entry.Value is null || entry.Value.Mode is not (1 or 2)) ||
            !StringComparer.OrdinalIgnoreCase.Equals(profile.UsbInterface, CameraSelection.UsbInterface(profile.DeviceId)))
            throw new InvalidDataException("저장된 측면 카메라 영상 설정을 확인하세요.");
        return profile;
    }

    internal bool Matches(CameraDevice device) =>
        StringComparer.OrdinalIgnoreCase.Equals(DeviceId, device.Id) ||
        UsbInterface is not null && StringComparer.OrdinalIgnoreCase.Equals(UsbInterface, CameraSelection.UsbInterface(device.Id));

    internal IReadOnlyDictionary<string, CameraControlValue> ForDevice(CameraDevice device,
        IReadOnlyDictionary<string, CameraControlValue> legacy)
    {
        if (!Matches(device))
            return legacy;
        var combined = new Dictionary<string, CameraControlValue>(legacy);
        foreach (var (name, value) in Values)
            combined[name] = value;
        return combined;
    }

    internal void Save(string path, string key = DefaultKey)
    {
        JsonObject config = InspectionJson.Load(path);
        config[key] = JsonSerializer.SerializeToNode(this, InspectionJson.Options);
        InspectionJson.Save(path, config);
    }
}
