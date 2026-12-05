using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using VisionCell.Wpf;
using VisionCell.Wpf.Models;

internal static class AgvTransportChecks
{
    internal static async Task RunAsync()
    {
        await CheckEspProtocolAsync();
        CheckStages();
        var receiver = new Server();
        using var central = new CentralServerClient(new Uri("http://central.test/"), receiver);
        await CheckSingleEventAsync(central, receiver);
        await CheckLiveAsync(central, receiver);
        Console.WriteLine("PASS: ESP status/start/pause/resume, per-ID single AGV1 record, four AGV2 stage times, live/offline/recovery.");
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class Esp : HttpMessageHandler
    {
        private string _state = "idle";
        private int _token = 41;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            string path = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Post && path == "/start?t=" + _token)
            {
                _state = "running";
                _token++;
            }
            else if (request.Method == HttpMethod.Post && path == "/stop?t=" + _token)
            {
                _state = "paused";
                _token++;
            }
            else Require(request.Method == HttpMethod.Get && path == "/status", "Unexpected ESP route or token");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { state = _state, action = "follow", marker = 0, forkAngle = 91, token = _token })
            });
        }
    }

    private static async Task CheckEspProtocolAsync()
    {
        var endpoint = Agv1EspClient.ParseAddress("192.168.4.1");
        Require(endpoint?.Port == 80 && Agv2BridgeClient.ParseAddress("192.168.1.16")?.Port == 8092, "Vehicle endpoint parsing");
        using var link = new Agv1EspClient(endpoint!, new Esp());
        var events = new List<Agv1WorkEvent>();
        var recorder = new Agv1EventRecorder(item => { events.Add(item); return true; });
        void Observe(Agv1Snapshot s) => recorder.Observe(s, DateTimeOffset.UtcNow, "AGV-ONE");
        var idle = await link.ReadAsync(default);
        Observe(idle);
        var running = await link.DriveAsync(true, idle.Token, default);
        Observe(running);
        Observe(running);
        var paused = await link.DriveAsync(false, running.Token, default);
        Observe(paused);
        var resumed = await link.DriveAsync(true, paused.Token, default);
        Observe(resumed);
        Require(idle.CanStart && running.Active && paused.CanStart && resumed.Active, "ESP drive states");
        Require(events.Select(item => item.EventType).SequenceEqual(["started", "paused", "resumed"]) &&
            events.All(item => item.DeviceId == "AGV-ONE"), "One observation per transition and configured ID");
    }

    private static void CheckStages()
    {
        var vehicle = new AgvVehicle("AGV 2", "", "", "", isRejectVehicle: true);
        vehicle.AdvanceLiveMap(60);
        Require(!vehicle.HasStages && !vehicle.ShowRouteMarker && !vehicle.ShowOverviewMarker &&
            vehicle.LastUpdate == "—" && vehicle.History.Count == 0 && vehicle.LiveReport() is null,
            "No vehicle data or markers before the first response");
        vehicle.ResetLive();
        DateTimeOffset first = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        (string Kind, string Position)[] route = [("moving", "outbound"), ("lift_commanded", "unload"),
            ("moving", "to_pickup"), ("marker_stop", "pickup")];
        var events = route.Select((step, i) => new Agv2Event(i + 1, $"stage-{i+1}", "job-A",
            step.Kind, step.Position, 95, null, first.AddMinutes(i))).ToArray();
        var snapshot = new Agv2Snapshot("history", 4, "running", "pickup", "marker_stop", 95, "job-A", null, true, events);
        vehicle.ApplyLive(snapshot);
        Require(vehicle.HasStages && vehicle.Stages.Select(s => s.Time).SequenceEqual(events.Select(e => e.OccurredAt.LocalDateTime.ToString("HH:mm:ss"))) &&
            vehicle.Stages.All(s => s.Done) && vehicle.Stages[1].Name == "지게 하강 명령", "Four observed event times and command-only stage 2");
        Require(vehicle.LiveReport() is { Online: true, Position: "pickup" }, "Live AGV2 report");
        vehicle.ApplyLive(snapshot with { JobId = "job-B", Cursor = 5, Events = [events[0] with { Sequence = 5, JobId = "job-B" }] });
        Require(vehicle.Stages.Count(s => s.Done) == 1, "New job resets four stages");
        vehicle.LoseLiveConnection();
        Require(!vehicle.ShowRouteMarker && !vehicle.ShowOverviewMarker && vehicle.Position == "—" &&
            vehicle.History.Count > 0 && vehicle.LiveReport() is null, "Lost response hides current positions and preserves observed history");
    }

    private sealed class Server : HttpMessageHandler
    {
        internal ConcurrentQueue<(string Id, string Device)> Work { get; } = new();
        internal List<JsonElement> Live { get; } = [];
        internal HttpStatusCode LiveStatus = HttpStatusCode.NoContent;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Require(request.Method == HttpMethod.Post, "Expected POST");
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
            if (request.RequestUri!.AbsolutePath == "/devices/AGV-TWO/agv-live")
            {
                Live.Add(doc.RootElement.Clone());
                return new HttpResponseMessage(LiveStatus);
            }
            Require(request.RequestUri.AbsolutePath == "/pc-events/batch", "Unexpected central route");
            var events = doc.RootElement.GetProperty("events").EnumerateArray().ToArray();
            Require(events.Length == 1, "Expected a one-event delivery");
            string id = events[0].GetProperty("event_id").GetString()!;
            Work.Enqueue((id, events[0].GetProperty("device_id").GetString()!));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { results = new[] { new { index = 0, event_id = id, status = "stored" } } })
            };
        }
    }

    private static async Task CheckSingleEventAsync(CentralServerClient central, Server server)
    {
        string directory = Directory.CreateTempSubdirectory("agv1-check-").FullName;
        try
        {
            await using var box = new Agv1EventOutbox(directory);
            const string id = "AGV-CUSTOM";
            await box.AttachAsync(central, "OLD-AGV");
            var observed = new Agv1WorkEvent("first-real-event", DateTimeOffset.UtcNow, "started", "running", "follow", 0, 90, null, id);
            Require(box.Capture(observed), "AGV1 event capture");
            await Task.Delay(650);
            Require(server.Work.IsEmpty, "An event was attributed to a different vehicle");
            await box.AttachAsync(central, id);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (server.Work.IsEmpty) await Task.Delay(25, timeout.Token);
            Require(server.Work.TryPeek(out var item) && item == (observed.EventId, id), "Single event delivered to selected ID");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task CheckLiveAsync(CentralServerClient central, Server receiver)
    {
        var online = new Agv2LiveReport("running", "outbound", "하차장으로 이동 중", "주행 중", 95, "job", true, 0.25);
        await central.SendAgv2LiveAsync("AGV-TWO", online, default);
        await central.SendAgv2LiveAsync("AGV-TWO", null, default);
        await central.SendAgv2LiveAsync("AGV-TWO", null, default);
        await central.SendAgv2LiveAsync("AGV-TWO", online, default);
        await central.SendAgv2LiveAsync("AGV-TWO", null, default);
        Require(receiver.Live.Select(row => row.GetProperty("online").GetBoolean()).SequenceEqual([true, false, true, false]),
            "One offline report per outage");
        Require(receiver.Live[0].GetProperty("job_id").GetString() == "job" &&
            receiver.Live[1].GetProperty("position").ValueKind == JsonValueKind.Null, "Live report identity and offline position");
        foreach (var code in new[] { HttpStatusCode.NotFound, HttpStatusCode.UnprocessableEntity })
        {
            receiver.LiveStatus = code;
            try
            {
                await central.SendAgv2LiveAsync("AGV-TWO", online, default);
                throw new InvalidOperationException("Server rejection was acknowledged as an accepted live update");
            }
            catch (HttpRequestException error) when (error.StatusCode == code) { }
        }
    }
}
