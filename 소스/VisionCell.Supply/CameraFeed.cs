using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VisionCell.Supply;

internal sealed record CameraFrame(BitmapSource Image, string Epoch, long Sequence, long Continuity)
{
    private readonly long receivedAt = Stopwatch.GetTimestamp();
    internal DateTimeOffset ReceivedAt { get; } = DateTimeOffset.UtcNow;
    internal long RequestStartedAt { get; init; } = Stopwatch.GetTimestamp();
    public StickerRegion[] StickerRegions { get; init; } = [];
    public string? CalibrationNotice { get; init; }
    public long CalibrationContinuity { get; init; }
    public bool IsFresh => Stopwatch.GetElapsedTime(receivedAt) <= TimeSpan.FromSeconds(1.5);
}

internal sealed record CameraUpdate(CameraFrame? Frame, string? Problem, long Continuity = 0,
    int MissedReads = 0, string? LastBreak = null, long ConfigurationRevision = 0)
{
    public static CameraUpdate Waiting { get; } = new(null, null);
    public CameraFrame? LiveFrame => Problem is null && Frame is { IsFresh: true } frame && frame.Continuity == Continuity
        ? frame : null;
    public CameraFrame? PickupFrame => MissedReads == 0 && LiveFrame is { CalibrationNotice: null } frame ? frame : null;
    // A fresh, uninterrupted frame that may start the return to the initial pose. The only tolerated
    // notice is an unseen sticker (the arm can cover one). Picking a gear still requires PickupFrame.
    public CameraFrame? ReturnFrame => MissedReads == 0 && LiveFrame is { } frame &&
        (frame.CalibrationNotice is null || frame.CalibrationNotice == Cam1Calibration.MarkersMissing) ? frame : null;
}

internal sealed class CameraFeed : IDisposable
{
    private const int ToleratedMisses = 3;
    private const int MaximumJpegBytes = 8 * 1024 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(2),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly CancellationTokenSource cancellation = new();
    private readonly Cam1Calibration? calibration;
    private CameraUpdate update = CameraUpdate.Waiting;
    private readonly Task poll;

    public CameraFeed(string host, int port, string token, bool useStickerCalibration)
    {
        if (useStickerCalibration) calibration = new Cam1Calibration();
        var address = new UriBuilder(Uri.UriSchemeHttp, host, port, "frame.jpg").Uri;
        Source = address.AbsoluteUri;
        poll = Task.Run(() => PollAsync(address, token, cancellation.Token));
    }

    public string Source { get; }
    public CameraUpdate Snapshot => Volatile.Read(ref update);

    public void Dispose()
    {
        cancellation.Cancel();
        _ = poll.ContinueWith(_ => cancellation.Dispose(), TaskScheduler.Default);
    }

    private async Task PollAsync(Uri address, string token, CancellationToken stop)
    {
        CameraFrame? last = null;
        var continuity = 0L;
        long configurationRevision = 0;
        int misses = 0;
        string? lastBreak = null;

        void Publish(string? problem) =>
            Volatile.Write(ref update, new(last, problem, continuity, misses, lastBreak, configurationRevision));

        void Miss(string reason, bool retryable)
        {
            misses = Math.Min(misses + 1, ToleratedMisses + 1);
            if (retryable && misses <= ToleratedMisses && last is { IsFresh: true } &&
                last.Continuity == continuity && Snapshot.Problem is null)
            {
                Publish(null);
                return;
            }
            if (Snapshot.Problem is null || !retryable)
            {
                continuity++;
                lastBreak = retryable && misses > ToleratedMisses ? $"CAM1 영상 수신 연속 {misses}회 실패" : reason;
            }
            Publish(reason);
        }
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.Add("X-Teaching-Token", token);
                var requestStartedAt = Stopwatch.GetTimestamp();
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                    requestTimeout.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    var error = response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized => "카메라 인증 실패 · 연결 토큰을 확인하세요.",
                        HttpStatusCode.ServiceUnavailable => "카메라 프레임 대기 · USB 카메라를 확인하세요.",
                        _ => "카메라 응답 오류 · Pi 영상 서비스와 포트를 확인하세요.",
                    };
                    bool retryable = (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout;
                    if (!retryable) configurationRevision++;
                    Miss(error, retryable);
                }
                else
                {
                    var epoch = GetHeader(response, "X-Camera-Epoch");
                    var sequenceText = GetHeader(response, "X-Frame-Sequence");
                    if (epoch is not { Length: > 0 and <= 80 }
                        || !long.TryParse(sequenceText, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
                        || sequence < 1)
                        throw new InvalidDataException();
                    if (last is null || last.Epoch != epoch || last.Sequence < sequence)
                    {
                        var image = await DecodeFrameAsync(response, requestTimeout.Token).ConfigureAwait(false);
                        if (last is not null && (last.Epoch != epoch || last.Image.PixelWidth != image.PixelWidth ||
                            last.Image.PixelHeight != image.PixelHeight))
                        {
                            lastBreak = last.Image.PixelWidth != image.PixelWidth || last.Image.PixelHeight != image.PixelHeight
                                ? $"CAM1 영상 크기 변경 · {last.Image.PixelWidth}×{last.Image.PixelHeight} → {image.PixelWidth}×{image.PixelHeight}"
                                : "CAM1 영상 송신 세션이 바뀌었습니다.";
                            configurationRevision++;
                            continuity++;
                        }
                        else if (last is { IsFresh: false } && last.Continuity == continuity)
                        {
                            lastBreak = "CAM1 새 영상을 1.5초 동안 받지 못했습니다.";
                            continuity++;
                        }
                        var frame = new CameraFrame(image, epoch, sequence, continuity) { RequestStartedAt = requestStartedAt };
                        last = calibration?.Process(frame) ?? frame;
                        misses = 0;
                        Publish(null);
                    }
                    else if (!last.IsFresh || misses != 0 || Snapshot.Problem is not null)
                        Miss("CAM1 새 프레임 수신 대기", retryable: true);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                Miss("CAM1 영상 연결 응답 없음", retryable: true);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FormatException
                or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                configurationRevision++;
                Miss("CAM1 영상 형식 오류 · JPEG 설정을 확인하세요.", retryable: false);
            }

            try
            {
                await Task.Delay(update.Problem is null ? 90 : 330, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private static string? GetHeader(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static async Task<BitmapSource> DecodeFrameAsync(HttpResponseMessage response, CancellationToken stop)
    {
        if (response.Content.Headers.ContentType?.MediaType != "image/jpeg"
            || response.Content.Headers.ContentLength is not long length || length is < 1 or > MaximumJpegBytes)
            throw new InvalidDataException();
        var data = new byte[(int)length];
        using var input = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
        await input.ReadExactlyAsync(data, stop).ConfigureAwait(false);
        using var stream = new MemoryStream(data, writable: false);
        var decoder = new JpegBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        var image = decoder.Frames[0];
        if (image.PixelWidth is < 1 or > 4096 || image.PixelHeight is < 1 or > 4096)
            throw new InvalidDataException();

        // Normalize pixel density so Uniform layout and the original pixel map use the same aspect ratio.
        var rgb = new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0);
        var stride = rgb.PixelWidth * 3;
        var pixels = new byte[stride * rgb.PixelHeight];
        rgb.CopyPixels(pixels, stride, 0);
        var result = BitmapSource.Create(rgb.PixelWidth, rgb.PixelHeight, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
        result.Freeze();
        return result;
    }
}
