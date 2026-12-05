using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using System.Net.Http.Json;
using System.Windows.Media.Imaging;

namespace VisionCell.Wpf;

public sealed class Cam2Session : INotifyPropertyChanged
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(3)
    };

    private CancellationTokenSource? _session;
    private Task _run = Task.CompletedTask;
    private StreamWriter? _upperCommands;
    private volatile UpperPriorityRequest? _upperPriorityRequest;
    private readonly SemaphoreSlim _cameraRecovery = new(1, 1);
    private string? _lastAutomaticRecoveryId;
    private long _lastAutomaticRecoveryAt;
    private Cam2HeightMatcher _heightMatcher = new();
    private Cam2Inspection[] _appearanceResults = [];
    private Cam2AppearancePass[] _appearancePasses = [];
    private Task<IReadOnlyDictionary<string, long>>? _displaySequenceLookup;
    private long _displaySequenceRetryAt;
    internal NormalPlacementTrace PlacementTrace { get; } = new();
    private int? _traceGeneration;
    private long _tracePassCount;

    public Uri? Address { get; private set; }
    public Cam2HeightSession Height { get; } = new();
    public ConnectionDisplay Connection { get; } = new();
    public BitmapImage? Preview { get; private set; }
    internal bool PreviewVisible { get; set; }
    private EntityTagHeaderValue? _previewTag;
    public string Status { get; private set; } = "검사 대기";
    public string? Detail { get; private set; }
    public bool CameraReady { get; private set; }
    internal string? CameraDeviceId { get; private set; }
    public string ProcessPhase { get; private set; } = "";
    private bool _inspectionPending;
    // Without the camera there is no current verdict: show the neutral "대기" badge.
    public string FinalVerdict => !CameraReady || _inspectionPending ? "대기" : RecentInspections.FirstOrDefault()?.Verdict ?? "대기";
    public string FinalVerdictDetail => !CameraReady ? "카메라 미연결 · 검사 결과 대기" : _inspectionPending ? "현재 제품 검사 중" :
        RecentInspections.FirstOrDefault() is { } result
            ? $"제품 {result.DisplayProductId} · {result.Time} · 외관 {result.Appearance} · 높이 {result.HeightVerdict}"
            : "검사 결과 대기";
    public IReadOnlyList<Cam2Inspection> RecentInspections { get; private set; } = [];
    internal Func<Cam2Inspection[], IReadOnlyDictionary<string, long>>? ReserveDisplaySequences { get; set; }
    internal Cam2InspectionJournal? Journal { get; set; }
    internal bool IsHeightObserving { get; private set; }
    internal event Action? HeightObservationInterrupted;
    public event PropertyChangedEventHandler? PropertyChanged;

    public Cam2Session()
    {
        Height.ReadingReceived += reading =>
        {
            _heightMatcher.Observe(reading);
            Journal?.Side(reading);
        };
        Height.ObservationAdvanced += (observedAt, activeSince) =>
        {
            IsHeightObserving = true;
            _lastAutomaticRecoveryId = null;
            _heightMatcher.Advance(observedAt, activeSince);
            RefreshMatchedInspections();
        };
        Height.AutomaticDeviceOpenFailed += deviceId => _ = RecoverSideAutomaticallyAsync(deviceId);
        Height.ObservationInterrupted += () =>
        {
            IsHeightObserving = false;
            PlacementTrace.LoseCamera();
            HeightObservationInterrupted?.Invoke();
            _heightMatcher.ResetCoverage();
            RefreshMatchedInspections();
        };
    }

    internal void Start()
    {
        if (_session is not null) return;
        var session = new CancellationTokenSource();
        _session = session;
        Connection.Begin();
        SetStatus("연결 중");
        _lastAutomaticRecoveryId = null;
        Height.Start();
        _run = RunAsync(_run, session);
    }

    internal void Stop()
    {
        var session = _session;
        _session = null;
        session?.Cancel();
        Connection.End();
        // Close the journal against the last valid matched view before stopping resets side coverage.
        Journal?.Observe([]);
        _appearanceResults = [];
        Height.Stop();
        _heightMatcher = new();
        _appearancePasses = [];
        Address = null;
        CameraDeviceId = null;
        SetPreview(null);
        SetStatus("검사 대기");
        SetRecentInspections([]);
        SetProcessPhase("", false);
        Changed(nameof(Address));
    }

    internal async Task StopAsync()
    {
        Stop();
        await Task.WhenAll(_run, Height.Completion);
    }

    private async Task RunAsync(Task previous, CancellationTokenSource session)
    {
        CancellationToken token = session.Token;
        string? lastError = null;
        try
        {
            await previous;
            await WaitForSideAsync(deviceId: null, TimeSpan.FromSeconds(7), token);
            token.ThrowIfCancellationRequested();
            var start = IntegrationPaths.InspectionWorker("--upper-worker");
            using var process = new Process { StartInfo = start };
            var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.OutputDataReceived += (_, args) =>
            {
                const string marker = "VISIONCELL_CAM2_PORT=";
                if (args.Data is null)
                    ready.TrySetException(new IOException("검사 프로그램이 준비 전에 종료되었습니다."));
                else if (args.Data.StartsWith(marker, StringComparison.Ordinal)
                         && int.TryParse(args.Data.AsSpan(marker.Length), out int port) && port is > 0 and <= 65535)
                    ready.TrySetResult(port);
                else if (_upperPriorityRequest is { } priority &&
                         args.Data.StartsWith($"VISIONCELL_CAM2_SIDE_PRIORITY={priority.Id},", StringComparison.Ordinal))
                    priority.Reply.TrySetResult(args.Data.EndsWith(",1", StringComparison.Ordinal));
            };
            process.ErrorDataReceived += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(args.Data)) lastError = args.Data;
            };

            if (!process.Start()) throw new IOException("검사 프로그램을 시작할 수 없습니다.");
            var commands = process.StandardInput;
            _upperCommands = commands;
            using var stopProcess = token.Register(() => CloseInput(process));
            try
            {
                process.BeginErrorReadLine();
                process.BeginOutputReadLine();
                int port = await ready.Task.WaitAsync(TimeSpan.FromSeconds(25), token);
                token.ThrowIfCancellationRequested();
                var address = new Uri($"http://127.0.0.1:{port}/");
                Address = address;
                Changed(nameof(Address));

                long lastStatus = 0;
                while (!process.HasExited)
                {
                    if (lastStatus == 0 || Stopwatch.GetElapsedTime(lastStatus).TotalMilliseconds >= 450)
                    {
                        await PollStatusAsync(address, token);
                        lastStatus = Stopwatch.GetTimestamp();
                    }
                    if (PreviewVisible && CameraReady)
                        await PollPreviewAsync(address, token);
                    else
                        SetPreview(null);
                    await Task.Delay(PreviewVisible ? 75 : 225, token);
                }
                throw new IOException($"검사 프로그램이 종료되었습니다. (종료 코드 {process.ExitCode})");
            }
            finally
            {
                if (ReferenceEquals(_upperCommands, commands))
                {
                    _upperCommands = null;
                    _upperPriorityRequest?.Reply.TrySetResult(false);
                }
                await StopProcessAsync(process);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
                                   or Win32Exception or TimeoutException or UnauthorizedAccessException)
        {
            if (!token.IsCancellationRequested)
            {
                Address = null;
                Changed(nameof(Address));
                SetPreview(null);
                SetStatus("연결 끊김", lastError is null ? ex.Message : $"{ex.Message}\n{lastError}");
            }
        }
        finally
        {
            if (ReferenceEquals(_session, session)) _session = null;
            session.Dispose();
        }
    }

    internal async Task<Cam2HeightSession.CameraReply> DesignateSideCameraAsync(string deviceId)
    {
        string? upperId = CameraDeviceId;
        var reply = await Height.CameraCommandAsync("select", upperId, deviceId);
        if (!reply.OpenFailed || _session is not { } session || _upperCommands is null)
            return reply;

        if (!_cameraRecovery.Wait(0))
            return reply with { Message = "측면 카메라 재연결 중입니다. 잠시 후 다시 지정하세요." };
        try
        {
            var priority = await BeginSidePriorityAsync(session.Token);
            if (priority is null)
                return reply;
            try { return await Height.CameraCommandAsync("select", upperId, deviceId); }
            finally { await EndSidePriorityAsync(priority); }
        }
        finally { _cameraRecovery.Release(); }
    }

    private async Task RecoverSideAutomaticallyAsync(string deviceId)
    {
        if (_session is not { } session || _upperCommands is null ||
            StringComparer.OrdinalIgnoreCase.Equals(_lastAutomaticRecoveryId, deviceId) &&
                Stopwatch.GetElapsedTime(_lastAutomaticRecoveryAt) < TimeSpan.FromSeconds(30) ||
            !_cameraRecovery.Wait(0))
            return;
        CancellationToken token = session.Token;
        _lastAutomaticRecoveryId = deviceId;
        _lastAutomaticRecoveryAt = Stopwatch.GetTimestamp();
        try
        {
            var priority = await BeginSidePriorityAsync(token);
            if (priority is null)
                return;
            try { await WaitForSideAsync(deviceId, TimeSpan.FromSeconds(7), token); }
            finally { await EndSidePriorityAsync(priority); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _cameraRecovery.Release(); }
    }

    private async Task WaitForSideAsync(string? deviceId, TimeSpan duration, CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < duration)
        {
            token.ThrowIfCancellationRequested();
            if (Height.ActiveDeviceId is { } active &&
                (deviceId is null || StringComparer.OrdinalIgnoreCase.Equals(deviceId, active)))
                return;
            await Task.Delay(75, token);
        }
    }

    private async Task<UpperPriorityRequest?> BeginSidePriorityAsync(CancellationToken token)
    {
        if (_upperCommands is not { } output || token.IsCancellationRequested)
            return null;
        var request = new UpperPriorityRequest(output, Guid.NewGuid().ToString("N"),
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        _upperPriorityRequest = request;
        bool accepted = false;
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(3).ToUnixTimeMilliseconds();
            await output.WriteLineAsync($"CAM2_PAUSE_FOR_SIDE={request.Id},{deadline}");
            await output.FlushAsync();
            accepted = await request.Reply.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            return accepted ? request : null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _upperPriorityRequest = null;
            if (!accepted) await EndSidePriorityAsync(request);
        }
    }

    private static async Task EndSidePriorityAsync(UpperPriorityRequest request)
    {
        try
        {
            await request.Output.WriteLineAsync($"CAM2_RESUME_AFTER_SIDE={request.Id}");
            await request.Output.FlushAsync();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException) { }
    }

    private sealed record UpperPriorityRequest(StreamWriter Output, string Id, TaskCompletionSource<bool> Reply);

    private async Task PollStatusAsync(Uri address, CancellationToken token)
    {
        try
        {
            var state = await Http.GetFromJsonAsync<InspectionStatus>(new Uri(address, "status"), token)
                ?? throw new IOException("검사 상태 응답이 비어 있습니다.");
            token.ThrowIfCancellationRequested();
            CameraDeviceId = state.CameraDeviceId;
            if (state.CameraReady) Connection.Received();
            SetStatus(state.CameraReady ? "연결 정상" : "연결 끊김",
                string.IsNullOrWhiteSpace(state.Error) ? null : state.Error, state.CameraReady);
            _appearanceResults = state.RecentInspections ?? (state.LastInspection is { } last ? [last] : []);
            _appearancePasses = state.RecentPasses ?? [];
            _traceGeneration = state is { CameraReady: true, TraceReady: true, TracePassCount: >= 0 } ? state.TraceGeneration : null;
            _tracePassCount = state.TracePassCount ?? 0;
            RefreshMatchedInspections();
            var phase = state.CameraReady ? state.ProcessPhase ?? "" : "";
            var latest = RecentInspections.FirstOrDefault();
            if (phase != "appearance" && state.CameraReady && latest is { Status: "PASS" })
                phase = latest.HeightStatus == "MEASURING" ? "height" :
                    latest.HeightStatus == "WAITING" || latest.HeightNote is "측정 중" or "측면 카메라 대기" ? "height_wait" : "";
            SetProcessPhase(phase, state.CameraReady ? phase is "appearance" or "height" : _inspectionPending);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
                                   ex is HttpRequestException or TaskCanceledException or IOException or System.Text.Json.JsonException)
        {
            SetStatus("연결 끊김", ex.Message);
        }
    }

    private async Task PollPreviewAsync(Uri address, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "cam2-preview.jpg"));
            if (_previewTag is not null) request.Headers.IfNoneMatch.Add(_previewTag);
            using var response = await Http.SendAsync(request, token);
            token.ThrowIfCancellationRequested();
            if (response.StatusCode == HttpStatusCode.NotModified) return;
            if (!PreviewVisible || response.StatusCode == HttpStatusCode.NoContent)
            {
                SetPreview(null);
                return;
            }
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            token.ThrowIfCancellationRequested();
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            _previewTag = response.Headers.ETag;
            SetPreview(image);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
                                   ex is HttpRequestException or TaskCanceledException or IOException or NotSupportedException or FormatException)
        {
            SetPreview(null);
        }
    }

    private void SetPreview(BitmapImage? image)
    {
        if (image is null) _previewTag = null;
        if (ReferenceEquals(Preview, image)) return;
        Preview = image;
        Changed(nameof(Preview));
    }

    private static void CloseInput(Process process)
    {
        try { process.StandardInput.Close(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }

    internal static async Task StopProcessAsync(Process process)
    {
        CloseInput(process);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            if (!process.HasExited) await process.WaitForExitAsync().ConfigureAwait(false);
        }
    }

    private void SetStatus(string status, string? detail = null, bool cameraReady = false)
    {
        if (status == Status && detail == Detail && cameraReady == CameraReady) return;
        Status = status;
        Detail = detail;
        CameraReady = cameraReady;
        if (!cameraReady) { _traceGeneration = null; PlacementTrace.LoseCamera(); }
        if (!cameraReady) SetProcessPhase("", _inspectionPending);
        Changed(nameof(Status));
        Changed(nameof(Detail));
        Changed(nameof(CameraReady));
        Changed(nameof(FinalVerdict));
        Changed(nameof(FinalVerdictDetail));
    }

    private void SetRecentInspections(Cam2Inspection[] inspections)
    {
        SetDisplaySequences(inspections);
        if (RecentInspections.SequenceEqual(inspections)) return;
        RecentInspections = inspections;
        Changed(nameof(RecentInspections));
        Changed(nameof(FinalVerdict));
        Changed(nameof(FinalVerdictDetail));
    }

    private void SetDisplaySequences(Cam2Inspection[] inspections)
    {
        if (ReserveDisplaySequences is not { } reserve || inspections.Length == 0) return;
        IReadOnlyDictionary<string, long>? resolved = null;
        if (_displaySequenceLookup is { IsCompleted: true } lookup)
        {
            resolved = lookup.GetAwaiter().GetResult();
            _displaySequenceLookup = null;
            if (resolved.Count == 0) _displaySequenceRetryAt = Environment.TickCount64 + 1000;
        }

        var cached = RecentInspections.Where(row => row.UnconfirmedQrSequence.HasValue)
            .DistinctBy(row => (row.ProductId, row.CapturedAt))
            .ToDictionary(row => (row.ProductId, row.CapturedAt), row => row.UnconfirmedQrSequence);
        var missing = new List<Cam2Inspection>();
        for (int i = 0; i < inspections.Length; i++)
        {
            var row = inspections[i];
            if (row.ConfirmedQrNumber.HasValue || row.UnconfirmedQrSequence.HasValue ||
                row.Status is not ("PASS" or "DEFECT") || row.CapturedAt == default || string.IsNullOrWhiteSpace(row.ProductId)) continue;
            long? sequence = cached.GetValueOrDefault((row.ProductId, row.CapturedAt));
            if (sequence is null && resolved?.TryGetValue(Cam2WorkEvent.FinalEventId(row), out long value) == true)
                sequence = value;
            if (sequence is not null) inspections[i] = row with { UnconfirmedQrSequence = sequence };
            else missing.Add(row);
        }

        // The feed continues while the archive reserves the numbers for newly seen captures.
        if (missing.Count > 0 && _displaySequenceLookup is null && Environment.TickCount64 >= _displaySequenceRetryAt)
            _displaySequenceLookup = Task.Run(() => reserve(missing.ToArray()));
    }

    private void RefreshMatchedInspections()
    {
        var inspections = _heightMatcher.Merge(_appearanceResults, _appearancePasses);
        Journal?.Observe(inspections);
        PlacementTrace.Observe(IsHeightObserving && Height.Connection.IsOnline ? _traceGeneration : null,
            _tracePassCount, _appearancePasses, inspections);
        SetRecentInspections(inspections);
    }

    private void SetProcessPhase(string phase, bool pending)
    {
        if (ProcessPhase == phase && _inspectionPending == pending) return;
        ProcessPhase = phase;
        _inspectionPending = pending;
        Changed(nameof(ProcessPhase));
        Changed(nameof(FinalVerdict));
        Changed(nameof(FinalVerdictDetail));
    }

    private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private sealed record InspectionStatus(
        [property: JsonPropertyName("camera_ready")] bool CameraReady,
        [property: JsonPropertyName("camera_device_id")] string? CameraDeviceId,
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("last_inspection")] Cam2Inspection? LastInspection,
        [property: JsonPropertyName("recent_inspections")] Cam2Inspection[]? RecentInspections,
        [property: JsonPropertyName("recent_passes")] Cam2AppearancePass[]? RecentPasses,
        [property: JsonPropertyName("trace_generation")] int? TraceGeneration,
        [property: JsonPropertyName("trace_pass_count")] long? TracePassCount,
        [property: JsonPropertyName("trace_ready")] bool TraceReady,
        [property: JsonPropertyName("process_phase")] string? ProcessPhase);
}
