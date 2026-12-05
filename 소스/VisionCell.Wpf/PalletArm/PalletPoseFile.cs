using System.IO;
using System.Text.Json;

namespace VisionCell.Wpf.PalletArm;

internal sealed class PalletPoseFile
{
    public static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "pallet-poses.json");

    private static readonly string[] PlacementSteps = ["경유", "칸 위", "내려놓기", "집게 열기", "후퇴"];
    private readonly Dictionary<string, int[]> _poses;

    private PalletPoseFile(Dictionary<string, int[]> poses) => _poses = poses;

    public static PalletPoseFile Read(string path)
    {
        using var file = File.OpenRead(path);
        var poses = JsonSerializer.Deserialize<Dictionary<string, int[]>>(file)
            ?? throw new InvalidDataException("자세 JSON에 저장값이 없습니다.");
        var result = new PalletPoseFile(poses);
        if (!poses.Keys.Any(IsPoseKey)) throw new InvalidDataException("로봇팔 자세 값이 없는 JSON입니다.");
        foreach (string key in poses.Keys)
        {
            if (IsPoseKey(key) && !IsValid(poses[key])) throw new InvalidDataException($"{key} 자세의 6축 µs 값 오류");
            if (key.StartsWith("axis-groups:", StringComparison.Ordinal) || key.StartsWith("axis-order:", StringComparison.Ordinal) || key.StartsWith("axis-sync:", StringComparison.Ordinal))
                result.AxisGroups(key[(key.IndexOf(':') + 1)..]);
        }
        return result;
    }

    public string? PickupIssue =>
        Issue("pickup-approach", "집기 중간") ?? Issue("pickup", "집기");

    public string? PickupCheckIssue => Issue("pickup-check", "집기 확인");

    public IReadOnlyList<(string Key, string Stage, int[] Target)> PickupCheck()
    {
        if (PickupCheckIssue is { } issue) throw new InvalidDataException(issue);
        return [("pickup-check", "집기 확인 자세", WithGrip(_poses["pickup-check"], 2100))];
    }

    public string? PlacementIssue(int slot)
    {
        if (_poses.ContainsKey($"{slot}:0") && Issue($"{slot}:0", PlacementSteps[0]) is { } approachIssue)
            return approachIssue;

        for (int step = 1; step < PlacementSteps.Length; step++)
            if (Issue($"{slot}:{step}", PlacementSteps[step]) is { } issue)
                return issue;
        return null;
    }

    public IReadOnlyList<(string Key, string Stage, int[] Target)> Pickup()
    {
        if (PickupIssue is { } issue) throw new InvalidDataException(issue);
        return [("pickup-approach", "집기 중간 자세", WithGrip(_poses["pickup-approach"], 1380)),
                ("pickup", "집기 자세", WithGrip(_poses["pickup"], 1380)),
                ("pickup", "집게 닫기", WithGrip(_poses["pickup"], 2100))];
    }

    public IReadOnlyList<(string Key, string Stage, int[] Target)> Placement(int slot, int grip)
    {
        if (PlacementIssue(slot) is { } issue) throw new InvalidDataException(issue);
        var stages = new List<(string Key, string Stage, int[] Target)>();
        if (_poses.TryGetValue($"{slot}:0", out var approach)) AddStage(0, approach, grip);
        int[] lower = _poses[$"{slot}:2"];
        int open = _poses[$"{slot}:3"][5];
        AddStage(1, _poses[$"{slot}:1"], grip);
        AddStage(2, lower, grip);
        AddStage(3, lower, open);
        AddStage(4, _poses[$"{slot}:4"], open);
        return stages;

        void AddStage(int step, int[] pose, int gripValue) =>
            stages.Add(($"{slot}:{step}", $"{slot}번 칸 · {PlacementSteps[step]}", WithGrip(pose, gripValue)));
    }

    public int SavedOrderCount => _poses.Keys
        .Where(key => key.StartsWith("axis-groups:", StringComparison.Ordinal) ||
                      key.StartsWith("axis-order:", StringComparison.Ordinal) ||
                      key.StartsWith("axis-sync:", StringComparison.Ordinal))
        .Select(key => key[(key.IndexOf(':') + 1)..]).Distinct().Count();

    public int[] AxisGroups(string key)
    {
        if (_poses.TryGetValue($"axis-groups:{key}", out var groups))
        {
            if (groups is not { Length: 6 } || groups.Any(stage => stage is < 1 or > 6))
                throw new InvalidDataException($"{key} 축 그룹 설정 오류");
            return groups;
        }
        if (_poses.TryGetValue($"axis-sync:{key}", out var sync))
        {
            if (sync is not [1]) throw new InvalidDataException($"{key} 동시 이동 설정 오류");
            return [1, 1, 1, 1, 1, 1];
        }
        int[] order = [6, 2, 3, 1, 4, 5];
        if (_poses.TryGetValue($"axis-order:{key}", out var saved))
        {
            if (saved is not { Length: 6 } || !saved.Order().SequenceEqual(Enumerable.Range(1, 6)))
                throw new InvalidDataException($"{key} 축 순서 설정 오류");
            order = saved;
        }
        groups = new int[6];
        for (int i = 0; i < order.Length; i++) groups[order[i] - 1] = i + 1;
        return groups;
    }

    public int PoseCount => _poses.Keys.Count(IsPoseKey);
    private static bool IsPoseKey(string key) => key is "pickup" or "pickup-approach" or "pickup-check" ||
        key.Length == 3 && key[0] is >= '1' and <= '6' && key[1] == ':' && key[2] is >= '0' and <= '4';

    private static string SourcePreferencePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "pallet-pose-source.txt");

    public static string PreferredPath()
    {
        try
        {
            string path = File.Exists(SourcePreferencePath) ? File.ReadAllText(SourcePreferencePath).Trim() : "";
            return path.Length > 0 ? path : DefaultPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DefaultPath; }
    }

    public static void RememberSource(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SourcePreferencePath)!);
        string temporary = SourcePreferencePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, Path.GetFullPath(path));
            File.Move(temporary, SourcePreferencePath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static bool IsValid(int[]? values) =>
        values is { Length: 6 } && values.All(value => value is >= 544 and <= 2400);

    private string? Issue(string key, string label)
    {
        if (!_poses.TryGetValue(key, out var values)) return $"{label} 자세 미저장";
        return IsValid(values) ? null : $"{label} 자세의 6축 µs 값 오류";
    }

    private static int[] WithGrip(int[] pose, int grip)
    {
        int[] copy = (int[])pose.Clone();
        copy[5] = grip;
        return copy;
    }
}
