using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using VisionCell.Wpf;
using VisionCell.Wpf.PalletArm;

internal static class ShutdownDeliveryChecks
{
    private sealed class Receiver : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<string[]> Batches = new();
        internal bool Offline;
        internal bool LoseNextReply;
        internal readonly HashSet<string> Stored = [];
        private bool _cam2Registered;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/devices" && request.Method == HttpMethod.Get)
            {
                object[] devices = _cam2Registered
                    ? [new { device_id = "CAM2-INSPECTION", device_type = "INSPECTION_CAMERA", name = "CAM2" }]
                    : [];
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(devices) };
            }
            if (request.RequestUri!.AbsolutePath == "/devices" && request.Method == HttpMethod.Post)
            {
                using var device = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                if (device.RootElement.GetProperty("device_id").GetString() != "CAM2-INSPECTION" ||
                    device.RootElement.GetProperty("device_type").GetString() != "INSPECTION_CAMERA")
                    throw new Exception("unexpected CAM2 registration request");
                _cam2Registered = true;
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            if (request.RequestUri!.AbsolutePath != "/pc-events/batch") throw new Exception("Unexpected route");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var ids = body.RootElement.GetProperty("events").EnumerateArray()
                .Select(row => row.GetProperty("event_id").GetString()!).ToArray();
            Batches.Enqueue(ids);
            if (Offline) throw new HttpRequestException("offline");
            var rows = ids.Select((id, index) => new { index, event_id = id, status = Stored.Add(id) ? "stored" : "duplicate" }).ToArray();
            if (LoseNextReply) { LoseNextReply = false; throw new HttpRequestException("lost ACK"); }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { results = rows }) };
        }
    }

    private static void Record(Cam2EventOutbox box, string id)
    {
        if (!box.Capture(new(id, null, "OK", "test"))) throw new Exception("capture failed");
    }

    private static async Task Until(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(25, limit.Token);
    }

    internal static async Task RunAsync()
    {
        string root = Directory.CreateTempSubdirectory("VisionCell-shutdown-").FullName;
        try
        {
            var receiver = new Receiver();
            using var client = new CentralServerClient(new Uri("http://visioncell.test/"), receiver);
            var box = new Cam2EventOutbox(root, minimumBatch: 10);
            await box.AttachAsync(client, "CAM2");
            for (int i = 0; i < 9; i++) Record(box, "regular-" + i);
            await Until(() => box.Status.Contains("9건"));
            if (!receiver.Batches.IsEmpty) throw new Exception("sent below normal threshold");
            Record(box, "regular-9");
            await Until(() => Directory.Exists(Path.Combine(root, "sent")) && Directory.GetFiles(Path.Combine(root, "sent")).Length == 10);
            Record(box, "tail");
            receiver.LoseNextReply = true;
            await box.DisposeAsync();
            if (!receiver.Batches.TryPeek(out var first) || first.Length != 10 ||
                !receiver.Batches.Any(batch => batch.SequenceEqual(new[] { "tail" })))
                throw new Exception("normal close did not send the final single record");

            var offline = new Cam2EventOutbox(root, minimumBatch: 10);
            Record(offline, "offline");
            await offline.DisposeAsync();
            var next = new Cam2EventOutbox(root, minimumBatch: 10);
            Record(next, "fresh");
            await next.AttachAsync(client, "CAM2");
            await Until(() => Directory.GetFiles(Path.Combine(root, "sent")).Length == 12);
            if (receiver.Batches.Any(batch => batch.Contains("fresh"))) throw new Exception("fresh record joined a subminimum recovery batch");
            await next.DisposeAsync();
            if (receiver.Stored.Count != 13 || Directory.GetFiles(root, "*.event.json").Length != 0)
                throw new Exception("failed to recover all unique records");

            var many = new Cam2EventOutbox(root, minimumBatch: 10);
            for (int i = 0; i < 103; i++) Record(many, "many-" + i);
            await many.AttachAsync(client, "CAM2");
            await many.DisposeAsync();
            if (receiver.Stored.Count != 116 || receiver.Batches.Any(batch => batch.Length is < 1 or > 100))
                throw new Exception("shutdown left a partial page behind");
            await AgvAsync(client, receiver, Path.Combine(root, "agv"));
            await SingleCameraRecordsAsync(client, receiver, root);
            Console.WriteLine("PASS: 9 wait, 10 send, shutdown tail, offline restart, duplicate ACK, 103 in pages.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task SingleCameraRecordsAsync(CentralServerClient client, Receiver receiver, string root)
    {
        await using var cam1 = new Cam1EventOutbox(Path.Combine(root, "cam1"));
        await cam1.AttachAsync(client, "CAM1-SUPPLY", new ServerHealth("ok", "connected", 5, true));
        var now = DateTimeOffset.UtcNow;
        cam1.Capture("cam1-single", "공급", "COMPLETED", JsonSerializer.Serialize(new
        {
            eventType = "SUPPLY_FINISHED", occurredAt = now, startedAt = now.AddSeconds(-1),
            operationId = Guid.NewGuid(), gear = 1, mode = "SINGLE"
        }));
        await Until(() => receiver.Batches.Any(batch => batch.SequenceEqual(["cam1-single"])));

        await using var cam3 = new Cam3EventOutbox(Path.Combine(root, "cam3"));
        await cam3.AttachAsync(client, "CAM3-ARM", null);
        cam3.Capture(new Cam3WorkEvent("cam3-single", DateTimeOffset.UtcNow, null, "done", "적재",
            "OK", "single", null, 1, null, null, null, null, null));
        await Until(() => receiver.Batches.Any(batch => batch.SequenceEqual(["cam3-single"])));

        await using var cam2 = new Cam2EventOutbox(Path.Combine(root, "cam2"));
        cam2.Capture(new("C2F-unbound", null, "NG", "saved before device registration"));
        if (StationViewModel.ResolveCam2Device(await client.ReadDevicesAsync(default)) is not null)
            throw new Exception("unexpected CAM2 device before registration");
        await client.RegisterCam2DeviceAsync(default);
        var device = StationViewModel.ResolveCam2Device(await client.ReadDevicesAsync(default))
            ?? throw new Exception("CAM2 registration was not discovered");
        await cam2.AttachAsync(client, device.DeviceId);
        await Until(() => receiver.Batches.Any(batch => batch.SequenceEqual(["C2F-unbound"])));
        Console.WriteLine("PASS: immediate CAM1/CAM3 and CAM2 journal replay after device registration.");
    }

    private static async Task AgvAsync(CentralServerClient client, Receiver receiver, string folder)
    {
        var history = new List<Agv2Event>();
        void Add(int n)
        {
            for (int i = 0; i < n; i++)
            {
                int seq = history.Count + 1;
                history.Add(new(seq, "agv-" + seq, null, "stop", "home", null, null, DateTimeOffset.UtcNow));
            }
        }
        Task<Agv2Snapshot> Read(string journal, long cursor, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var page = history.Where(x => x.Sequence > cursor).Take(100).ToArray();
            return Task.FromResult(new Agv2Snapshot(journal, page.LastOrDefault()?.Sequence ?? cursor,
                "idle", "home", "", null, null, null, true, page));
        }
        Task<string> Poll() => Agv2WorkDelivery.ForwardAsync(client, "AGV2", "journal", Read, default, folder);
        Task Close(CentralServerClient? connected) => Agv2WorkDelivery.FinishAtShutdownAsync(client.ServerAddress,
            connected, "AGV2", "journal", history.Count, Read, default, folder);

        Add(1);
        await Poll();
        if (!receiver.Stored.Contains("agv-1")) throw new Exception("a single AGV record was not sent during operation");
        Add(6);
        await Close(null);
        Add(1);
        receiver.Offline = true;
        try { await Poll(); throw new Exception("expected disconnected server"); }
        catch (HttpRequestException) { }
        receiver.Offline = false;
        await Poll();
        if (!receiver.Stored.Contains("agv-7")) throw new Exception("AGV offline close did not recover");
        await Poll();
        if (!receiver.Stored.Contains("agv-8")) throw new Exception("AGV did not resume immediate delivery after recovery");
        Add(102);
        await Close(client);
        if (!receiver.Stored.Contains("agv-110")) throw new Exception("AGV lost the tail of its second page");
        Add(1);
        Agv2WorkDelivery.RememberOutstanding(client.ServerAddress, "AGV2", "journal", history.Count, folder);
        await Poll();
        if (!receiver.Stored.Contains("agv-111")) throw new Exception("AGV tail missed after operator logout");
        Console.WriteLine("PASS: AGV single event, offline shutdown, failed retry, cursor recovery, multi-page close.");
    }
}
