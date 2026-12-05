using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VisionCell.Wpf;

// CAM2 검사 사진(상단 외관, 측면 높이)을 중앙 서버로 보냅니다.
// 검사 기록이 생길 때 '보낼 일'을 PC에 파일로 남기고, 검사 프로그램이 사진을 저장했고 서버에 연결돼 있으면 올립니다.
// 연결이 끊기거나 프로그램을 끄면 파일이 남아 다음 연결에서 이어서 보냅니다. 원본 사진은 옮기거나 지우지 않습니다.
internal sealed class Cam2PhotoUploader : IAsyncDisposable
{
    private sealed record Job(string Type, DateTime QueuedUtc, DateTimeOffset OccurredAt, string? ProductId, string? SideEventId,
        double? StartedMono, double? EndedMono, string? Server, string? DeviceId);
    private sealed record Target(CentralServerClient Client, string DeviceId);
    private sealed record Photo(string ImageId, string Kind, string Path);

    // result.json의 saved_images 이름 -> 서버 사진 종류. 원본과 판정 표시가 있는 사진을 보냅니다.
    private static readonly (string Name, string Kind)[] TopPhotos =
        [("original", "ORIGINAL"), ("annotated", "ANNOTATED"), ("color_annotated.png", "COLOR"), ("tooth_annotated.png", "TEETH"), ("qr_annotated.png", "QR")];
    private static readonly Regex Id = new("^[A-Za-z0-9][A-Za-z0-9_.-]{0,60}$", RegexOptions.CultureInvariant);

    private readonly string _queue, _inspection;
    private readonly TimeSpan _giveUp;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly Task _worker;
    private volatile Target? _target;
    private Task? _shutdown;

    internal string Status { get; private set; } = "CAM2 사진 전송 대기";

    internal Cam2PhotoUploader(string? queueFolder = null, string? inspectionDirectory = null, TimeSpan? giveUpAfter = null)
    {
        _queue = queueFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "CAM2Photos");
        _inspection = inspectionDirectory ?? IntegrationPaths.InspectionDirectory;
        _giveUp = giveUpAfter ?? TimeSpan.FromMinutes(30);
        _worker = Task.Run(RunAsync);
    }

    internal void Attach(CentralServerClient client, string deviceId) => _target = new Target(client, deviceId);

    internal void Detach(CentralServerClient client)
    {
        if (ReferenceEquals(_target?.Client, client)) _target = null;
    }

    // CAM2 검사 기록(상단·측면)을 볼 때마다 그 기록의 사진을 보낼 일로 남깁니다.
    internal void Observe(Cam2WorkEvent item)
    {
        try
        {
            using var message = JsonDocument.Parse(item.Message);
            var root = message.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            double? Number(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
            var occurred = DateTimeOffset.TryParse(Text("occurredAt"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var at) ? at : DateTimeOffset.Now;
            Job job;
            string name;
            if (Text("kind") == "CAM2_TOP" && Text("localProductId") is { } product && Id.IsMatch(product))
            {
                job = new("TOP", DateTime.UtcNow, occurred, product, null, null, null, null, null);
                name = "top-" + product + "-" + occurred.UtcTicks;
            }
            else if (Text("kind") == "CAM2_SIDE" && Id.IsMatch(item.EventId) &&
                     Number("startedMono") is { } started && Number("endedMono") is { } ended)
            {
                job = new("SIDE", DateTime.UtcNow, occurred, null, item.EventId, started, ended, null, null);
                name = "side-" + item.EventId;
            }
            else return;
            Directory.CreateDirectory(_queue);
            string path = Path.Combine(_queue, name + ".json");
            if (!File.Exists(path)) PcJournalFile.Write(path, job);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Status = "CAM2 사진 전송 준비 실패 · " + ex.Message;
        }
    }

    private async Task RunAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(700));
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                try { await SendPendingAsync(_stop.Token).ConfigureAwait(false); }
                catch (Exception ex) when (IsDeliveryFailure(ex))
                {
                    if (_stop.IsCancellationRequested) break;
                    Status = "CAM2 사진 전송 대기 · " + ex.Message;
                    await Task.Delay(5000, _stop.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private static bool IsDeliveryFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException
        or HttpRequestException or InvalidOperationException or OperationCanceledException;

    internal async Task SendPendingAsync(CancellationToken cancellation)
    {
        if (_target is not { } target || !Directory.Exists(_queue)) return;
        await _sending.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            string[]? sideLog = null;
            foreach (var path in Directory.GetFiles(_queue, "*.json").OrderBy(File.GetLastWriteTimeUtc))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_target, target)) return;
                Job? job;
                try { job = JsonSerializer.Deserialize<Job>(File.ReadAllBytes(path)); }
                catch (JsonException) { SetAside(path, "review"); continue; }
                if (job is null) { SetAside(path, "review"); continue; }
                // 다른 서버·장비로 보내기 시작한 사진은 그 대상에 연결될 때까지 남겨 둡니다.
                if (job.Server is not null && (job.Server != target.Client.ServerAddress || job.DeviceId != target.DeviceId)) continue;

                List<Photo>? photos;
                if (job.Type == "TOP") photos = FindTop(job);
                else
                {
                    sideLog ??= ReadSideLog();
                    photos = FindSide(job, sideLog);
                }
                if (photos is null)      // 아직 저장 전이거나 찾을 수 없음
                {
                    if (DateTime.UtcNow - job.QueuedUtc > _giveUp) SetAside(path, "missing");
                    continue;
                }
                if (photos.Count > 0 && job.Server is null)
                    PcJournalFile.Write(path, job with { Server = target.Client.ServerAddress, DeviceId = target.DeviceId });

                bool rejected = false;
                foreach (var photo in photos)
                {
                    byte[] bytes = await File.ReadAllBytesAsync(photo.Path, cancellation).ConfigureAwait(false);
                    var status = await target.Client.UploadCam2PhotoAsync(target.DeviceId, photo.ImageId, photo.Kind,
                        job.ProductId, job.SideEventId, bytes, cancellation).ConfigureAwait(false);
                    if (status is HttpStatusCode.OK or HttpStatusCode.Created) continue;
                    if (status is HttpStatusCode.Conflict or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity)
                    {
                        rejected = true;
                        continue;
                    }
                    throw new HttpRequestException(status == HttpStatusCode.NotFound
                        ? "중앙 서버에 CAM2 사진 수신 기능이 없습니다. 서버를 새 버전으로 실행하세요."
                        : $"서버가 HTTP {(int)status}로 응답했습니다.");
                }
                if (rejected) SetAside(path, "review");
                else
                {
                    File.Delete(path);
                    if (photos.Count > 0) Status = "CAM2 사진 전송 완료";
                }
            }
        }
        finally { _sending.Release(); }
    }

    // 상단: captures/all/<시각>_<제품 ID> 폴더. 폴더는 저장이 끝난 뒤에 한 번에 나타납니다.
    private List<Photo>? FindTop(Job job)
    {
        if (job.ProductId is not { } product) return null;
        var saved = Cam2CaptureEvidence.TopImages(_inspection, product, job.OccurredAt);
        if (saved is null) return null;
        var photos = new List<Photo>();
        foreach (var (name, kind) in TopPhotos)
            if (saved.TryGetValue(name, out string? path))
                photos.Add(new Photo($"C2P-{product}-{kind}", kind, path));
        return photos;
    }

    private string[] ReadSideLog()
    {
        string log = Path.Combine(_inspection, "Side", "gauge_edge_comparison.jsonl");
        if (!File.Exists(log)) return [];
        using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // 최근 기록만 봅니다(파일이 커져도 읽는 양이 늘지 않게).
        const int Tail = 1024 * 1024;
        if (stream.Length > Tail) stream.Seek(-Tail, SeekOrigin.End);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    // 측면: 측정 기록(시작·끝 시각이 같은 줄)이 가리키는 대표 사진. 대표 사진이 없는 측정은 빈 목록입니다.
    private List<Photo>? FindSide(Job job, string[] log)
    {
        for (int i = log.Length - 1; i >= 0; i--)
        {
            var found = Cam2CaptureEvidence.SideLine(_inspection, job.OccurredAt, job.StartedMono!.Value, job.EndedMono!.Value, log[i]);
            if (!found.Matched) continue;
            if (found.Path is null) return [];
            return File.Exists(found.Path) ? [new Photo(job.SideEventId + "-SIDE", "SIDE", found.Path)] : null;
        }
        return null;
    }

    private void SetAside(string path, string folder)
    {
        string target = Path.Combine(_queue, folder);
        Directory.CreateDirectory(target);
        File.Move(path, Path.Combine(target, Path.GetFileName(path)), overwrite: true);
        Status = folder == "missing" ? "CAM2 검사 사진을 찾지 못한 기록이 있습니다" : "CAM2 사진 확인 필요 (review)";
    }

    public ValueTask DisposeAsync()
    {
        lock (_stop) return new(_shutdown ??= FinishAsync());
    }

    private async Task FinishAsync()
    {
        _stop.Cancel();
        await _worker.ConfigureAwait(false);
        // 종료할 때 남은 사진을 잠깐 더 보냅니다. 못 보낸 것은 다음 실행에서 이어집니다.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await Task.Run(() => SendPendingAsync(limit.Token)).ConfigureAwait(false); }
        catch (Exception ex) when (IsDeliveryFailure(ex)) { Status = "종료 시 남은 CAM2 사진은 PC에 보관 · 다음 연결에서 전송"; }
        _stop.Dispose();
    }
}
