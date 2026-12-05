using System.Text.Json;

namespace VisionCell.Wpf;

internal sealed record Agv1WorkEvent(string EventId, DateTimeOffset ObservedAt, string EventType,
    string State, string Action, int Marker, int ForkAngle, string? Fault, string? DeviceId = null)
{
    internal PcWorkItem ForDevice(string deviceId)
    {
        string position = Marker switch { 0 => "outbound", 1 => "to_pickup", 4 => "home", _ => "return" };
        string result = EventType switch { "paused" => "stopped", "resumed" => "moving", _ => EventType };
        string message = JsonSerializer.Serialize(new
        {
            occurredAt = ObservedAt, timingSource = "pc_observed", eventType = EventType,
            state = State, action = Action, marker = Marker, position, servoAngle = ForkAngle, fault = Fault,
        });
        return new(EventId, new { EventId, DeviceId = deviceId, Stage = "운반", Result = result, Message = message, Source = "LIVE" });
    }
}

internal sealed class Agv1EventOutbox(string? folder = null) : PcEventOutbox<Agv1WorkEvent, CentralServerClient>(
    "AGV1Events", folder, (item, binding) => item.ForDevice(binding.DeviceId),
    useSavedBinding: binding => binding.SchemaVersion == 5, eventDeviceId: item => item.DeviceId ?? "AGV1")
{
    internal bool Capture(Agv1WorkEvent item) => Store(item.EventId, item);
    internal Task AttachAsync(CentralServerClient client, string deviceId) =>
        AttachDeviceAsync(client, deviceId, palletId: null, schemaVersion: 5);
}

internal sealed class Agv1EventRecorder(Func<Agv1WorkEvent, bool> store)
{
    private readonly Queue<Agv1WorkEvent> _pending = new();
    private Agv1Snapshot? _previous;

    internal void ResetObservation() => _previous = null;

    internal void Observe(Agv1Snapshot snapshot, DateTimeOffset now, string deviceId)
    {
        if (snapshot.State != "starting")
        {
            if (_previous is { } previous)
            {
                bool started = snapshot.State == "running" && previous.State is "idle" or "completed";
                if (started) Add("started");
                if (snapshot.Marker > (started ? 0 : previous.Marker))
                    Add("marker_stop");

                if (snapshot.State != previous.State)
                {
                    if (snapshot.State == "running" && previous.State == "paused") Add("resumed");
                    else if (snapshot.State is "paused" or "completed" or "fault") Add(snapshot.State);
                }
            }
            _previous = snapshot;
        }
        Flush();

        void Add(string kind) => _pending.Enqueue(new(Guid.NewGuid().ToString("D"), now, kind,
            snapshot.State, snapshot.Action, snapshot.Marker, snapshot.ForkAngle, snapshot.Fault, deviceId));
    }

    internal void Flush()
    {
        while (_pending.TryPeek(out var item) && store(item)) _pending.Dequeue();
    }
}
