using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;
using VisionCell.Cam2Inspection;

namespace VisionCell.Wpf;

public sealed class Cam2HeightSession : INotifyPropertyChanged
{
    private static readonly JsonSerializerOptions WorkerJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private CancellationTokenSource? _session;
    private Task _run = Task.CompletedTask;
    private bool _previewVisible;
    private StreamWriter? _commands;
    private string? _requestId;
    private TaskCompletionSource<CameraReply>? _request;

    public BitmapImage? Preview { get; private set; }
    public bool HasPreview => Preview is not null;
    public ConnectionDisplay Connection { get; } = new();
    public string Status { get; private set; } = "측면 카메라 대기";
    internal string? ActiveDeviceId { get; private set; }
    internal event Action<Cam2HeightReading>? ReadingReceived;
    internal event Action<double, double?>? ObservationAdvanced;
    internal event Action? ObservationInterrupted;
    internal event Action<string>? AutomaticDeviceOpenFailed;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal Task Completion => _run;

    internal sealed record CameraDevice(
        [property: JsonPropertyName("index")] string Index,
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("upper")] bool Upper,
        [property: JsonPropertyName("bus_name")] string? BusName)
    {
        public string DisplayName => string.IsNullOrWhiteSpace(BusName) ||
            string.Equals(BusName, Name, StringComparison.OrdinalIgnoreCase) ? Name : $"{Name} · {BusName}";
    }

    internal sealed record CameraReply(bool Ready, string? Message, CameraDevice[]? Devices, string? DeviceId,
        CameraControlSetting[]? Controls, string? ActiveDeviceId, bool AlreadyActive, bool OpenFailed);

    internal async Task<CameraReply> CameraCommandAsync(string action, string? upperId, string? deviceId = null,
        IReadOnlyDictionary<string, CameraControlValue>? controls = null)
    {
        var commands = _commands ?? throw new IOException("측면 검사 프로그램이 준비되는 중입니다. 다시 시도해 주세요.");
        if (_request is not null) throw new InvalidOperationException("측면 카메라 요청을 처리하는 중입니다.");
        var request = new TaskCompletionSource<CameraReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _request = request;
        _requestId = Guid.NewGuid().ToString("N");
        try
        {
            await commands.WriteLineAsync(JsonSerializer.Serialize(new
            {
                action, request_id = _requestId, upper_id = upperId, device_id = deviceId,
                expires_ms = DateTimeOffset.UtcNow.AddSeconds(15).ToUnixTimeMilliseconds(), controls
            }));
            await commands.FlushAsync();
            return await request.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            _request = null;
            _requestId = null;
        }
    }

    internal void Start()
    {
        if (_session is not null) return;
        var session = new CancellationTokenSource();
        _session = session;
        Connection.Begin();
        SetStatus("측면 카메라 연결 중");
        _run = RunAsync(_run, session);
    }

    internal void Stop()
    {
        var session = _session;
        _session = null;
        session?.Cancel();
        SetPreview(null);
        Connection.End();
        SetActiveDevice(null);
        SetStatus("측면 카메라 대기");
        ObservationInterrupted?.Invoke();
    }

    internal void SetPreviewVisible(bool visible)
    {
        _previewVisible = visible;
        if (!visible) SetPreview(null);
    }

    private async Task RunAsync(Task previous, CancellationTokenSource session)
    {
        CancellationToken token = session.Token;
        try
        {
            await previous;
            while (!token.IsCancellationRequested)
            {
                try { await RunWorkerAsync(token); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or
                                           UnauthorizedAccessException or TimeoutException or NotSupportedException)
                {
                    token.ThrowIfCancellationRequested();
                    SetPreview(null);
                    SetActiveDevice(null);
                    SetStatus($"측면 검사 재연결 중 · {ex.Message}");
                    ObservationInterrupted?.Invoke();
                    await Task.Delay(TimeSpan.FromSeconds(1.5), token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_session, session)) _session = null;
            session.Dispose();
        }
    }

    private async Task RunWorkerAsync(CancellationToken token)
    {
        string? lastError = null;
        var start = IntegrationPaths.InspectionWorker("--side-worker");
        using var worker = new Process { StartInfo = start };
        worker.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data)) lastError = args.Data;
        };
        if (!worker.Start()) throw new IOException("측면 검사 프로그램을 시작할 수 없습니다.");
        string? workerStatus = null;
        try
        {
            _commands = worker.StandardInput;
            worker.BeginErrorReadLine();
            using var silence = CancellationTokenSource.CreateLinkedTokenSource(token);
            while (true)
            {
                // The worker sends previews while streaming and status messages while retrying USB.
                silence.CancelAfter(TimeSpan.FromSeconds(20));
                string? line;
                try { line = await worker.StandardOutput.ReadLineAsync(silence.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && silence.IsCancellationRequested)
                {
                    throw new TimeoutException("측면 검사 프로그램이 20초간 응답하지 않았습니다.");
                }
                if (line is null) break;
                token.ThrowIfCancellationRequested();
                try { ReceiveMessage(line, ref workerStatus); }
                catch (Exception ex) when (ex is JsonException or FormatException)
                {
                    SetStatus($"측면 메시지 형식 오류 · {ex.Message}");
                    ObservationInterrupted?.Invoke();
                }
            }
        }
        finally
        {
            _commands = null;
            _request?.TrySetException(new IOException("측면 검사 프로그램 연결이 종료되었습니다."));
            await Cam2Session.StopProcessAsync(worker);
        }
        token.ThrowIfCancellationRequested();
        throw new IOException(workerStatus ?? lastError ?? $"측면 검사 프로그램 종료 · 코드 {worker.ExitCode}");
    }

    private void ReceiveMessage(string line, ref string? workerStatus)
    {
        var msg = JsonSerializer.Deserialize<HeightMessage>(line, WorkerJson);
        if (msg is null) return;
        switch (msg.Type)
        {
            case "camera_reply" when msg.RequestId == _requestId:
                _request?.TrySetResult(new CameraReply(msg.Ready, msg.Message, msg.Devices, msg.DeviceId, msg.Controls,
                    msg.ActiveDeviceId, msg.AlreadyActive, msg.OpenFailed));
                break;
            case "camera_open_failed" when msg.DeviceId is { } failedId:
                AutomaticDeviceOpenFailed?.Invoke(failedId);
                break;
            case "status":
                SetActiveDevice(msg.Ready ? msg.DeviceId : null);
                workerStatus = msg.Ready ? null : msg.Message;
                SetStatus(msg.Message ?? "측면 카메라 대기");
                if (!msg.Ready)
                {
                    SetPreview(null);
                    ObservationInterrupted?.Invoke();
                }
                break;
            case "preview":
                SetStatus("측면 카메라 연결 정상");
                Connection.Received();
                if (msg.ObservedAt is { } observedAt)
                    ObservationAdvanced?.Invoke(observedAt, msg.ActiveSince);
                if (_previewVisible && msg.Jpeg is { } jpeg)
                    SetPreview(DecodePreview(jpeg));
                break;
            case "result" when msg.ToReading() is { } reading:
                ReadingReceived?.Invoke(reading);
                break;
        }
    }

    private static BitmapImage DecodePreview(string jpeg)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(jpeg));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void SetPreview(BitmapImage? preview)
    {
        if (ReferenceEquals(preview, Preview)) return;
        var hadPreview = HasPreview;
        Preview = preview;
        Changed(nameof(Preview));
        if (hadPreview != HasPreview) Changed(nameof(HasPreview));
    }

    private void SetActiveDevice(string? id)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(ActiveDeviceId, id))
            return;
        ActiveDeviceId = id;
        Changed(nameof(ActiveDeviceId));
    }

    private void SetStatus(string status)
    {
        if (Status == status) return;
        Status = status;
        Changed(nameof(Status));
    }

    private void Changed(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));

    internal sealed record HeightMessage(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("ready")] bool Ready,
        [property: JsonPropertyName("message")] string? Message,
        [property: JsonPropertyName("jpeg")] string? Jpeg,
        [property: JsonPropertyName("height_mm")] decimal? Height,
        [property: JsonPropertyName("reading_id")] string? ReadingId,
        [property: JsonPropertyName("captured_at")] DateTimeOffset? CapturedAt,
        [property: JsonPropertyName("label")] string? Label,
        [property: JsonPropertyName("started_mono")] double? StartedAt,
        [property: JsonPropertyName("ended_mono")] double? EndedAt,
        [property: JsonPropertyName("observed_mono")] double? ObservedAt,
        [property: JsonPropertyName("active_since_mono")] double? ActiveSince,
        [property: JsonPropertyName("request_id")] string? RequestId,
        [property: JsonPropertyName("devices")] CameraDevice[]? Devices,
        [property: JsonPropertyName("device_id")] string? DeviceId,
        [property: JsonPropertyName("controls")] CameraControlSetting[]? Controls = null,
        [property: JsonPropertyName("active_device_id")] string? ActiveDeviceId = null,
        [property: JsonPropertyName("already_active")] bool AlreadyActive = false,
        [property: JsonPropertyName("open_failed")] bool OpenFailed = false)
    {
        internal Cam2HeightReading? ToReading()
        {
            if (StartedAt is not { } start || EndedAt is not { } end || Label is null) return null;
            var reading = new Cam2HeightReading(start, end, Height, Label);
            if (ReadingId is null) return reading;
            if (!Guid.TryParseExact(ReadingId, "N", out var id) && !Guid.TryParseExact(ReadingId, "D", out id))
                throw new JsonException("측면 기록 번호를 해석할 수 없습니다.");
            return reading with { EventId = "C2S-" + id.ToString("N"), CapturedAt = CapturedAt ?? reading.CapturedAt };
        }
    }
}
