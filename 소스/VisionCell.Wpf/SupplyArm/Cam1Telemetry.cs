using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VisionCell.Supply;

namespace VisionCell.Wpf;

/// <summary>Reports observations from a physical CAM1 session; never issues equipment commands.</summary>
internal sealed class Cam1Telemetry
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(5);
    private readonly Cam1EventOutbox outbox;
    private readonly string? incidentFolder;
    private readonly Dictionary<string, Guid> alarms = new(StringComparer.Ordinal);
    private DateTimeOffset? connectedAt, lastHeartbeat;
    private bool hadCamera, hadArduino;
    private SupplyStatus? lastState;

    internal (string Code, string Id)[] ActiveAlarmIds() =>
        alarms.Select(pair => (pair.Key, pair.Value.ToString("N"))).ToArray();

    internal Cam1Telemetry(Cam1EventOutbox outbox, string? incidentFolder = null)
    {
        this.outbox = outbox;
        this.incidentFolder = incidentFolder;
        if (incidentFolder is null || !Directory.Exists(incidentFolder)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(incidentFolder, "*.alarm"))
                if (Guid.TryParse(File.ReadAllText(file), out var id))
                    alarms[Path.GetFileNameWithoutExtension(file)] = id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal void GearEnded(SupplyReport report)
    {
        if (report.IsSimulation || report.Ended is not { } ended) return;
        bool ok = report.Outcome == "투입 감지·왕복 시간 종료";
        string id = StableId(report.Session, report.Gear);
        string text = ok ? "공급 완료" : Clip(report.Detail ?? "공급 중단", 120);
        var detail = new
        {
            version = 1, equipment = "CAM1_SUPPLY", eventType = "SUPPLY_FINISHED",
            occurredAt = ended.ToUniversalTime(), operationId = report.Session, gear = report.Gear,
            mode = report.Continuous ? "CONTINUOUS" : "SINGLE", startedAt = report.Started.ToUniversalTime(),
            cylinderStartedAt = report.CylinderStarted?.ToUniversalTime(), durationMs = (long)(ended-report.Started).TotalMilliseconds,
            errorCode = report.ErrorCode is { } error ? Clip(error, 40) : null, message = text
        };
        string result = ok ? "COMPLETED" : report.ErrorCode == "STOPPED" ? "CANCELLED" : "FAILED";
        outbox.Capture(id, "공급", result, JsonSerializer.Serialize(detail, Json));
    }

    private static string StableId(Guid session, int gear)
    {
        var key = FormattableString.Invariant($"CAM1/{session:N}/{gear}");
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16)).ToString("N");
    }

    internal void Observe(SupplyStatus? state, bool connected, DateTimeOffset now,
        string host, string controlPort, string cameraPort)
    {
        if (state?.IsSimulation == true) return;
        if (!connected || state is null)
        {
            if (connectedAt is not null && lastState is { } last)
                WriteState(last, false, now, host, controlPort, cameraPort);
            connectedAt = lastHeartbeat = null;
            lastState = null;
            hadArduino = hadCamera = false;
            return;
        }
        connectedAt ??= now;
        lastState = state;
        // Allow the first video request to finish before reporting a missing camera.
        if (state.CameraLive)
        {
            hadCamera = true;
            Close("CAMERA", now);
        }
        else if (hadCamera || now - connectedAt >= Heartbeat) Open("CAMERA", now);
        if (state.PiConnected && state.ArduinoResponding)
        {
            hadArduino = true;
            foreach (string code in ConnectionFaults) Close(code, now);
        }
        else if (hadArduino && state.FaultCode is { Length: > 0 } code)
            Open(code, now);
        if (state.CylinderPhase == 5) Open("CYLINDER_ABORTED", now);
        if (lastHeartbeat is null || now < lastHeartbeat || now - lastHeartbeat >= Heartbeat)
        {
            if (WriteState(state, true, now, host, controlPort, cameraPort)) lastHeartbeat = now;
        }
    }

    private bool WriteState(SupplyStatus state, bool sessionOpen, DateTimeOffset now,
        string host, string controlPort, string cameraPort)
    {
        var detail = new
        {
            version = 1, equipment = "CAM1_SUPPLY", eventType = "DEVICE_STATE", occurredAt = now.ToUniversalTime(),
            sessionOpen, host = Clip(host, 253), controlPort = ReadPort(controlPort), cameraPort = ReadPort(cameraPort), protocolVersion = 2,
            appVersion = typeof(Cam1Telemetry).Assembly.GetName().Version?.ToString(),
            piConnected = sessionOpen && state.PiConnected, arduinoResponding = sessionOpen && state.ArduinoResponding,
            cameraLive = sessionOpen && state.CameraLive, motor = sessionOpen ? state.Motor : "Offline",
            cylinderPhase = sessionOpen ? state.CylinderPhase : null, inletDetected = sessionOpen ? state.InletDetected : null,
            faultCode = sessionOpen ? state.FaultCode : null,
            readyToSupply = sessionOpen && state.ReadyToSupply, running = sessionOpen && state.Running,
            lineRunning = sessionOpen && state.LineRunning, message = sessionOpen ? Clip(state.Phase, 60) : "공급부 세션 종료"
        };
        return outbox.Capture(Guid.NewGuid().ToString("N"), "통신", sessionOpen ? "INFO" : "DISCONNECTED",
            JsonSerializer.Serialize(detail, Json), latestState: true);
    }

    private static readonly string[] ConnectionFaults = ["AUTH", "VERSION", "SERIAL", "LINK", "STALE", "REMOTE_BUSY"];
    internal void Fault(string code) => Open(code, DateTimeOffset.UtcNow);

    internal void Recovered(SupplyStatus? state)
    {
        if (state is null || state.IsSimulation || !state.ArduinoResponding) return;
        foreach (string code in alarms.Keys.ToArray())
        {
            if (code == "CAMERA" && !state.CameraLive) continue;
            if (code == "CYLINDER_ABORTED" && state.CylinderPhase is not (0 or 4)) continue;
            if (code == state.FaultCode) continue;
            Close(code, DateTimeOffset.UtcNow);
        }
    }

    private void Open(string code, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 40 || !code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            || alarms.ContainsKey(code)) return;
        Guid incident = Guid.NewGuid();
        if (WriteAlarm(code, incident, true, now))
        {
            alarms.Add(code, incident);
            SaveIncident(code, incident);
        }
    }

    private void Close(string code, DateTimeOffset now)
    {
        if (!alarms.TryGetValue(code, out var incident) || !WriteAlarm(code, incident, false, now)) return;
        alarms.Remove(code);
        SaveIncident(code, null);
    }

    private void SaveIncident(string code, Guid? incident)
    {
        if (incidentFolder is null) return;
        var path = Path.Combine(incidentFolder, code + ".alarm");
        try
        {
            if (incident is null) { File.Delete(path); return; }
            Directory.CreateDirectory(incidentFolder);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, incident.Value.ToString("N"));
                File.Move(tmp, path, true);
            }
            finally { File.Delete(tmp); }
        }
        // The event itself has already been journaled. Keep tracking it in memory if the index is unavailable.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private bool WriteAlarm(string code, Guid incident, bool opened, DateTimeOffset now)
    {
        var detail = new
        {
            version = 1, equipment = "CAM1_SUPPLY", occurredAt = now.ToUniversalTime(), incidentId = incident,
            eventType = opened ? "ALARM_OPENED" : "ALARM_RESOLVED", errorCode = code,
            severity = code switch { "ESTOP" or "WATCHDOG" or "BOOT" or "SERIAL" => "HIGH",
                "VERSION" or "AUTH" => "LOW", _ => "MEDIUM" },
            message = $"공급부 {code} {(opened ? "발생" : "복구 확인")}"
        };
        return outbox.Capture(StableId(incident, opened ? 1 : 2), "공급", opened ? "FAILED" : "SUCCESS",
            JsonSerializer.Serialize(detail, Json));
    }

    private static int? ReadPort(string value) => ushort.TryParse(value, out var port) && port != 0 ? port : null;

    private static string Clip(string text, int length) => text.Length <= length ? text : text[..length];
}
