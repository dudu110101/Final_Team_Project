using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace VisionCell.Wpf;

internal static class Agv2WorkDelivery
{
    private static readonly JsonSerializerOptions MessageJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static async Task<string> ForwardAsync(CentralServerClient server, string deviceId, string journal,
        Func<string, long, CancellationToken, Task<Agv2Snapshot>> read, CancellationToken cancellation, string? folder = null)
    {
        string directory = JournalDirectory(server.ServerAddress, deviceId, journal, folder);
        var result = await SendPageAsync(server, deviceId, journal, read, cancellation, directory).ConfigureAwait(false);
        return result.Notice;
    }

    private static string JournalDirectory(string address, string deviceId, string journal, string? folder)
    {
        string key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { address, deviceId, journal })));
        return Path.Combine(folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VisionCell", "AGV2Events"), key);
    }

    // The operator may have logged out (releasing the Pi) before closing the program.
    internal static void RememberOutstanding(string address, string deviceId, string journal, long observed, string? folder = null)
    {
        string directory = JournalDirectory(address, deviceId, journal, folder);
        Directory.CreateDirectory(directory);
        string tail = Path.Combine(directory, "retry-through.json");
        if (observed > ReadSequence(tail)) PcJournalFile.Write(tail, observed);
    }

    private static long ReadSequence(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<long>(File.ReadAllText(path)) : 0;

    internal static async Task FinishAtShutdownAsync(string address, CentralServerClient? server, string deviceId, string journal, long observed,
        Func<string, long, CancellationToken, Task<Agv2Snapshot>> read, CancellationToken cancellation, string? folder = null)
    {
        string directory = JournalDirectory(address, deviceId, journal, folder);
        RememberOutstanding(address, deviceId, journal, observed, folder);
        if (server is null) return;
        while ((await SendPageAsync(server, deviceId, journal, read, cancellation, directory).ConfigureAwait(false)).More) { }
    }

    private static async Task<(string Notice, bool More)> SendPageAsync(CentralServerClient server, string deviceId, string journal,
        Func<string, long, CancellationToken, Task<Agv2Snapshot>> read, CancellationToken cancellation, string directory)
    {
        cancellation.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        using var sender = new FileStream(Path.Combine(directory, "sending.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string checkpoint = Path.Combine(directory, "cursor.json");
        string tail = Path.Combine(directory, "retry-through.json");
        long through = ReadSequence(tail);
        long cursor = ReadSequence(checkpoint);
        var page = await read(journal, cursor, cancellation).ConfigureAwait(false);
        if (page.JournalId != journal) return ("라파 이력 변경 · 새 이력 확인 중", false);
        var items = page.Events.Take(CentralServerClient.MaxBatchSize).ToArray();
        if (items.Length == 0)
            return ("중앙 서버 운행 이력 연동 중", false);
        long previous = cursor;
        foreach (var item in items)
        {
            if (item.Sequence <= previous || string.IsNullOrWhiteSpace(item.EventId))
                throw new InvalidDataException("라파 운행 이력의 순서 또는 이벤트 ID를 확인하세요.");
            previous = item.Sequence;
        }
        var batch = items.Select(item =>
        {
            string message = JsonSerializer.Serialize(new
            {
                message = item.Message, occurredAt = item.OccurredAt, jobId = item.JobId,
                position = item.Position, servoAngle = item.Angle, eventType = item.Kind,
            }, MessageJson);
            return new PcWorkItem(item.EventId, new { item.EventId, DeviceId = deviceId, Stage = "운반",
                Result = item.Kind, Message = message, Source = "LIVE" });
        }).ToArray();
        if (previous > through) PcJournalFile.Write(tail, previous);
        var outcomes = await server.SendWorkBatchAsync(batch, cancellation).ConfigureAwait(false);
        int reviewed = 0;
        long last = cursor;
        for (int i = 0; i < items.Length; i++)
        {
            // Never advance over an unknown ACK. Later successes replay by stable ID on the next poll.
            if (outcomes[i] == PcWorkOutcome.Pending) break;
            if (outcomes[i] == PcWorkOutcome.Review)
            {
                string review = Path.Combine(directory, "review");
                Directory.CreateDirectory(review);
                PcJournalFile.Write(Path.Combine(review, items[i].Sequence + ".json"), new
                    { Server = server.ServerAddress, DeviceId = deviceId, Journal = journal, Event = items[i] });
                reviewed++;
            }
            last = items[i].Sequence;
        }
        if (last > cursor) PcJournalFile.Write(checkpoint, last);
        if (outcomes.Contains(PcWorkOutcome.Pending)) return ("일부 운행 이력 수신 확인 대기 · 라파 보관", false);
        bool more = items.Length == CentralServerClient.MaxBatchSize;
        return (reviewed > 0 ? $"운행 이력 {reviewed}건 확인 필요 · PC 보관" : $"운행 이력 {items.Length}건 서버 저장 확인", more);
    }
}
