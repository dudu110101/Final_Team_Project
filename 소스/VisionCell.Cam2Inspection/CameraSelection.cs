using System.Text.RegularExpressions;

namespace VisionCell.Cam2Inspection;

public sealed record CameraDevice(int Index, string Id, string Name, string? BusName = null, bool? External = null);

public sealed record SavedSideCamera(string DeviceId, string? Name, string? UsbInterface, bool Automatic);

public static partial class CameraSelection
{
    private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "usb camera", "usb video device", "usb 카메라", "usb 비디오 장치"
    };

    private static readonly string[] BuiltInNames = ["integrated", "built-in", "internal", "내장"];

    [GeneratedRegex(@"usb[\\#](vid_[0-9a-f]{4}&pid_[0-9a-f]{4}(?:&mi_[0-9a-f]{2})?)(?=[\\#]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsbInterfacePattern();

    public static string? UsbInterface(string? id)
    {
        var match = UsbInterfacePattern().Match(id ?? "");
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    public static CameraDevice SelectUpper(
        IReadOnlyList<CameraDevice> devices, string? savedId, string? usbInterface)
    {
        var exact = FindById(devices, savedId);
        if (exact is not null)
            return exact;
        var matches = devices.Where(device => usbInterface is not null && Same(UsbInterface(device.Id), usbInterface)).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            > 1 => throw new InvalidOperationException("같은 모델의 상단 USB 카메라가 여러 대입니다. 사용할 카메라를 설정에서 선택하세요."),
            _ => throw new InvalidOperationException("저장된 상단 USB 카메라를 찾을 수 없습니다. 연결을 확인하세요.")
        };
    }

    public static bool IsReservedForUpper(CameraDevice device, string? upperId, string? upperInterface) =>
        !string.IsNullOrEmpty(upperId)
            ? Same(device.Id, upperId)
            : !string.IsNullOrEmpty(upperInterface) && Same(UsbInterface(device.Id), upperInterface);

    public static bool IsReservedForSide(
        CameraDevice device, SavedSideCamera? saved, string? configuredId, string? configuredName) =>
        MatchesSide(device, saved) || IsConfiguredSide(device, configuredId, configuredName);

    public static CameraDevice SelectSide(
        IReadOnlyList<CameraDevice> devices, SavedSideCamera? saved, string? configuredId, string? configuredName,
        string? requestedId = null, string? upperId = null, string? upperInterface = null)
    {
        if (devices.Count == 0)
            throw new InvalidOperationException("Windows에서 인식한 카메라가 없습니다.");
        if (FindById(devices, upperId) is null)
            upperId = null;
        var available = devices.Where(device => !IsReservedForUpper(device, upperId, upperInterface)).ToArray();
        var exact = FindById(available, requestedId ?? saved?.DeviceId);
        if (exact is not null)
            return exact;
        if (!string.IsNullOrEmpty(requestedId))
            throw new InvalidOperationException("선택한 장치를 열 수 없습니다. 연결과 상단 카메라 사용 여부를 확인하세요.");

        var candidates = available.Where(device => MatchesSide(device, saved)).ToArray();
        if (candidates.Length == 0 && (saved is null || saved.Name == configuredName || saved.Automatic))
            candidates = available.Where(device => IsConfiguredSide(device, configuredId, configuredName)).ToArray();
        if (candidates.Length == 0 && saved is null && available.Length < devices.Count)
        {
            var remaining = available.Where(device => UsbInterface(device.Id) is not null && device.External != false).ToArray();
            if (remaining is [{ External: true } single] && GenericNames.Contains(single.Name.Trim()) &&
                !BuiltInNames.Any(word => single.BusName?.Contains(word, StringComparison.OrdinalIgnoreCase) == true))
                candidates = remaining;
        }

        return candidates.Length switch
        {
            1 => candidates[0],
            > 1 => throw new InvalidOperationException("측면 카메라 후보가 여러 대입니다. 카메라 설정에서 직접 선택하세요."),
            _ => throw new InvalidOperationException($"측면 카메라 검색 실패 · {saved?.Name ?? configuredName ?? "미설정"} · 카메라 설정에서 직접 선택하세요.")
        };
    }

    private static CameraDevice? FindById(IEnumerable<CameraDevice> devices, string? id) =>
        string.IsNullOrEmpty(id) ? null : devices.FirstOrDefault(device => Same(device.Id, id));

    private static bool MatchesSide(CameraDevice device, SavedSideCamera? saved) =>
        saved is not null && (Same(device.Id, saved.DeviceId) ||
            !string.IsNullOrEmpty(saved.UsbInterface) && Same(UsbInterface(device.Id), saved.UsbInterface));

    private static bool IsConfiguredSide(CameraDevice device, string? id, string? name)
    {
        if (!string.IsNullOrEmpty(id))
            return Same(device.Id, id);
        return !string.IsNullOrWhiteSpace(name) &&
            (Same(CollapseSpaces(device.Name), CollapseSpaces(name)) || Same(CollapseSpaces(device.BusName), CollapseSpaces(name)));
    }

    private static string CollapseSpaces(string? value) =>
        string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool Same(string? left, string? right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);
}
