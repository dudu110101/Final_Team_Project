using System.IO;

namespace VisionCell.Wpf;

internal enum SensorState { NotConfigured, Connecting, Ready, Fault }

// 지문 보드 연결을 유지하고, 손가락이 인식되면 번호를 알려 줍니다. 끊기면 3초 뒤 다시 연결합니다.
// 이벤트는 작업 스레드에서 발생합니다.
internal sealed class FingerprintSensor : IAsyncDisposable
{
    internal static Func<string, FpLink> Opener = FpLink.Open;

    private CancellationTokenSource? _run;
    private Task _loop = Task.CompletedTask;

    internal SensorState State { get; private set; } = SensorState.NotConfigured;
    internal string Message { get; private set; } = "지문센서 설정 전";
    internal event Action? StateChanged;
    internal event Action<int>? Matched;
    internal event Action? NotMatched;

    internal void Start(string port)
    {
        var previousRun = _run;
        previousRun?.Cancel();
        var previous = _loop;
        _run = new CancellationTokenSource();
        var token = _run.Token;
        _loop = Task.Run(async () =>
        {
            try { await previous.ConfigureAwait(false); }
            finally { previousRun?.Dispose(); }
            if (token.IsCancellationRequested) return;
            if (string.IsNullOrWhiteSpace(port)) { Set(SensorState.NotConfigured, "지문센서 설정 전"); return; }
            await RunAsync(port, token).ConfigureAwait(false);
        });
    }

    private async Task RunAsync(string port, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            FpLink? link = null;
            try
            {
                Set(SensorState.Connecting, $"{port} 지문센서 연결 중");
                link = Opener(port);
                var hello = link.Handshake(token);
                if (!hello.Ok) Set(SensorState.Fault, hello.Message);
                else
                {
                    Set(SensorState.Ready, "지문센서 연결됨");
                    await ListenAsync(link, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or ArgumentException or TimeoutException)
            {
                Set(SensorState.Fault, $"{port} 지문센서를 사용할 수 없습니다. ({ex.Message})");
            }
            finally
            {
                link?.Dispose();
            }
            try { await Task.Delay(3000, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    private async Task ListenAsync(FpLink link, CancellationToken token)
    {
        var heard = DateTime.UtcNow;
        DateTime? pinged = null;    // 조용하면 PING을 보내 연결이 살아 있는지 확인
        while (!token.IsCancellationRequested)
        {
            string? text = link.Poll(200);
            if (text is not null) { heard = DateTime.UtcNow; pinged = null; }
            else if (pinged is null && DateTime.UtcNow - heard > TimeSpan.FromSeconds(10)) { link.Ping(); pinged = DateTime.UtcNow; }
            else if (DateTime.UtcNow - pinged > TimeSpan.FromSeconds(5))
                throw new IOException("지문 보드의 응답이 끊겼습니다.");

            if (text is null) await Task.Delay(30, token).ConfigureAwait(false);
            else if (text.StartsWith("MATCH ", StringComparison.Ordinal) && int.TryParse(text.AsSpan(6), out int slot)) Matched?.Invoke(slot);
            else if (text == "NOMATCH") NotMatched?.Invoke();
            else if (text.StartsWith("PONG NOSENSOR", StringComparison.Ordinal)) throw new IOException("지문센서가 응답하지 않습니다.");
        }
    }

    private void Set(SensorState state, string message)
    {
        if (State == state && Message == message) return;
        State = state;
        Message = message;
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        _run?.Cancel();
        await _loop.ConfigureAwait(false);
        _run?.Dispose();
    }
}
