using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace VisionCell.Wpf.Archive;

internal sealed class ArchiveService : IDisposable
{
    private readonly string root;

    private readonly ArchiveStore store;
    private readonly string inspectionDirectory;
    private readonly CaptureLocations captureLocations;

    private readonly Action<string?> report;

    private readonly List<HistoryRow> pending = new List<HistoryRow>();
    private readonly System.Collections.Concurrent.ConcurrentQueue<VerifiedPlacement> incomingPlacements = new();
    private readonly List<VerifiedPlacement> pendingPlacements = [];

    private readonly AutoResetEvent wake = new AutoResetEvent(initialState: false);

    private readonly Thread worker;

    private volatile bool stopping;

    private string? previousMessage;

    public ArchiveService(string root, Action<string?> report, string? inspectionDirectory = null)
    {
        this.root = Path.GetFullPath(root);
        store = new ArchiveStore(this.root);
        this.report = report;
        this.inspectionDirectory = inspectionDirectory ?? IntegrationPaths.InspectionDirectory;
        captureLocations = new CaptureLocations(this.inspectionDirectory);
        worker = new Thread(Work)
        {
            IsBackground = true,
            Name = "VisionCell daily reports"
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    internal void Capture(Cam2WorkEvent item)
    {
        if (Cam2ArchiveDetail.FromFinal(item) is { } row) CaptureBatch([row]);
    }

    internal void Restore(IReadOnlyList<Cam2WorkEvent> items) => CaptureBatch(Cam2ArchiveDetail.FromJournal(items));

    internal IReadOnlyDictionary<string, long> ReserveDisplaySequences(Cam2Inspection[] inspections)
    {
        try
        {
            return store.ReserveDisplaySequences(inspections.OrderBy(row => row.CapturedAt)
                .Select(row => (Cam2WorkEvent.FinalEventId(row), row.DisplayDay, (long?)null)));
        }
        catch (Exception ex) when (ReportStatistics.IsReadError(ex))
        {
            SetStatus("제품 표시 ID 저장 대기 · " + ex.Message);
            return new Dictionary<string, long>();
        }
    }

    internal void RecordPlacement(string inspectionKey, string? palletId, int slot)
    {
        if (stopping || !inspectionKey.StartsWith("C2F-", StringComparison.Ordinal) || slot is < 1 or > 6) return;
        var pallet = string.IsNullOrWhiteSpace(palletId) ? null : palletId.Trim();
        incomingPlacements.Enqueue(new(inspectionKey, pallet, slot));
        wake.Set();
    }

    private void CaptureBatch(IEnumerable<HistoryRow> rows)
    {
        lock (pending)
        {
            if (stopping) return;
            pending.AddRange(rows);
            if (pending.Count == 0) return;
            FlushPending();
            wake.Set();
        }
    }

    public bool FlushPending()
    {
        lock (pending)
        {
            while (incomingPlacements.TryDequeue(out var placement)) pendingPlacements.Add(placement);
            if (pending.Count == 0 && pendingPlacements.Count == 0)
            {
                return true;
            }
            try
            {
                if (pending.Count > 0) store.Append(pending);
                pending.Clear();
                if (pendingPlacements.Count > 0) store.SavePlacements(pendingPlacements);
                pendingPlacements.Clear();
                return true;
            }
            catch (Exception ex)
            {
                SetStatus($"검사·적재 기록 저장 대기 {pending.Count + pendingPlacements.Count}건 · {ex.Message}");
                return false;
            }
        }
    }

    private void SetStatus(string? message)
    {
        lock (wake)
        {
            if (!(previousMessage == message))
            {
                previousMessage = message;
                report(message);
            }
        }
    }

    private void Work()
    {
        string text = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
        using Mutex mutex = new Mutex(initiallyOwned: false, "Local\\VisionCell.Reports." + text);
        while (true)
        {
            try
            {
                if (FlushPending())
                {
                    bool flag;
                    try
                    {
                        flag = mutex.WaitOne(0);
                    }
                    catch (AbandonedMutexException)
                    {
                        flag = true;
                    }
                    if (flag)
                    {
                        try
                        {
                            PublishDays();
                            SavePictures();
                        }
                        finally
                        {
                            mutex.ReleaseMutex();
                        }
                    }
                }
            }
            catch (Exception ex2)
            {
                SetStatus("자동 저장 재시도 중 · " + ex2.Message);
            }
            if (stopping)
            {
                break;
            }
            wake.WaitOne(TimeSpan.FromSeconds(3.0));
        }
    }

    private void PublishDays()
    {
        string? failure = null;
        foreach (PendingDay item in store.Pending())
        {
            string path = ReportHistory.FilePath(root, item.Day);
            (long, long)? tuple;
            List<HistoryRow> rows;
            try
            {
                tuple = FileStamp(path);
                var stored = store.Read(item);
                var exported = tuple.HasValue ? ReportHistory.ReadFile(path,
                    DateTime.ParseExact(item.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture), stored) : [];
                var storedKeys = stored.Select(row => row.Key).ToHashSet();
                var exportOnly = exported.Where(row => row.IsLive && !storedKeys.Contains(row.Key)).DistinctBy(row => row.Key);
                rows = stored.Concat(store.WithDisplaySequences(exportOnly)).OrderByDescending(row => row.Ticks).ToList();
            }
            catch (Exception ex)
            {
                failure ??= item.Day + " 파일 확인 대기 · " + ex.Message;
                continue;
            }
            bool[] array = new bool[2] { false, true };
            foreach (bool flag in array)
            {
                if ((flag ? item.Pdf : item.Excel) >= item.Last)
                {
                    continue;
                }
                string value = (flag ? "PDF" : "Excel");
                try
                {
                    string text2 = ReportHistory.FilePath(root, item.Day, flag);
                    Directory.CreateDirectory(Path.GetDirectoryName(text2)!);
                    string text3 = text2 + ".tmp";
                    try
                    {
                        using (FileStream fileStream = new FileStream(text3, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                        {
                            if (flag)
                            {
                                Reports.WritePdf(fileStream, item.Day, rows);
                            }
                            else
                            {
                                Reports.WriteExcel(fileStream, rows);
                            }
                            fileStream.Flush(flushToDisk: true);
                        }
                        if (FileStamp(path) != tuple)
                            throw new IOException("저장 중 Excel 파일이 변경되었습니다. 최신 파일을 다시 읽습니다.");
                        var newStamp = FileStamp(text3);
                        File.Move(text3, text2, overwrite: true);
                        if (!flag) tuple = newStamp;
                    }
                    finally
                    {
                        File.Delete(text3);
                    }
                    store.MarkExported(item, flag);
                }
                catch (Exception ex2)
                {
                    failure ??= $"{item.Day} {value} 저장 대기 · {ex2.Message}";
                }
            }
        }
        lock (pending)
        {
            if (pending.Count == 0)
            {
                SetStatus(failure);
            }
        }
    }

    // Both channels save PNG capture files. Keep a stable local copy per occurrence
    // so the archived inspection survives moving or replacing the camera installation.
    internal static string PicturePath(string root, string day, string key, bool side)
    {
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(root, "검사자료", day, digest, side ? "측면.png" : "상단.png");
    }

    internal static string TopFramesPath(string root, string day, string key) =>
        Path.ChangeExtension(PicturePath(root, day, key, false), ".json");

    internal static string QrPicturePath(string root, string day, string key) =>
        Path.Combine(Path.GetDirectoryName(PicturePath(root, day, key, false))!, "QR.png");

    internal static Cam2TopFrames? ReadTopFrames(string root, string day, string key, string product)
    {
        string file = TopFramesPath(root, day, key);
        if (!File.Exists(file)) return null;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var frames = JsonSerializer.Deserialize<Cam2TopFrames>(stream);
            return frames?.ProductId == product && frames.CapturedAt != default &&
                key == FormattableString.Invariant($"C2F-{product}-{frames.CapturedAt.UtcTicks}") ? frames : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private bool SaveUpperPictures(string day, string key, string product, Cam2ArchiveDetail detail)
    {
        string appearance = PicturePath(root, day, key, false);
        string qr = QrPicturePath(root, day, key);
        string manifest = TopFramesPath(root, day, key);
        var archived = ReadTopFrames(root, day, key, product);
        bool Complete() => archived != null && File.Exists(appearance) &&
            (archived.QrStatus == "NO_QR" || archived.SameFrame || archived.DifferentFrames && File.Exists(qr));
        if (Complete()) return true;
        foreach (var camera in captureLocations.ForUpperCamera())
        {
            Cam2TopCapture? capture;
            try { capture = Cam2CaptureEvidence.ReadTop(camera, product, detail.CapturedAt); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { continue; }
            if (capture == null) continue;
            var frames = capture.Frames with { QrStatus = capture.Frames.QrStatus ?? detail.QrStatus };
            if (archived?.AppearanceFrame is { } main && main != frames.AppearanceFrame ||
                archived?.QrFrame is { } decoded && decoded != frames.QrFrame) continue;
            CopyPicture(appearance, () => capture.Appearance ?? (frames.SameFrame ? capture.Qr : null));
            if (frames.DifferentFrames && frames.QrStatus != "NO_QR")
                CopyPicture(qr, () => capture.Qr);
            if (frames != archived)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
                string temp = manifest + ".tmp";
                try
                {
                    File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(frames));
                    File.Move(temp, manifest, overwrite: true);
                    archived = frames;
                }
                finally { File.Delete(temp); }
            }
            if (Complete()) return true;
        }
        return false;
    }

    private void SavePictures()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var row in store.DueMedia(now))
        {
            try
            {
                bool top = SaveUpperPictures(row.Day, row.Key, row.Product, row.Detail);
                bool side = !row.Detail.HasSideLocator || CopyPicture(PicturePath(root, row.Day, row.Key, true),
                    () => Cam2CaptureEvidence.Side(inspectionDirectory, row.Detail.SideOccurredAt!.Value,
                        row.Detail.StartedMono!.Value, row.Detail.EndedMono!.Value));
                if (top && side)
                {
                    store.ScheduleMedia(row.Key, long.MaxValue);
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                SetStatus("검사 사진 저장 대기 · " + ex.Message);
            }
            // Queued on disk across releases. Late files get fast initial retries,
            // missing historical captures settle to a six-hour retry interval.
            long delay = Math.Min(21600, 2L << Math.Min(row.Attempts, 14));
            store.ScheduleMedia(row.Key, now + delay);
        }
    }

    private static bool CopyPicture(string target, Func<string?> locate)
    {
        if (File.Exists(target)) return true;
        if (locate() is not { } source) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temp = target + ".tmp";
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (input.Length == 0) return false;
                input.CopyTo(output);
                output.Flush(true);
            }
            File.Move(temp, target);
            return true;
        }
        finally { File.Delete(temp); }
    }

    public void Dispose()
    {
        stopping = true;
        wake.Set();
        if (worker.Join(TimeSpan.FromSeconds(5.0)))
        {
            wake.Dispose();
        }
    }

    private static (long Length, long Modified)? FileStamp(string path)
    {
        FileInfo fileInfo = new FileInfo(path);
        if (!fileInfo.Exists)
        {
            return null;
        }
        return (fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks);
    }
}
