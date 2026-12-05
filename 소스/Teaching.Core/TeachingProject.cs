using System.Text.Json;
using System.Text.Json.Serialization;

namespace Teaching.Core;

public sealed class TeachingException(string code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
}

public sealed class TeachingProject
{
    public const int CurrentVersion = 5;
    [JsonRequired] public int Version { get; set; } = CurrentVersion;
    [JsonRequired] public List<GearLocation> Locations { get; set; } = [];
    [JsonRequired] public List<TaughtPose> Dropoff { get; set; } = [];
    public List<TaughtPose> Transit { get; set; } = [];

    public List<TaughtPose> TransitFor(GearLocation? location) =>
        location is { UseOwnTransit: true } ? location.Transit : Transit;

    public List<TaughtPose> DropoffFor(GearLocation? location) => location?.OwnDropoff ?? Dropoff;
}

public sealed class GearLocation
{
    [JsonRequired] public Guid Id { get; set; } = Guid.NewGuid();
    [JsonRequired] public string Name { get; set; } = "기어";
    [JsonRequired] public GearPoint Point { get; set; } = null!;
    [JsonIgnore] public CameraProfile? CameraProfile { get; set; }
    [JsonRequired] public List<TaughtPose> Pickup { get; set; } = [];
    public List<TaughtPose> Transit { get; set; } = [];
    public bool UseOwnTransit { get; set; }
    public List<TaughtPose>? OwnDropoff { get; set; }
    public List<TaughtPose> Draft { get; set; } = [];

    public GearLocation WithSavedSequence(int pickupCount, int throughTransitCount)
    {
        if (pickupCount < 1 || throughTransitCount <= pickupCount || throughTransitCount >= Draft.Count)
            throw new TeachingException("INPUT", "집기, 경유, 내려놓기에 각각 자세가 하나 이상 필요합니다.");
        var transit = Draft.GetRange(pickupCount, throughTransitCount - pickupCount);
        foreach (var pose in transit)
            MotorGroup.ValidateOrder(pose.MotorGroups, pose.Name, transit: true);
        return new GearLocation
        {
            Id = Id, Name = Name, Point = Point, CameraProfile = CameraProfile,
            Pickup = Draft.GetRange(0, pickupCount),
            Transit = transit,
            UseOwnTransit = true,
            OwnDropoff = Draft.GetRange(throughTransitCount, Draft.Count - throughTransitCount),
        };
    }
}

public sealed record GearPoint(int X, int Y, int Width, int Height);

public sealed class TaughtPose
{
    [JsonRequired] public string Name { get; set; } = "자세";
    [JsonRequired, JsonPropertyName("position_us")] public int[] PositionUs { get; set; } = [];
    [JsonRequired, JsonPropertyName("move_ms")] public int MoveMs { get; set; } = 1200;
    [JsonRequired, JsonPropertyName("wait_ms")] public int WaitMs { get; set; }
    [JsonPropertyName("motor_groups")] public List<MotorGroup> MotorGroups { get; set; } = [];
}

public static class ProjectStore
{
    private const int FileLimit = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<TeachingProject> LoadAsync(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            if (file.Length is 0 or > FileLimit)
                throw new TeachingException("FILE", "파일이 비어 있거나 너무 큽니다. 정상 저장본이나 .bak 파일을 선택하세요.");
            using var document = await JsonDocument.ParseAsync(file, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = Json.MaxDepth,
            }).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number))
                throw Invalid("티칭 파일의 버전을 확인하세요.");
            var project = number switch
            {
                1 => ReadVersionOne(root),
                2 or 3 or 4 or TeachingProject.CurrentVersion => root.Deserialize<TeachingProject>(Json),
                _ => throw Invalid("지원하는 티칭 파일 버전은 1~5입니다."),
            };
            if (project is null) throw Invalid("프로젝트가 비어 있습니다.");
            project.Version = TeachingProject.CurrentVersion;
            Validate(project);
            await CameraProfileStore.ReadAsync(path, file, project).ConfigureAwait(false);
            return project;
        }
        catch (JsonException ex)
        {
            throw new TeachingException("FILE", "JSON 형식이나 필수 항목이 올바르지 않습니다. 다른 저장본이나 .bak 파일을 여세요.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new TeachingException("FILE", "파일을 열 수 없습니다. 경로와 읽기 권한을 확인하세요.", ex);
        }
    }

    public static async Task SaveAsync(string path, TeachingProject project, bool backup = true)
    {
        Validate(project);
        string? temp = null;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(project, Json);
            if (bytes.Length > FileLimit) throw Invalid("프로젝트 파일은 16MB까지 저장할 수 있습니다.");
            // Capture both parts before awaiting I/O so autosave retains the coordinate/profile pair.
            var profiles = project.Locations.Where(gear => gear.CameraProfile is not null)
                .ToDictionary(gear => gear.Id, gear => gear.CameraProfile!);
            path = Path.GetFullPath(path);
            temp = Path.Combine(Path.GetDirectoryName(path)!, $".teaching-{Guid.NewGuid():N}.tmp");
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            {
                await file.WriteAsync(bytes).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            var replacing = File.Exists(path);
            var backupPath = replacing && backup ? path + ".bak" : null;
            // A mismatched digest makes an interrupted two-file save ineligible for automatic matching.
            await CameraProfileStore.WriteAsync(path, bytes, profiles, backupPath).ConfigureAwait(false);
            if (replacing)
                File.Replace(temp, path, backupPath);
            else
                File.Move(temp, path);
            temp = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new TeachingException("FILE", "프로젝트를 저장할 수 없습니다. 파일 사용 상태, 경로와 쓰기 권한을 확인하세요.", ex);
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public static void Validate(TeachingProject project)
    {
        if (project.Version != TeachingProject.CurrentVersion)
            throw Invalid("티칭 파일은 버전 5로 저장합니다.");
        if (project.Locations is null || project.Locations.Count > 1000 || project.Dropoff is null)
            throw Invalid("기어 목록과 내려놓기 목록을 확인하세요. 기어는 최대 1000개입니다.");

        var ids = new HashSet<Guid>();
        foreach (var location in project.Locations)
        {
            if (location is null || location.Id == Guid.Empty || !ids.Add(location.Id))
                throw Invalid("기어 ID가 비어 있거나 중복됩니다.");
            if (!ValidName(location.Name))
                throw Invalid("기어 이름은 공백을 제외해 1~80자여야 합니다.");
            if (location.CameraProfile is { IsValid: false })
                throw Invalid("카메라 설치 프로필을 확인하세요.");
            if (location.Point is not { Width: > 0 and <= 8192, Height: > 0 and <= 8192 } point
                || point.X < 0 || point.X >= point.Width || point.Y < 0 || point.Y >= point.Height)
                throw Invalid("저장한 중심 좌표가 원본 영상 범위를 벗어났습니다.");
            ValidatePoses(location.Pickup);
            ValidatePoses(location.Transit, transit: true);
            ValidatePoses(location.Draft);
            if (location.OwnDropoff is { } dropoff)
                ValidatePoses(dropoff);
        }
        ValidatePoses(project.Dropoff);
        ValidatePoses(project.Transit, transit: true);
    }

    private static void ValidatePoses(List<TaughtPose> poses, bool transit = false)
    {
        if (poses is null || poses.Count > 1000)
            throw Invalid("목록 하나에 자세를 최대 1000개 저장할 수 있습니다.");
        foreach (var pose in poses)
        {
            if (pose is null || !ValidName(pose.Name))
                throw Invalid("자세 이름은 공백을 제외해 1~80자여야 합니다.");
            if (pose.PositionUs is not { Length: 6 } || pose.PositionUs.Any(value =>
                value is < MotionSettings.MinPulseUs or > MotionSettings.MaxPulseUs))
                throw Invalid("자세에 544~2400µs 명령 펄스 6개가 필요합니다.");
            if (pose.MoveMs is < 100 or > 60000 || pose.WaitMs is < 0 or > 60000)
                throw Invalid("이동 시간은 100~60000ms, 대기 시간은 0~60000ms로 설정하세요.");
            MotorGroup.ValidateOrder(pose.MotorGroups, pose.Name, transit);
        }
    }

    private static TeachingProject ReadVersionOne(JsonElement root)
    {
        var legacy = root.Deserialize<VersionOneProject>(Json)
            ?? throw Invalid("이전 티칭 프로젝트가 비어 있습니다.");
        return new TeachingProject
        {
            Locations = legacy.Locations.Select(gear => gear is null
                ? throw Invalid("이전 티칭 파일에 빈 기어 항목이 있습니다.")
                : new GearLocation
                {
                    Id = gear.Id, Name = gear.Name, Point = gear.Point,
                    Pickup = ConvertPoses(gear.Pickup),
                }).ToList(),
            Dropoff = ConvertPoses(legacy.Dropoff),
        };
    }

    private static List<TaughtPose> ConvertPoses(List<VersionOnePose> poses) =>
        poses.Select(pose =>
        {
            if (pose?.Angles is not { Length: 6 } || pose.Angles.Any(value => value is < 0 or > 1800))
                throw Invalid("이전 티칭 파일의 명령 각도는 0~180도 범위의 값 6개여야 합니다.");
            return new TaughtPose
            {
                Name = pose.Name, PositionUs = pose.Angles.Select(LegacyMotion.PulseFromTenths).ToArray(),
                MoveMs = pose.MoveMs, WaitMs = pose.WaitMs,
            };
        }).ToList();

    private sealed record VersionOneProject(int Version, List<VersionOneGear> Locations, List<VersionOnePose> Dropoff);
    private sealed record VersionOneGear(Guid Id, string Name, GearPoint Point, List<VersionOnePose> Pickup);
    private sealed record VersionOnePose(string Name, int[] Angles, int MoveMs, int WaitMs);

    private static bool ValidName(string? name) =>
        name is { Length: <= 80 } && !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);

    private static TeachingException Invalid(string message) => new("FILE", message);
}
