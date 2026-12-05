using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VisionCell.Wpf.PalletArm;

namespace VisionCell.Wpf;

// The property names also match CAM3 records written by earlier releases.
internal sealed record PendingPcEvent<T>(T Event, Cam3ServerBinding? Binding);
internal sealed class PcRecordRejectedException(string message) : Exception(message);

internal interface IPcEventTransport
{
    string ServerAddress { get; }
    Task<PcWorkOutcome[]> SendWorkBatchAsync(IReadOnlyList<PcWorkItem> batch, CancellationToken cancellation);
}

internal abstract class PcEventOutbox<T, TTransport> : IAsyncDisposable
    where T : class where TTransport : class, IPcEventTransport
{
    protected static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const string LatestPrefix = "latest-";
    private const string PendingSuffix = ".pending.event.json";
    private const string SendingSuffix = ".sending.event.json";
    private readonly object _capture = new();
    private readonly int _minimumBatch;     // 이만큼 모이면 전송
    private readonly SemaphoreSlim _session = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private Task? _shutdown;
    private readonly HashSet<string> _retryFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<T, Cam3ServerBinding, PcWorkItem?> _workItem;
    private readonly Func<T, string?>? _eventDeviceId;
    private readonly Func<TTransport, T, Cam3ServerBinding, CancellationToken, Task>? _deliverImmediate;
    private volatile TTransport? _transport;
    private volatile Cam3ServerBinding? _binding;
    private long _sequence;
    private int _disposing;
    private volatile string _status = "서버 장비 자동 확인 대기 · 기록은 PC에 보관";

    private int _reviewCount;
    public string Status => _reviewCount > 0 ? $"{_status} · 확인 필요 {_reviewCount}건 (review)" : _status;
    public string? DeviceId => _binding?.DeviceId;
    protected Cam3ServerBinding? Binding => _binding;
    public event Action? StatusChanged;
    internal string Folder { get; }

    protected PcEventOutbox(string folderName, string? folder, Func<T, Cam3ServerBinding, PcWorkItem?> workItem,
        Func<TTransport, T, Cam3ServerBinding, CancellationToken, Task>? deliverImmediate = null, Func<Cam3ServerBinding, bool>? useSavedBinding = null,
        int minimumBatch = CentralServerClient.MinBatchSize, Func<T, string?>? eventDeviceId = null)
    {
        _minimumBatch = minimumBatch;
        _eventDeviceId = eventDeviceId;
        Folder = folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", folderName);
        _workItem = workItem;
        _deliverImmediate = deliverImmediate;
        try
        {
            // Only pre-existing journal files bypass the normal threshold after a restart.
            if (Directory.Exists(Folder))
                _retryFiles.UnionWith(Directory.GetFiles(Folder, "*.event.json"));
            var config = Path.Combine(Folder, "server-binding.json");
            if (File.Exists(config) && Read<Cam3ServerBinding>(config) is { } saved && (useSavedBinding?.Invoke(saved) ?? true))
                _binding = saved;
            string review = Path.Combine(Folder, "review");
            if (Directory.Exists(review)) _reviewCount = Directory.GetFiles(review, "*.json").Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        _worker = Task.Run(RunAsync);
    }

    protected bool Store(string eventId, T item, bool latestState = false)
    {
        try
        {
            lock (_capture)
            {
                Directory.CreateDirectory(Folder);
                var binding = _binding;
                if (binding is not null && _eventDeviceId?.Invoke(item) is { } id && id != binding.DeviceId) binding = null;
                string name = latestState ? LatestFile(binding) : JournalFile(eventId);
                PcJournalFile.Write(Path.Combine(Folder, name), new PendingPcEvent<T>(item, binding), Json);
            }
            SetStatus("작업 기록 PC 저장 완료 · 서버 전송 대기");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("작업 기록 저장 실패 · " + ex.Message);
            return false;
        }
    }

    private string JournalFile(string eventId)
    {
        // Existing CAM3 IDs are GUIDs. Keep those audit filenames and avoid using arbitrary input as a path.
        string suffix = Guid.TryParse(eventId, out var id) ? id.ToString("N") : Guid.NewGuid().ToString("N");
        return $"{DateTime.UtcNow.Ticks:D19}-{++_sequence:D8}-{suffix}.event.json";
    }

    private static string LatestFile(Cam3ServerBinding? binding)
    {
        if (binding is null) return LatestPrefix + "0" + PendingSuffix;
        // Length-delimit the address so device IDs can contain any character.
        string destination = binding.Address.Length + ":" + binding.Address + binding.DeviceId;
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(destination)));
        return LatestPrefix + "1-" + key + PendingSuffix;
    }

    protected async Task AttachDeviceAsync(TTransport transport, string deviceId, string? palletId, int? schemaVersion = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) throw new InvalidOperationException("서버에 등록된 장비 ID를 확인하세요.");
        await _session.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposing) != 0) throw new ObjectDisposedException(GetType().Name);
            var binding = new Cam3ServerBinding(transport.ServerAddress, deviceId, string.IsNullOrWhiteSpace(palletId) ? null : palletId.Trim())
                { SchemaVersion = schemaVersion };
            lock (_capture)
            {
                Directory.CreateDirectory(Folder);
                PcJournalFile.Write(Path.Combine(Folder, "server-binding.json"), binding, Json);
                _binding = binding;
            }
            _transport = transport;
            SetStatus("서버 기록 전송 연결됨");
        }
        finally { _session.Release(); }
    }

    public async Task DetachAsync(TTransport? owner)
    {
        await _session.WaitAsync().ConfigureAwait(false);
        try
        {
            if (owner is null || ReferenceEquals(_transport, owner))
            {
                _transport = null;
                SetStatus("서버 전송 중지 · 미전송 기록 PC 보관");
            }
        }
        finally { _session.Release(); }
    }

    private async Task RunAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                if (_transport is null) continue;
                try { await SendBatchAsync(_stop.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
                    or HttpRequestException or InvalidOperationException or OperationCanceledException)
                {
                    if (_stop.IsCancellationRequested) break;
                    SetStatus("서버 전송 대기 · 기록 보관 중 · " + ex.Message);
                    await Task.Delay(4500, _stop.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task<bool> SendBatchAsync(CancellationToken cancellation, bool closing = false)
    {
        // Only one sender may claim or acknowledge a file, including across PC processes.
        using var sender = new FileStream(Path.Combine(Folder, "sending.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var paths = Directory.GetFiles(Folder, "*.event.json");
        Array.Sort(paths, (left, right) =>
        {
            // A backlog of gear history must not delay a live heartbeat.
            bool leftState = Path.GetFileName(left).StartsWith(LatestPrefix, StringComparison.Ordinal);
            bool rightState = Path.GetFileName(right).StartsWith(LatestPrefix, StringComparison.Ordinal);
            return leftState == rightState ? StringComparer.Ordinal.Compare(left, right) : rightState.CompareTo(leftState);
        });
        await _session.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_transport is not { } transport || _binding is not { } selected) return false;
            var work = new List<PcWorkItem>();
            var files = new List<string>();
            int processed = 0;
            bool otherDestination = false;
            foreach (var path in paths)
            {
                cancellation.ThrowIfCancellationRequested();
                string? claimed = Claim(path, selected);
                if (claimed is null) continue;
                PendingPcEvent<T>? pending;
                try { pending = Read<PendingPcEvent<T>>(claimed); }
                catch (JsonException ex) { MoveToReview(claimed, ex.Message); continue; }
                if (pending?.Event is null) { MoveToReview(claimed, "이벤트가 비어 있습니다."); continue; }
                if (_eventDeviceId?.Invoke(pending.Event) is { } id && id != selected.DeviceId)
                {
                    otherDestination = true;
                    continue;
                }
                if (pending.Binding is null)
                {
                    // Commit the first destination before POST. No pallet is inferred retroactively.
                    pending = pending with { Binding = selected with { PalletId = null } };
                    PcJournalFile.Write(claimed, pending, Json);
                }
                if (pending.Binding.Address != selected.Address || pending.Binding.DeviceId != selected.DeviceId)
                {
                    otherDestination = true;
                    continue;
                }
                try
                {
                    if (_workItem(pending.Event, pending.Binding) is { } item)
                    {
                        if (work.Count < CentralServerClient.MaxBatchSize)
                        {
                            work.Add(item);
                            files.Add(claimed);
                        }
                        if (_deliverImmediate is null && work.Count == CentralServerClient.MaxBatchSize) break;
                    }
                    else if (_deliverImmediate is not null)
                    {
                        await _deliverImmediate(transport, pending.Event, pending.Binding, cancellation).ConfigureAwait(false);
                        Archive(claimed);
                        processed++;
                    }
                }
                catch (Exception ex) when (ex is PcRecordRejectedException or InvalidDataException)
                {
                    MoveToReview(claimed, ex.Message);
                }
            }
            int waiting = work.Count;
            if (!closing && work.Count < _minimumBatch)
            {
                for (int i = files.Count - 1; i >= 0; --i)
                {
                    if (_retryFiles.Contains(files[i])) continue;
                    files.RemoveAt(i);
                    work.RemoveAt(i);
                }
            }
            if (work.Count == 0)
            {
                if (waiting > 0) SetStatus($"작업 기록 {waiting}건 PC 보관 · {_minimumBatch}건부터 전송");
                else if (otherDestination) SetStatus("다른 서버·장비에 연결된 대기 기록이 있습니다 · 기존 대상 연결 필요");
                else if (processed > 0) SetStatus("서버 전송 완료");
                return false;
            }

            _retryFiles.UnionWith(files);
            var outcomes = await transport.SendWorkBatchAsync(work, cancellation).ConfigureAwait(false);
            int confirmed = 0;
            for (int i = 0; i < files.Count; i++)
            {
                switch (outcomes[i])
                {
                    case PcWorkOutcome.Stored:
                        Archive(files[i]);
                        _retryFiles.Remove(files[i]);
                        confirmed++;
                        break;
                    case PcWorkOutcome.Review:
                        MoveToReview(files[i], "서버 입력 형식 또는 이벤트 ID 충돌");
                        _retryFiles.Remove(files[i]);
                        break;
                }
            }
            SetStatus($"작업 기록 {work.Count}건 전송 · 저장 확인 {confirmed}건");
            if (outcomes.Any(outcome => outcome == PcWorkOutcome.Pending))
                throw new IOException("일부 작업 기록의 저장 확인을 기다립니다.");
            return work.Count == CentralServerClient.MaxBatchSize;
        }
        finally { _session.Release(); }
    }

    private void MoveToReview(string path, string reason)
    {
        string review = Path.Combine(Folder, "review");
        Directory.CreateDirectory(review);
        File.Move(path, Path.Combine(review, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(path)));
        Interlocked.Increment(ref _reviewCount);
        SetStatus("기록 확인 필요 · " + reason);
    }

    private void Archive(string path)
    {
        if (Path.GetFileName(path).StartsWith(LatestPrefix, StringComparison.Ordinal))
            File.Delete(path); // Live snapshots have no historical archive.
        else
        {
            string archive = Path.Combine(Folder, "sent");
            Directory.CreateDirectory(archive);
            File.Move(path, Path.Combine(archive, Path.GetFileName(path)), overwrite: true);
        }
    }

    private static string? Claim(string path, Cam3ServerBinding binding)
    {
        string name = Path.GetFileName(path);
        if (!name.StartsWith(LatestPrefix, StringComparison.Ordinal) || !name.EndsWith(PendingSuffix, StringComparison.Ordinal))
            return path;
        if (name != LatestFile(null) && name != LatestFile(binding)) return null;
        // Keep the posted ID immutable until ACK. Capture can replace the separate pending slot during network I/O.
        string claimed = path[..^PendingSuffix.Length] + SendingSuffix;
        if (File.Exists(claimed)) return null;
        File.Move(path, claimed);
        return claimed;
    }

    private static TValue? Read<TValue>(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<TValue>(stream, Json);
    }

    private void SetStatus(string value)
    {
        if (_status == value) return;
        _status = value;
        try { StatusChanged?.Invoke(); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }

    public ValueTask DisposeAsync()
    {
        lock (_capture) return new(_shutdown ??= FinishAsync());
    }

    private async Task FinishAsync()
    {
        Interlocked.Exchange(ref _disposing, 1);
        _stop.Cancel();
        await _worker.ConfigureAwait(false);
        _stop.Dispose();
        if (_transport is null) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await Task.Run(async () =>
            {
                while (await SendBatchAsync(limit.Token, closing: true).ConfigureAwait(false)) { }
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
            or HttpRequestException or InvalidOperationException or OperationCanceledException)
        {
            SetStatus("종료 시 미전송 기록 PC 보관 · 다음 연결에서 재전송");
        }
    }
}

internal static class PcJournalFile
{
    internal static void Write<TValue>(string path, TValue value, JsonSerializerOptions? options = null)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, value, options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
