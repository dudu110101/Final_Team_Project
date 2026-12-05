using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionCell.Wpf.Models;

namespace VisionCell.Wpf;

public enum FeedState { Connecting, Online, Offline }

/// <summary>UI 스레드에서 갱신하는 라즈베리파이 JPEG 채널 하나입니다.</summary>
public sealed class LiveFeed(Camera camera, Uri endpoint) : INotifyPropertyChanged
{
    public Camera Camera { get; } = camera;
    public ConnectionDisplay Connection { get; } = new();
    public Uri Endpoint { get; } = endpoint;
    public BitmapSource? Image { get; private set; }
    public FeedState State { get; private set; } = FeedState.Connecting;
    public bool VideoLost => State == FeedState.Offline && LastReceived.HasValue;
    public string Status => State switch
    {
        FeedState.Online => "연결 정상",
        FeedState.Offline when VideoLost => "연결 끊김",
        FeedState.Offline => "미연결",
        _ => "수신 대기"
    };
    public string Message { get; private set; } = "첫 영상을 기다리는 중입니다.";
    public DateTimeOffset? LastReceived { get; private set; }
    internal static readonly TimeSpan LoadingFrameLifetime = TimeSpan.FromSeconds(1.5);
    private long _frameTimestamp;
    internal bool WaitingForRetry { get; set; }
    internal BitmapSource? LoadingInspectionImage => State == FeedState.Online && !WaitingForRetry &&
        Stopwatch.GetElapsedTime(_frameTimestamp) < LoadingFrameLifetime ? Image : null;
    public string LastFrame => LastReceived?.ToLocalTime().ToString("HH:mm:ss") ?? "—";

    internal void Reset()
    {
        Image = null;
        State = FeedState.Connecting;
        Message = "첫 영상을 기다리는 중입니다.";
        LastReceived = null;
        Connection.End();
        WaitingForRetry = false;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    internal bool Update(BitmapSource? image, string message, long receivedAt)
    {
        var before = State;
        var state = image is null ? FeedState.Offline : FeedState.Online;
        WaitingForRetry = false;
        if (image is null && state == before && Message == message) return false;
        Image = image;
        State = state;
        Message = message;
        if (image != null)
        {
            _frameTimestamp = receivedAt;
            LastReceived = DateTimeOffset.Now;
            Connection.Received();
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        return state != before;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class LiveCameras : IDisposable
{
    private const int LoadingToleratedMisses = 3;
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(3),
        MaxResponseContentBufferSize = 8 * 1024 * 1024
    };
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private CancellationTokenSource? _session;
    public IReadOnlyList<LiveFeed> Feeds { get; private set; } = [];
    public event Action<LiveFeed, FeedState>? StateChanged;
    internal event Action<LiveFeed>? Reading;

    public void Connect(IReadOnlyList<LiveFeed> feeds)
    {
        Stop();
        Feeds = feeds.ToArray();
        _session = new CancellationTokenSource();
        _ = RunSessionAsync(Feeds, _session);
    }

    private async Task RunSessionAsync(IReadOnlyList<LiveFeed> feeds, CancellationTokenSource source)
    {
        try
        {
            await Task.WhenAll(feeds.Select(feed => Task.Run(() => PollAsync(feed, source.Token))));
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally { source.Dispose(); }
    }

    private async Task PollAsync(LiveFeed feed, CancellationToken token)
    {
        bool loading = feed.Camera.Index == 2;
        long? lastGood = null;
        int missed = 0;

        void Publish(BitmapSource? image, string status, long receivedAt)
        {
            var previous = feed.State;
            bool changed = feed.Update(image, status, receivedAt);
            Reading?.Invoke(feed);
            if (changed) StateChanged?.Invoke(feed, previous);
        }

        while (!token.IsCancellationRequested)
        {
            BitmapSource? frame = null;
            string message = "";
            bool transient = false;
            // A blocked HTTP request must not extend the life of the last CAM3 image.
            using var deadline = lastGood.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            if (lastGood is long started)
            {
                var remaining = LiveFeed.LoadingFrameLifetime - Stopwatch.GetElapsedTime(started);
                deadline!.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            }
            try
            {
                var bytes = await _http.GetByteArrayAsync(feed.Endpoint, deadline?.Token ?? token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                using var stream = new MemoryStream(bytes, writable: false);
                var decoder = new JpegBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var decoded = decoder.Frames[0];
                decoded.Freeze();
                frame = decoded;
            }
            catch (ObjectDisposedException) when (token.IsCancellationRequested) { return; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { transient = true; message = "응답 시간 초과 · 재연결 중"; }
            catch (HttpRequestException ex)
            {
                transient = ex.StatusCode is null or HttpStatusCode.RequestTimeout || (int?)ex.StatusCode >= 500;
                message = ex.StatusCode is { } status ? $"HTTP {(int)status} · 재연결 중" : "주소 또는 카메라 서비스 확인 · 재연결 중";
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or FormatException or ArgumentException or InvalidOperationException or COMException)
            {
                message = "JPEG 영상을 읽을 수 없습니다 · 재연결 중";
            }

            long receivedAt = Stopwatch.GetTimestamp();
            bool retry = await _ui.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested) return false;
                if (lastGood is long previous && (deadline!.IsCancellationRequested ||
                    Stopwatch.GetElapsedTime(previous) >= LiveFeed.LoadingFrameLifetime))
                {
                    if (frame != null) Publish(null, "CAM 3 새 영상 1.5초간 미수신 · 재연결 중", 0);
                    lastGood = null;
                }
                if (lastGood.HasValue && transient && ++missed <= LoadingToleratedMisses)
                {
                    feed.WaitingForRetry = true;
                    return true;
                }
                lastGood = loading && frame != null ? receivedAt : null;
                missed = 0;
                Publish(frame, message, receivedAt);
                return false;
            }, DispatcherPriority.Background, token);
            int delayMs = retry ? 100 : frame is null ? 1000 : 200;
            await Task.Delay(delayMs, token).ConfigureAwait(false);
        }
    }

    public void Stop()
    {
        var session = _session;
        _session = null;
        session?.Cancel();
        Feeds = [];
    }

    public void Dispose() { Stop(); _http.Dispose(); }
}
