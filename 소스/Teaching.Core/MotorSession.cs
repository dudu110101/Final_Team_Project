using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Teaching.Core;

public sealed partial class MotorSession : IAsyncDisposable
{
    private const int StateMs = 1000;
    private const int IdleStateDeadlineMs = 2000;
    private const int AckMs = 1200;
    private const int EndMarginMs = 1500;
    private const int StopWaitMs = 850;
    private const int WriteMs = 250;
    private const int MaxFrame = 192;
    private const int LogLimit = 3000;
    private const int ProtocolVersion = 2;
    private const string UnconfirmedStop = "정지 응답을 확인하지 못했습니다. 장비의 실제 상태를 확인하세요.";
    private readonly object gate = new();
    private readonly Queue<LogEntry> log = new();
    private Link? current;
    private MotorMode disconnectedMode = MotorMode.Offline;
    private string disconnectedMessage = "모터 연결을 시작하세요.";
    private string? disconnectedCode;
    private int[]? lastPositionUs;
    private DateTimeOffset? lastStateResponse;
    private bool needsRecovery;
    private bool disposed;

    public MotorSnapshot Snapshot
    {
        get
        {
            lock (gate)
            {
                if (current is not { } link)
                    return new(disconnectedMode, lastPositionUs?.ToArray(), false, false, false, false, false, disconnectedMessage);
                var state = link.State;
                var fresh = IsFresh(state) && link.LastState >= link.FirstReliableState;
                var canStop = link.Ready.Task.IsCompletedSuccessfully && link.Stop is null
                    && !link.Disconnecting && link.RecoveryError is null;
                var positionUs = state?.PositionUs?.ToArray();
                if (link.Stop is not null || link.Disconnecting || link.RecoveryError is not null || link.Jog?.End is not null)
                    return new(MotorMode.Stopping, positionUs, fresh, false, false, false, canStop, "정지 및 최신 출력 확인 중");
                if (!link.Configured)
                    return new(MotorMode.Connecting, positionUs, fresh, false, false, false, canStop, "중계·Mega 연결 및 설정 확인 중");
                if (link.Jog is { } jog)
                {
                    if (jog.Acknowledged && jog.Result is null)
                        return new(MotorMode.Jogging, positionUs, fresh, false, false, false, canStop, $"M{jog.Axis + 1} 조그 중");
                    return new(MotorMode.Waiting, positionUs, fresh, false, false, false, canStop, "조그와 최신 출력 확인 중");
                }
                if (link.Ordinary is { } pending)
                {
                    if (pending.Phase != ReplyPhase.State && state?.Mode == MotorMode.Moving)
                        return new(MotorMode.Moving, positionUs, fresh, false, false, false, canStop,
                            state.LiftOnly ? "초기 자세 · M2~M6 출력 중 · M1 대기" : $"이동 중 · 적용 {pending.AppliedMs}ms · 추가 입력 대기");
                    return new(MotorMode.Waiting, positionUs, fresh, false, false, false, canStop, "장비 응답 확인 중 · 추가 입력 대기");
                }
                if (!fresh || state is null)
                    return new(MotorMode.Waiting, positionUs, false, false, false, false, canStop, "최신 모터 상태를 기다리는 중");
                if (needsRecovery || state.Mode == MotorMode.Halted)
                    return new(MotorMode.Halted, positionUs, true, false, false, false, canStop,
                        link.HaltMessage ?? "정지됨 · 출력과 작업대를 확인한 뒤 복구를 누르세요.", CanRecover: true);
                if (state.Mode == MotorMode.Off)
                    return new(MotorMode.Off, null, true, true, false, false, canStop,
                        state.LiftOnly ? "M2~M6 출력 유지 · 초기 자세를 눌러 M1까지 초기화하세요." : "출력 꺼짐 · 초기 자세로 활성화");
                if (state.Mode == MotorMode.Idle)
                    return new(MotorMode.Idle, positionUs, true, true, true, true, canStop,
                        link.IdleMessage ?? "대기 · 조절 및 기록 가능", CanJog: true);
                return new(MotorMode.Moving, positionUs, true, false, false, false, canStop, "이동 중");
            }
        }
    }

    public (bool Relay, bool Arduino, bool Configured, string? Failure) ConnectionStatus
    {
        get
        {
            lock (gate)
                return current is { } link
                    ? (link.Bridge.Task.IsCompletedSuccessfully, link.Ready.Task.IsCompletedSuccessfully && IsFresh(link.State),
                        link.Configured, null)
                    : (false, false, false, disconnectedCode);
        }
    }

    public DateTimeOffset? LastStateResponse
    {
        get { lock (gate) return lastStateResponse; }
    }

    public CancellationToken ConnectionLost
    {
        get
        {
            lock (gate) return current?.Token ?? new CancellationToken(canceled: true);
        }
    }

    public IDisposable? RequireFreshStateDuringOperation()
    {
        lock (gate)
        {
            if (current is not { } link) return null;
            link.ActiveOperations++;
            return new ActiveOperation(this, link);
        }
    }

    public async Task ConnectAsync(string host, int port, string token, MotionSettings settings,
        CancellationToken cancellationToken = default)
    {
        settings = settings.CheckedCopy();
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535
            || !ValidToken(token))
            throw new TeachingException("INVALID", "Pi 주소, 제어 포트와 연결 토큰을 확인하세요.");
        Link link;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current is not null) throw Busy();
            link = new(RandomNumberGenerator.GetInt32(1, int.MaxValue), settings);
            current = link;
            lastPositionUs = null;
            lastStateResponse = null;
            AddLog("이벤트", 0, "CONNECT", "연결 시작");
        }

        using var connectToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, link.Token);
        try
        {
            await link.Client.ConnectAsync(host.Trim(), port, connectToken.Token).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(3), connectToken.Token).ConfigureAwait(false);
            lock (gate)
            {
                EnsureCurrent(link);
                link.Stream = link.Client.GetStream();
                SendLocked(link, $"AUTH,{token}", 0, "AUTH");
                _ = ReadAsync(link);
            }
            await link.Bridge.Task.WaitAsync(TimeSpan.FromSeconds(3), connectToken.Token).ConfigureAwait(false);
            var ready = link.Ready.Task.WaitAsync(TimeSpan.FromSeconds(8), connectToken.Token);
            while (!ready.IsCompleted)
            {
                connectToken.Token.ThrowIfCancellationRequested();
                lock (gate)
                {
                    EnsureCurrent(link);
                    if (!link.Ready.Task.IsCompleted)
                        SendLocked(link, $"HELLO,{ProtocolVersion},{Number(link.Id)}", 0, "HELLO");
                }
                await Task.WhenAny(ready, Task.Delay(300, connectToken.Token)).ConfigureAwait(false);
            }
            await ready.ConfigureAwait(false);

            Task configured;
            lock (gate)
            {
                EnsureCurrent(link);
                _ = MaintainAsync(link);
                configured = ConfigureLocked(link, settings);
            }
            await configured.WaitAsync(connectToken.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or IOException or TimeoutException
            or OperationCanceledException or ObjectDisposedException or TeachingException or ArgumentException)
        {
            TeachingException failure;
            lock (gate)
            {
                failure = link.Failure ?? ex as TeachingException ??
                    (ex is TimeoutException
                        ? new("TIMEOUT", "연결 응답 시간이 지났습니다. Pi와 Mega의 전원, 포트와 USB 연결을 확인하세요.", ex)
                        : new("LINK", "모터에 연결할 수 없습니다. Pi 주소와 제어 포트, 네트워크 연결을 확인하세요.", ex));
                if (ReferenceEquals(current, link)) CloseLocked(link, failure);
            }
            throw failure;
        }
    }

    public Task UpdateSettingsAsync(MotionSettings settings)
    {
        settings = settings.CheckedCopy();
        lock (gate) return ConfigureLocked(RequireReadyLocked(allowOff: true, allowHalted: true), settings);
    }

    public Task InitializeAsync()
    {
        lock (gate)
        {
            var link = RequireReadyLocked(allowOff: true);
            var target = link.Settings.Limits.Select(limit => limit.InitialUs).ToArray();
            link.Settings.CheckTarget(target);
            return IssueLocked(link, "INIT", $"move_ms={Number(link.Settings.InitMs)}", target, requestedMs: link.Settings.InitMs);
        }
    }

    public Task StepAsync(int joint, int deltaUs)
    {
        if (joint is < 0 or > 5 || deltaUs is not (-20 or -10 or -5 or -1 or 1 or 5 or 10 or 20))
            throw new TeachingException("INVALID", "모터 번호와 단계 증감량(1, 5, 10, 20µs)을 확인하세요.");
        lock (gate)
        {
            var link = RequireReadyLocked(allowOff: false);
            var target = link.State!.PositionUs!.ToArray();
            target[joint] += deltaUs;
            return MoveLocked(link, target, link.Settings.StepMs);
        }
    }

    public Task MoveAsync(int[] targetUs, int moveMs)
        => MoveAsync(targetUs, moveMs, CancellationToken.None);

    public Task MoveAsync(int[] targetUs, int moveMs, CancellationToken cancellationToken)
    {
        if (targetUs is not { Length: 6 } || moveMs is < 100 or > 60000)
            throw new TeachingException("INVALID", "명령 펄스 6개와 100~60000ms 이동 시간을 입력하세요.");
        lock (gate)
        {
            // Check inside the same lock that selects the device link. An old playback
            // cancellation must prevent sending to a newly connected link.
            cancellationToken.ThrowIfCancellationRequested();
            var link = RequireReadyLocked(allowOff: false);
            return MoveLocked(link, targetUs.ToArray(), moveMs);
        }
    }

    public Task StopAsync()
    {
        lock (gate)
        {
            if (current is not { } link || !link.Ready.Task.IsCompletedSuccessfully)
                throw new TeachingException("OFFLINE", "정지 요청을 보낼 모터 연결이 없습니다. 연결과 실제 출력을 확인하세요.");
            return StopLocked(link).Completion.Task;
        }
    }

    public Task RecoverAsync()
    {
        lock (gate)
        {
            var link = RequireReadyLocked(allowOff: true, allowHalted: true);
            return IssueLocked(link, "RECOVER", target: link.State!.PositionUs);
        }
    }

    public int[] CapturePositionUs()
    {
        lock (gate) return RequireReadyLocked(allowOff: false).State!.PositionUs!.ToArray();
    }

    public Task DisconnectAsync()
    {
        lock (gate)
        {
            if (current is not { } link)
            {
                disconnectedMode = MotorMode.Offline;
                disconnectedCode = null;
                disconnectedMessage = "모터 연결이 종료되었습니다.";
                return Task.CompletedTask;
            }
            if (link.DisconnectTask is not null) return link.DisconnectTask;
            link.Disconnecting = true;
            var stopping = link.Ready.Task.IsCompletedSuccessfully &&
                (link.Ordinary is not null || link.Stop is not null || link.Jog is not null
                    || link.State?.Mode is MotorMode.Moving or MotorMode.Jogging || link.Cylinder?.Phase is 1 or 2 or 3);
            link.DisconnectTask = DisconnectCoreAsync(link, stopping ? StopLocked(link).Completion.Task : null);
            return link.DisconnectTask;
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) disposed = true;
        await DisconnectAsync().ConfigureAwait(false);
    }

    public string ExportLog()
    {
        LogEntry[] entries;
        lock (gate) entries = log.ToArray();
        var csv = new StringBuilder("UTC,방향,ID,유형,내용\r\n");
        foreach (var entry in entries)
            csv.Append(entry.Time.ToString("O", CultureInfo.InvariantCulture)).Append(',')
                .Append(entry.Direction).Append(',').Append(Number(entry.Id)).Append(',').Append(entry.Type)
                .Append(",\"").Append(entry.Detail.Replace("\"", "\"\"")).Append("\"\r\n");
        return csv.ToString();
    }

    private Task MoveLocked(Link link, int[] target, int moveMs)
    {
        link.Settings.CheckTarget(target);
        return IssueLocked(link, "MOVE", $"move_ms={Number(moveMs)},target_us={Vector(target)}", target, requestedMs: moveMs);
    }

    private Task ConfigureLocked(Link link, MotionSettings settings)
    {
        var limits = settings.Limits;
        if (link.State?.PositionUs is { } positionUs) settings.CheckTarget(positionUs);
        return IssueLocked(link, "CFG",
            $"min_us={Vector(limits.Select(limit => limit.MinUs))},max_us={Vector(limits.Select(limit => limit.MaxUs))},"
            + $"initial_us={Vector(limits.Select(limit => limit.InitialUs))},max_us_per_s={Vector(limits.Select(limit => limit.MaxUsPerSecond))}",
            nextSettings: settings);
    }

    private Task IssueLocked(Link link, string kind, string data = "", int[]? target = null,
        MotionSettings? nextSettings = null, int requestedMs = 0)
    {
        var expectedMs = 0;
        var legacyExpectedMs = 0;
        if (kind == "INIT" && link.State?.PositionUs is null)
            expectedMs = 2 * requestedMs;
        if (kind is "INIT" or "MOVE" && target is not null && link.State?.PositionUs is { } start)
        {
            expectedMs = legacyExpectedMs = requestedMs;
            for (var axis = 0; axis < start.Length; axis++)
            {
                var speed = link.Settings.Limits[axis].MaxUsPerSecond;
                var distance = Math.Abs(target[axis] - start[axis]);
                expectedMs = Math.Max(expectedMs, (1250 * distance + speed - 1) / speed);
                legacyExpectedMs = Math.Max(legacyExpectedMs, (1500 * distance + speed - 1) / speed);
            }
        }
        var pending = new Pending(NextCommandIdLocked(link), kind, target, nextSettings, expectedMs, legacyExpectedMs);
        link.Ordinary = pending;
        if (kind is "CYL" or "CYLMAN") link.CylinderMotionId = pending.Id;
        link.IdleMessage = null;
        SendLocked(link, Frame(link, kind, pending.Id, data), pending.Id, kind, data);
        return pending.Completion.Task;
    }

    private Pending StopLocked(Link link)
    {
        if (link.Stop is { } currentStop) return currentStop;
        needsRecovery = true;
        var stop = new Pending(NextCommandIdLocked(link), "STOP", null, null, 0);
        link.Stop = stop;
        SendLocked(link, $"STOP,{Number(link.Id)},{Number(stop.Id)}", stop.Id, "STOP");
        return stop;
    }

    private Link RequireReadyLocked(bool allowOff, bool allowHalted = false)
    {
        if (current is not { } link)
            throw new TeachingException("OFFLINE", "모터 연결을 확인한 뒤 다시 시도하세요.");
        if (!link.Configured || link.Ordinary is not null || link.Stop is not null || link.Jog is not null
            || link.Disconnecting || link.RecoveryError is not null || link.State?.Mode is MotorMode.Moving or MotorMode.Jogging)
            throw Busy();
        if (!IsFresh(link.State) || link.LastState < link.FirstReliableState)
            throw new TeachingException("STALE", "최신 모터 상태가 없습니다. 상태가 갱신될 때까지 기다리세요.");
        if (!allowHalted && (needsRecovery || link.State!.Mode == MotorMode.Halted))
            throw new TeachingException("HALTED", "정지 상태입니다. 출력과 작업대를 확인한 뒤 복구를 누르세요.");
        if (!allowOff && link.State!.Mode != MotorMode.Idle)
            throw new TeachingException("OFF", "출력이 꺼져 있습니다. 작업대를 확인하고 초기 자세를 눌러 활성화하세요.");
        return link;
    }

    private async Task DisconnectCoreAsync(Link link, Task? stopping)
    {
        TeachingException? failure = null;
        if (stopping is not null)
        {
            try { await stopping.WaitAsync(TimeSpan.FromMilliseconds(StopWaitMs)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TeachingException or TimeoutException)
            {
                failure = new("STOP_UNCONFIRMED", UnconfirmedStop, ex);
            }
        }
        lock (gate)
        {
            if (ReferenceEquals(current, link)) CloseLocked(link, failure);
        }
    }

    private async Task MaintainAsync(Link link)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        var lastPingAt = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
        try
        {
            while (!link.Token.IsCancellationRequested)
            {
                Task? send = null;
                lock (gate)
                {
                    if (!ReferenceEquals(current, link)) return;
                    if (link.LastPing == int.MaxValue)
                    {
                        CloseLocked(link, new("SESSION", "상태 요청 번호 한도에 도달했습니다. 다시 연결하세요."));
                        return;
                    }
                    if (link.RecoveryError is null)
                    {
                        var timedOut = link.Stop is { } stop && Expired(stop)
                            || link.Stop is null && (link.Ordinary is { } ordinary && Expired(ordinary)
                                || JogTimedOut(link.Jog));
                        if (timedOut)
                            RecoverLocked(link, new("TIMEOUT", "명령 응답이 끊겼습니다. 동작 결과를 확인한 뒤 다시 연결하세요."));
                        else if (!IsFresh(link.State) && Stopwatch.GetElapsedTime(link.ReadyAt).TotalMilliseconds >= StateMs)
                        {
                            if (!CanWaitForIdleState(link))
                                RecoverLocked(link, StaleState());
                            else if (CloseExpiredIdleStateLocked(link))
                                return;
                        }
                    }
                    if (Stopwatch.GetElapsedTime(lastPingAt).TotalMilliseconds >= 195)
                    {
                        lastPingAt = Stopwatch.GetTimestamp();
                        var sequence = ++link.LastPing;
                        link.PingTimes[sequence % link.PingTimes.Length] = lastPingAt;
                        send = SendLocked(link, $"PING,{Number(link.Id)},{Number(sequence)}", sequence, "PING");
                    }
                    send = MaintainJogLocked(link) ?? send;
                }
                if (send is not null) await send.ConfigureAwait(false);
                if (!await timer.WaitForNextTickAsync(link.Token).ConfigureAwait(false)) return;
            }
        }
        catch (OperationCanceledException) when (link.Token.IsCancellationRequested) { }
    }

    private void RecoverLocked(Link link, TeachingException failure)
    {
        link.RecoveryError = failure;
        var stop = StopLocked(link);
        _ = RecoverAsync(link, stop.Completion.Task);
    }

    private async Task RecoverAsync(Link link, Task stopping)
    {
        try { await stopping.WaitAsync(TimeSpan.FromMilliseconds(StopWaitMs)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TeachingException or TimeoutException) { }
        lock (gate)
        {
            if (ReferenceEquals(current, link)) CloseLocked(link, link.RecoveryError);
        }
    }

    private void CloseLocked(Link link, TeachingException? failure)
    {
        if (!ReferenceEquals(current, link)) return;
        failure = link.RecoveryError ?? failure;
        if (failure is not null && link.Ready.Task.IsCompletedSuccessfully
            || link.Jog is not null || link.Ordinary?.Kind is "MOVE" or "INIT" || link.Stop is not null)
            needsRecovery = true;
        if (failure is not null && link.Disconnecting && link.Stop is not null && failure.Code != "STOP_UNCONFIRMED")
            failure = new("STOP_UNCONFIRMED", UnconfirmedStop, failure);
        link.Failure = failure;
        current = null;
        lastPositionUs = link.State?.PositionUs?.ToArray();
        disconnectedMode = failure is null ? MotorMode.Offline : MotorMode.Fault;
        disconnectedCode = failure?.Code;
        disconnectedMessage = failure?.Message ?? "모터 연결이 종료되었습니다.";
        var pendingError = failure ?? new TeachingException("OFFLINE", "모터 연결이 종료되었습니다.");
        link.Ordinary?.Completion.TrySetException(pendingError);
        link.Stop?.Completion.TrySetException(pendingError);
        link.Jog?.Completion.TrySetException(pendingError);
        AddLog("이벤트", 0, failure?.Code ?? "DISCONNECT", disconnectedMessage);
        link.Lifetime.Cancel();
        link.Client.Dispose();
        link.Lifetime.Dispose();
    }

    private void EnsureCurrent(Link link)
    {
        if (!ReferenceEquals(current, link))
            throw link.Failure ?? new TeachingException("OFFLINE", "연결이 취소되었습니다.");
    }

    private int NextCommandIdLocked(Link link)
    {
        if (link.CommandId < int.MaxValue) return ++link.CommandId;
        var failure = new TeachingException("SESSION", "명령 번호 한도에 도달했습니다. 다시 연결하세요.");
        CloseLocked(link, failure);
        throw failure;
    }

    private static bool Expired(Pending pending) =>
        Stopwatch.GetElapsedTime(pending.PhaseStarted).TotalMilliseconds >= pending.PhaseTimeoutMs;
    private static bool IsFresh(DeviceState? state) =>
        state is not null && Stopwatch.GetElapsedTime(state.PingAt).TotalMilliseconds < StateMs;
    private bool CanWaitForIdleState(Link link) =>
        link.Configured && !needsRecovery && !link.Disconnecting && link.ActiveOperations == 0
        && link.Ordinary is null && link.Stop is null && link.Jog is null
        && link.LastState >= link.FirstReliableState
        && link.State is { Mode: MotorMode.Off or MotorMode.Idle }
        && link.CylinderMotionId == 0
        && (link.CylinderReportsExpected || link.Cylinder is not null
            ? link.Cylinder is { Phase: 0 or 4 } && link.CylinderSequence >= link.LastState
            : true);

    private bool CloseExpiredIdleStateLocked(Link link)
    {
        if (Stopwatch.GetElapsedTime(link.State!.PingAt).TotalMilliseconds < IdleStateDeadlineMs)
            return false;
        CloseLocked(link, StaleState());
        return true;
    }

    private static TeachingException StaleState() =>
        new("STALE", "모터 상태가 오래되었습니다. Mega와 Pi 연결을 확인하세요.");
    private static TeachingException Busy() => new("BUSY", "현재 동작 또는 상태 확인이 끝난 뒤 다시 조절하세요.");
    private static bool ValidToken(string? token) => token is { Length: >= 16 and <= 64 }
        && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Vector(IEnumerable<int> values) => string.Join('/', values.Select(Number));
    private static string Frame(Link link, string kind, int id, string data = "") =>
        $"{kind},{Number(link.Id)},{Number(id)}" + (data.Length == 0 ? "" : "," + data);

    private void AddLog(string direction, int id, string type, string detail = "")
    {
        if (log.Count == LogLimit) log.Dequeue();
        log.Enqueue(new(DateTimeOffset.UtcNow, direction, id, type, detail));
    }

    private sealed record LogEntry(DateTimeOffset Time, string Direction, int Id, string Type, string Detail);
    private sealed record DeviceState(MotorMode Mode, int[]? PositionUs, long PingAt, bool LiftOnly = false);
    private enum ReplyPhase { Ack, Done, State }

    private sealed class Pending(int id, string kind, int[]? target, MotionSettings? nextSettings,
        int expectedMs, int legacyExpectedMs = 0)
    {
        public int Id { get; } = id;
        public string Kind { get; } = kind;
        public int[]? Target { get; } = target;
        public MotionSettings? NextSettings { get; } = nextSettings;
        public int ExpectedMs { get; } = expectedMs;
        public int LegacyExpectedMs { get; } = legacyExpectedMs;
        public TaskCompletionSource Completion { get; } = NewSignal();
        public ReplyPhase Phase { get; set; }
        public int AppliedMs { get; set; }
        public long PhaseStarted { get; set; } = Stopwatch.GetTimestamp();
        public int PhaseTimeoutMs { get; set; } = AckMs;
        public int FirstUsableState { get; set; }
    }

    private sealed class ActiveOperation(MotorSession session, Link link) : IDisposable
    {
        private Link? active = link;

        public void Dispose()
        {
            lock (session.gate)
            {
                if (active is not { } link) return;
                link.ActiveOperations--;
                active = null;
            }
        }
    }

    private sealed class Link
    {
        public int Id { get; }
        public CancellationTokenSource Lifetime { get; } = new();
        public CancellationToken Token { get; }
        public TcpClient Client { get; } = new() { NoDelay = true };
        public NetworkStream Stream { get; set; } = null!;
        public Task WriteTail { get; set; } = Task.CompletedTask;
        public TaskCompletionSource Bridge { get; } = NewSignal();
        public TaskCompletionSource Ready { get; } = NewSignal();
        public long ReadyAt { get; set; }
        public TeachingException? Failure { get; set; }
        public TeachingException? RecoveryError { get; set; }
        public MotionSettings Settings { get; set; }
        public bool Configured { get; set; }
        public int ActiveOperations { get; set; }
        public bool Disconnecting { get; set; }
        public Task? DisconnectTask { get; set; }
        public int CommandId { get; set; }
        public int LastPing { get; set; }
        public int LastState { get; set; }
        public int FirstReliableState { get; set; }
        public long[] PingTimes { get; } = new long[16];
        public DeviceState? State { get; set; }
        public CylinderState? Cylinder { get; set; }
        public int CylinderSequence { get; set; }
        public int CylinderMotionId { get; set; }
        public bool CylinderReportsExpected { get; set; }
        public Pending? Ordinary { get; set; }
        public Pending? Stop { get; set; }
        public JogRun? Jog { get; set; }
        public string? IdleMessage { get; set; }
        public string? HaltMessage { get; set; }

        public Link(int id, MotionSettings settings)
        {
            Id = id;
            Settings = settings;
            Token = Lifetime.Token;
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
