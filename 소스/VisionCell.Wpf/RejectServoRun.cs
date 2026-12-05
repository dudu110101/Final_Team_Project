using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VisionCell.Wpf;

internal sealed record RejectServoSettings(string Host, int DelayMs)
{
    private const int CurrentTimingVersion = 1;
    private const int PreviousDefaultDelayMs = 2500;
    internal const int MaximumDelayMs = 15000;
    internal static readonly RejectServoSettings Default = new("", 0);
    public int TimingVersion { get; init; }
    public string ProtectedKey { get; init; } = "";

    internal static bool IsValidHost(string? host) =>
        host is not null && IPAddress.TryParse(host, out var address) &&
        address.AddressFamily == AddressFamily.InterNetwork && address.ToString() == host &&
        address.GetAddressBytes()[0] is > 0 and < 224;

    internal RejectServoSettings WithKey(string key)
    {
        if (key.EnumerateRunes().Count() < 16)
            throw new ArgumentException("파이에 입력한 16자 이상 공유 키를 입력하세요.");
        return this with { ProtectedKey = Convert.ToBase64String(ProtectedData.Protect(
            Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser)) };
    }

    internal string? SharedKey()
    {
        if (string.IsNullOrEmpty(ProtectedKey)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(
            Convert.FromBase64String(ProtectedKey), null, DataProtectionScope.CurrentUser)); }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return null; }
    }

    internal static bool IsValidDelay(int delayMs) => delayMs is >= 0 and <= MaximumDelayMs;
    private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VisionCell", "RejectServo.json");

    internal static RejectServoSettings Load(string? path = null)
    {
        try
        {
            var value = JsonSerializer.Deserialize<RejectServoSettings>(File.ReadAllText(path ?? FilePath));
            if (value is null || !IsValidDelay(value.DelayMs)) return Default;
            // Legacy files have Port (COM) but no Host. Keep their timing only.
            if (!IsValidHost(value.Host)) value = Default with { DelayMs = value.DelayMs, TimingVersion = value.TimingVersion };
            return value.TimingVersion < CurrentTimingVersion && value.DelayMs == PreviousDefaultDelayMs
                ? value with { DelayMs = Default.DelayMs }
                : value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return Default;
        }
    }

    internal void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        PcJournalFile.Write(FilePath, this with { TimingVersion = CurrentTimingVersion });
    }
}

// The Pi reported an open GPIO18 e-stop contact.
internal sealed class RejectServoEstopException() : IOException("비상정지 버튼이 눌려 있습니다.");

// The controller refused or skipped a reject command (LOCKED, late command).
internal sealed class RejectServoCommandException(string message) : IOException(message);

internal interface IRejectServoPort : IDisposable
{
    void Write(string command);
    string Read();
}

internal sealed class RejectServoRun
{
    private readonly ConcurrentQueue<(long Due, string Command, TaskCompletionSource? Receipt)> _pending = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _writeGate = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int _delayMs;
    private bool _closing;

    private sealed record OutputMode(bool Paused)
    {
        internal TaskCompletionSource Applied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private OutputMode? _requestedMode;

    internal Task SetPausedAsync(bool paused)
    {
        lock (_writeGate)
        {
            if (_closing || !_ready.Task.IsCompletedSuccessfully || Completion.IsCompleted)
                throw new InvalidOperationException("배출 파이 연결 상태를 확인하세요.");
            if (_requestedMode?.Paused == paused) return _requestedMode.Applied.Task;
            if (_requestedMode is null && !paused) return Task.CompletedTask;
            _requestedMode?.Applied.TrySetCanceled();
            if (paused) _pending.Clear();
            _requestedMode = new(paused);
            return _requestedMode.Applied.Task;
        }
    }

    internal RejectServoRun(RejectServoSettings settings, Func<IRejectServoPort>? connect = null, bool startPaused = false)
    {
        _delayMs = settings.DelayMs;
        if (startPaused) _requestedMode = new(true);
        Completion = Task.Run(() => ExchangeLoop(connect ?? (() => new RejectPiConnection(settings, _stop.Token))));
    }

    internal Task Ready => _ready.Task;
    internal Task Completion { get; }

    internal void Schedule(string command, TaskCompletionSource? receipt = null)
    {
        lock (_writeGate)
        {
            if (_ready.Task.IsCompletedSuccessfully && !_closing && _requestedMode?.Paused != true)
                _pending.Enqueue((Stopwatch.GetTimestamp() + (long)(_delayMs / 1000d * Stopwatch.Frequency), command, receipt));
        }
    }

    internal void Stop()
    {
        lock (_writeGate)
        {
            if (_closing) return;
            _closing = true;
            _requestedMode?.Applied.TrySetCanceled();
            if (!Completion.IsCompleted) _stop.Cancel();
            _pending.Clear();
        }
    }

    internal async Task CloseAsync()
    {
        Stop();
        try { await Completion; }
        finally { _stop.Dispose(); }
    }

    private void ExchangeLoop(Func<IRejectServoPort> connect)
    {
        var token = _stop.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            using var port = connect();
            bool identified = false;
            try
            {
                var started = Stopwatch.GetTimestamp();
                while (!identified)
                {
                    Send(port, "PING", token);
                    try { WaitFor(port, "PONG CAM2-REJECT", TimeSpan.FromMilliseconds(300), token); identified = true; }
                    catch (TimeoutException) when (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3)) { }
                }

                // Reset verifies the released contact with outputs disarmed. Only Start sends ARM.
                OutputMode? applied = _requestedMode;
                bool monitorOnly = applied?.Paused == true;
                Send(port, monitorOnly ? "CHECK" : "ARM", token);
                WaitFor(port, monitorOnly ? "DISARMED" : "ARMED", TimeSpan.FromMilliseconds(400), token);
                applied?.Applied.TrySetResult();
                _ready.TrySetResult();
                long lastContact = Stopwatch.GetTimestamp();
                while (!token.IsCancellationRequested)
                {
                    long now = Stopwatch.GetTimestamp();
                    OutputMode? requested;
                    lock (_writeGate) requested = _requestedMode;
                    if (requested is not null && !ReferenceEquals(requested, applied))
                    {
                        Send(port, requested.Paused ? "STOP" : "ARM", token);
                        WaitFor(port, requested.Paused ? "STOPPED" : "ARMED", TimeSpan.FromMilliseconds(400), token);
                        applied = requested;
                        requested.Applied.TrySetResult();
                        lastContact = Stopwatch.GetTimestamp();
                        continue;
                    }
                    if (applied?.Paused != true && _pending.TryPeek(out var next) && next.Due <= now && _pending.TryDequeue(out next))
                    {
                        if (Stopwatch.GetElapsedTime(next.Due, now) > TimeSpan.FromMilliseconds(300))
                            throw new RejectServoCommandException("배출 시간이 지나 명령을 취소했습니다.");
                        lock (_writeGate)
                        {
                            if (!ReferenceEquals(applied, _requestedMode)) continue;
                            Send(port, next.Command, token);
                        }
                        WaitFor(port, "ACK " + next.Command, TimeSpan.FromMilliseconds(220), token, next.Command);
                        next.Receipt?.TrySetResult();
                        lastContact = Stopwatch.GetTimestamp();
                    }
                    else if (Stopwatch.GetElapsedTime(lastContact, now) >= TimeSpan.FromMilliseconds(200))
                    {
                        Send(port, "CHECK", token);
                        WaitFor(port, applied?.Paused == true ? "DISARMED" : "PONG ARMED", TimeSpan.FromMilliseconds(450), token, "CHECK");
                        lastContact = Stopwatch.GetTimestamp();
                    }
                    token.WaitHandle.WaitOne(10);
                }
            }
            finally
            {
                if (identified)
                {
                    try
                    {
                        port.Write("STOP");
                        WaitFor(port, "STOPPED", TimeSpan.FromMilliseconds(300), CancellationToken.None);
                    }
                    catch (Exception error) when (IsLinkError(error)) { }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ready.TrySetCanceled(token);
        }
        catch (Exception error)
        {
            lock (_writeGate)
            {
                _closing = true;
                _requestedMode?.Applied.TrySetException(error);
            }
            _ready.TrySetException(error);
            throw;
        }
    }

    private void Send(IRejectServoPort port, string command, CancellationToken token)
    {
        lock (_writeGate)
        {
            token.ThrowIfCancellationRequested();
            port.Write(command);
        }
    }

    private static void WaitFor(IRejectServoPort port, string expected, TimeSpan timeout, CancellationToken token,
        string? command = null)
    {
        var start = Stopwatch.GetTimestamp();
        do
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string reply = port.Read();
                if (reply == expected) return;
                if (reply == "ESTOP")
                    throw new RejectServoEstopException();
                if (reply == "LOCKED")
                    throw new RejectServoCommandException("배출 파이가 배출 명령을 차단했습니다. 운전을 다시 시작하세요.");
                // DISARMED means the Pi lost contact with the PC (750 ms) and released the servo.
                if (reply == "DISARMED")
                    throw new IOException("배출 파이가 배출 명령을 차단했습니다. 운전을 다시 시작하세요.");
            }
            catch (TimeoutException) { }
        } while (Stopwatch.GetElapsedTime(start) < timeout);
        throw new TimeoutException(command switch
        {
            "CHECK" => $"배출 파이 상태 확인(CHECK) 응답 없음 ({timeout.TotalMilliseconds:0}ms).",
            "OK" or "NG" => $"배출 파이의 {command} 명령 응답 없음 ({timeout.TotalMilliseconds:0}ms).",
            _ => "배출 파이의 응답을 받지 못했습니다."
        });
    }

    internal static bool IsLinkError(Exception error) =>
        error is IOException or SocketException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or TimeoutException or CryptographicException;

    // The Pi stopped answering or the Wi-Fi link failed (as opposed to a refused command or the e-stop).
    internal static bool IsLinkLost(Exception error) =>
        IsLinkError(error) && error is not RejectServoCommandException and not RejectServoEstopException;
}
