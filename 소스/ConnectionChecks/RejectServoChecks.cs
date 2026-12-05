using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using VisionCell.Wpf;
using VisionCell.Wpf.Models;

internal static class RejectServoChecks
{
    internal static async Task RunAsync()
    {
        CheckSettingsButton();
        CheckDisabledDefault();
        CheckLegacyPortMigration();
        await CheckNormalAndRejectCommandsAsync();
        await CheckCanceledReservationAsync();
        await CheckMonitoredPauseAsync();
        await CheckLockedResponseAsync();
        await CheckDelayedHeartbeatAsync();
        await CheckMissingReplyAsync("CHECK");
        await CheckMissingReplyAsync("NG");
        await CheckEstopRefusesArmAsync();
        await CheckEstopDuringRunAsync();
        Func<Task>[] safetyChecks = [
            CheckSideInterruptionAsync,
            CheckExistingInterlockAsync,
            CheckFaultedRunCannotStartAsync,
            CheckStopNoticeAsync,
            CheckManualStopNoticeAsync,
            CheckEstopStopsLineAsync,
            CheckUnconfiguredPiBlocksStartAsync,
            CheckMissingPiBlocksStartAsync
        ];
        var failures = new List<string>();
        foreach (var check in safetyChecks)
        {
            try { await check(); }
            catch (Exception error) { failures.Add(error.Message); }
        }
        Expect(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void CheckSettingsButton()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var screen = new Cam2Screen();
                Expect(Children(screen).OfType<Button>().Any(button => Equals(button.Content, "배출 설정")),
                    "CAM2 reject settings button is missing.");
            }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Expect(thread.Join(TimeSpan.FromSeconds(10)), "CAM2 settings view did not load.");
        if (failure is not null) throw failure;
        Console.WriteLine("PASS: CAM2 settings button.");
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in Children(child)) yield return descendant;
        }
    }

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(4);

    private static void CheckDisabledDefault()
    {
        string path = Path.Combine(Path.GetTempPath(), $"VisionCell-reject-{Guid.NewGuid():N}.json");
        var settings = RejectServoSettings.Load(path);
        Expect(settings.Host.Length == 0 && settings.DelayMs == 0, "An unconfigured installation must start with reject disabled.");
        Console.WriteLine("PASS: absent reject configuration is disabled.");
    }

    private static async Task CheckNormalAndRejectCommandsAsync()
    {
        var port = new TestPort();
        var run = new RejectServoRun(new("TEST", 0), () => port);
        try
        {
            await run.Ready.WaitAsync(TestTimeout);
            run.Schedule("OK");
            run.Schedule("NG");
            await port.ReceivedCommand.Task.WaitAsync(TestTimeout);
        }
        finally { await run.CloseAsync(); }

        Expect(port.Writes.Where(IsMotion).SequenceEqual(new[] { "OK", "NG" }) &&
            port.Writes.Last() == "STOP", "Normal and reject commands must be sent in result order and followed by STOP.");
        Console.WriteLine("PASS: OK/NG order and STOP handshake.");
    }

    private static void CheckLegacyPortMigration()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"Port":"COM3","DelayMs":1234,"TimingVersion":1}""");
            var edited = RejectServoSettings.Load(path);
            Expect(edited.Host.Length == 0 && edited.DelayMs == 1234,
                "Migrating a legacy COM device must clear the endpoint and preserve the configured delay.");
            File.WriteAllText(path, """{"Port":"COM3","DelayMs":2500}""");
            Expect(RejectServoSettings.Load(path).DelayMs == 0, "The former default delay must migrate to 0 ms.");
        }
        finally { File.Delete(path); }
        Console.WriteLine("PASS: legacy COM settings require a new Wi-Fi address and preserve custom timing.");
    }

    private static async Task CheckCanceledReservationAsync()
    {
        var port = new TestPort();
        var run = new RejectServoRun(new("TEST", 5000), () => port);
        try
        {
            await run.Ready.WaitAsync(TestTimeout);
            run.Schedule("NG");
        }
        finally { await run.CloseAsync(); }

        Expect(!port.Writes.Any(IsMotion) && port.Writes.Last() == "STOP",
            "A stopped run must discard a scheduled command before it reaches the Pi.");
        Console.WriteLine("PASS: STOP cancels a delayed reservation.");
    }

    private static async Task CheckMonitoredPauseAsync()
    {
        var port = new TestPort();
        var run = new RejectServoRun(new("TEST", 900), () => port);
        try
        {
            await run.Ready.WaitAsync(TestTimeout);
            run.Schedule("NG");
            await run.SetPausedAsync(true).WaitAsync(TestTimeout);
            run.Schedule("NG");
            await port.SecondCheck.Task.WaitAsync(TestTimeout);
            await run.SetPausedAsync(false).WaitAsync(TestTimeout);
            run.Schedule("OK");
            await Task.Delay(1050);
            Expect(port.Writes.Where(IsMotion).SequenceEqual(new[] { "OK" }),
                "Paused and pre-pause reject commands must never reach the Pi.");
            Expect(port.Writes.Count(command => command == "ARM") == 2, "Resume must rearm exactly once.");
            await run.SetPausedAsync(true).WaitAsync(TestTimeout);
            port.Estop = true;
            try { await run.Completion.WaitAsync(TestTimeout); throw new Exception("Missed e-stop while paused."); }
            catch (RejectServoEstopException) { }
        }
        finally
        {
            try { await run.CloseAsync(); } catch (RejectServoEstopException) { }
        }
        Console.WriteLine("PASS: paused line keeps monitoring e-stop with outputs off and drops stale reservations.");
    }

    private static async Task CheckLockedResponseAsync()
    {
        var port = new TestPort(locked: true);
        var run = new RejectServoRun(new("TEST", 0), () => port);
        try
        {
            await run.Ready.WaitAsync(TestTimeout);
            run.Schedule("NG");
            run.Schedule("OK");
            try
            {
                await run.Completion.WaitAsync(TestTimeout);
                throw new InvalidOperationException("LOCKED must fault the run.");
            }
            catch (IOException) { }
        }
        finally
        {
            try { await run.CloseAsync(); }
            catch (IOException) { }
        }

        Expect(port.Writes.Where(IsMotion).SequenceEqual(new[] { "NG" }) && port.Writes.Last() == "STOP",
            "After LOCKED, a queued OK must be suppressed and STOP must be sent.");
        Console.WriteLine("PASS: LOCKED halts the sequence and sends STOP.");
    }

    private static async Task CheckSideInterruptionAsync()
    {
        var station = new StationViewModel();
        MarkCam2Ready(station);
        var port = new TestPort();
        var run = new RejectServoRun(new("TEST", 5000), () => port);
        await run.Ready.WaitAsync(TestTimeout);
        run.Schedule("NG");
        SetField(station, "_rejectRun", run);
        SendHeightMessage(station, """{"type":"status","ready":false,"message":"TEST SIDE CAMERA OFFLINE"}""");
        bool cancelledImmediately = GetField(station, "_rejectRun") is null;
        bool staleBadge = station.Cam2.Height.Connection.IsOnline;
        await FinishFixtureAsync(station, run);
        await ((Task)GetField(station, "_stopWork")!).WaitAsync(TestTimeout);
        Expect(staleBadge && cancelledImmediately && !port.Writes.Any(IsMotion),
            "Side interruption must cancel the servo even while the connection badge is still online.");
        Expect(station.LineStatus == "CAM2 측면 영상 끊김 · 운전 정지",
            $"The side camera stop headline must identify the interrupted feed. Actual: {station.LineStatus}");
        Console.WriteLine("PASS: immediate side camera interruption cancels the reservation.");
    }

    private static async Task CheckDelayedHeartbeatAsync()
    {
        var port = new TestPort(delayedCommand: "CHECK", delayMs: 330);
        var run = new RejectServoRun(new("TEST", 0), () => port);
        try
        {
            await run.Ready.WaitAsync(TestTimeout);
            // A second CHECK is issued only after the first delayed reply was accepted.
            var first = await Task.WhenAny(port.SecondCheck.Task, run.Completion).WaitAsync(TestTimeout);
            Expect(first == port.SecondCheck.Task, "A delayed CHECK reply must allow the next heartbeat.");
        }
        finally { await run.CloseAsync(); }
        Console.WriteLine("PASS: 330 ms heartbeat reply keeps the Pi link active.");
    }

    private static async Task CheckMissingReplyAsync(string command)
    {
        // A reply at 330 ms is too late for NG; 650 ms is too late for CHECK.
        var port = new TestPort(delayedCommand: command, delayMs: command == "CHECK" ? 650 : 330);
        var run = new RejectServoRun(new("TEST", 0), () => port);
        try
        {
            await run.Ready.WaitAsync(TestTimeout);
            if (command == "NG") run.Schedule(command);
            await Task.WhenAny(run.Completion, Task.Delay(TestTimeout));
            string limit = command == "CHECK" ? "450ms" : "220ms";
            Expect(run.Completion.IsFaulted && run.Completion.Exception!.GetBaseException() is TimeoutException error &&
                error.Message.Contains(command) && error.Message.Contains(limit),
                $"A late {command} reply must identify the command and its timeout.");
            Expect(port.Writes.Count(item => item == command) == 1 && port.Writes.Last() == "STOP",
                $"A timed-out {command} must stop without retrying.");
        }
        finally
        {
            try { await run.CloseAsync(); }
            catch (TimeoutException) { }
        }
        Console.WriteLine($"PASS: late {command} reply stops the run without a retry.");
    }

    private static async Task CheckExistingInterlockAsync()
    {
        var station = new StationViewModel();
        SetField(station, "_location", new Location(Screen.Monitor));
        SetField(station, "_cam3VideoLost", true);
        ((InspectionLine)GetField(station, "_line")!).SetDrive(DriveState.Running);
        MarkCam2Ready(station);
        var port = new TestPort();
        var run = new RejectServoRun(new("TEST", 5000), () => port);
        await run.Ready.WaitAsync(TestTimeout);
        run.Schedule("NG");
        SetField(station, "_rejectRun", run);
        Invoke(station, "OnTick", null, EventArgs.Empty);
        bool running = station.Running;
        bool cancelled = GetField(station, "_rejectRun") is null;
        await FinishFixtureAsync(station, run);
        Expect(running && cancelled && !port.Writes.Any(IsMotion),
            "An existing non-CAM2 interlock must cancel servo reservations without forcing a full line stop.");
        Console.WriteLine("PASS: existing camera interlock keeps its line recovery path.");
    }

    private static async Task CheckFaultedRunCannotStartAsync()
    {
        var station = new StationViewModel();
        SetField(station, "_location", new Location(Screen.Monitor));
        MarkCam2Ready(station);
        var port = new TestPort(locked: true);
        var run = new RejectServoRun(new("TEST", 0), () => port);
        try
        {
            await run.Ready.WaitAsync(TestTimeout);
            run.Schedule("NG");
            try { await run.Completion.WaitAsync(TestTimeout); }
            catch (IOException) { }
            SetField(station, "_rejectSettings", new RejectServoSettings("TEST", 0));
            SetField(station, "_rejectRun", run);
            await (Task)Invoke(station, "StartLineWithRejectServoAsync")!;
            Expect(!station.Running, "A faulted Pi must never allow a configured line to start.");
        }
        finally { await FinishFixtureAsync(station, run); }
        Console.WriteLine("PASS: failed Pi cannot allow the line to start.");
    }

    private static async Task CheckStopNoticeAsync()
    {
        var loadingStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var station = new StationViewModel
        {
            StopLoadingAsync = () => loadingStop.Task
        };
        var port = new TestPort(delayedCommand: "CHECK", delayMs: 650);
        var run = new RejectServoRun(new("TEST", 0), () => port);
        await run.Ready.WaitAsync(TestTimeout);
        SetField(station, "_rejectRun", run);
        var observer = (Task)Invoke(station, "ObserveRejectLinkAsync", run)!;
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        station.StopLoadingAsync = () => { stopStarted.TrySetResult(); return loadingStop.Task; };
        await stopStarted.Task.WaitAsync(TestTimeout);
        string pending = station.LineStatus;
        loadingStop.SetException(new IOException("TEST CAM3 STOP FAILURE"));
        await observer.WaitAsync(TestTimeout);
        Expect(pending == "배출 파이 응답 없음 · 운전 정지 요청 중" &&
            station.LineStatus == "배출 파이 응답 없음 · 장비 정지 확인 필요",
            $"The Pi timeout must remain first before and after the separate loading stop failure. Actual: {pending} / {station.LineStatus}");
        var detail = (string?)typeof(StationViewModel).GetProperty("LineStatusDetail")?.GetValue(station);
        Expect(detail?.Contains("450ms", StringComparison.Ordinal) == true &&
            detail.Contains("TEST CAM3 STOP FAILURE", StringComparison.Ordinal) && station.RejectServoStatus.Contains("CHECK"),
            "The Pi command timeout and loading stop failure must both remain available in details.");
        Expect(station.EmergencyWarning, "A lost Pi link must be handled as an emergency stop.");
        Console.WriteLine("PASS: both servo and equipment stop errors remain visible.");
    }

    private static async Task CheckManualStopNoticeAsync()
    {
        var station = new StationViewModel();
        SetField(station, "_location", new Location(Screen.Monitor));
        ((InspectionLine)GetField(station, "_line")!).SetDrive(DriveState.Running);
        station.EmergencyStopCommand.Execute(null);
        await ((Task)GetField(station, "_stopWork")!).WaitAsync(TestTimeout);
        Expect(station.LineStatus == "작업자 긴급 정지 · 운전 정지" && station.EmergencyWarning && station.Stopped,
            $"A manual emergency stop must retain its operator cause. Actual: {station.LineStatus}");
        Console.WriteLine("PASS: operator emergency stop keeps its own headline.");
    }

    private static async Task CheckEstopRefusesArmAsync()
    {
        var port = new TestPort(estopAtStart: true);
        var run = new RejectServoRun(new("TEST", 0), () => port);
        try
        {
            try
            {
                await run.Ready.WaitAsync(TestTimeout);
                throw new InvalidOperationException("ARM must be refused while the e-stop is pressed.");
            }
            catch (RejectServoEstopException) { }
        }
        finally
        {
            try { await run.CloseAsync(); }
            catch (IOException) { }
        }
        Expect(!port.Writes.Any(IsMotion) && port.Writes.Last() == "STOP",
            "A pressed e-stop must refuse ARM without any servo command.");
        Console.WriteLine("PASS: pressed e-stop refuses ARM.");
    }

    private static async Task CheckEstopDuringRunAsync()
    {
        var port = new TestPort(estopAfterChecks: 2);
        var run = new RejectServoRun(new("TEST", 5000), () => port);
        try
        {
            await run.Ready.WaitAsync(TestTimeout);
            run.Schedule("NG");
            await Task.WhenAny(run.Completion, Task.Delay(TestTimeout));
            Expect(run.Completion.IsFaulted && run.Completion.Exception!.GetBaseException() is RejectServoEstopException,
                "An ESTOP reply must fault the run with the e-stop cause.");
            Expect(!RejectServoRun.IsLinkLost(run.Completion.Exception!.GetBaseException()),
                "An e-stop must not be reported as a lost Pi link.");
        }
        finally
        {
            try { await run.CloseAsync(); }
            catch (IOException) { }
        }
        Expect(!port.Writes.Any(IsMotion) && port.Writes.Last() == "STOP",
            "An e-stop during the run must discard the queued reject and send STOP.");
        Console.WriteLine("PASS: e-stop during the run stops the Pi sequence.");
    }

    private static async Task CheckEstopStopsLineAsync()
    {
        var station = new StationViewModel();
        SetField(station, "_location", new Location(Screen.Monitor));
        ((InspectionLine)GetField(station, "_line")!).SetDrive(DriveState.Running);
        var port = new TestPort(estopAfterChecks: 1);
        var run = new RejectServoRun(new("TEST", 0), () => port);
        await run.Ready.WaitAsync(TestTimeout);
        using var pendingDeparture = new CancellationTokenSource();
        SetField(station, "_palletDispatch", pendingDeparture);
        var driving = new Agv1Snapshot { State = "running", Action = "reverse", Marker = 0, ForkAngle = 90, Token = 1 };
        var departureWait = FullPalletDispatch.WaitForDepartureAsync(driving,
            _ => Task.FromResult(driving), () => { }, pendingDeparture.Token);
        SetField(station, "_rejectRun", run);
        var observer = (Task)Invoke(station, "ObserveRejectLinkAsync", run)!;
        await observer.WaitAsync(TestTimeout);
        await ((Task)GetField(station, "_stopWork")!).WaitAsync(TestTimeout);
        Expect(station.EmergencyWarning && station.Stopped && station.LineStatus.StartsWith("비상정지 버튼", StringComparison.Ordinal),
            $"The e-stop button must raise the emergency warning and stop the line. Actual: {station.LineStatus}");
        try
        {
            await departureWait.WaitAsync(TestTimeout);
            throw new InvalidOperationException("A physical e-stop must cancel AGV 2 departure during the three-second wait.");
        }
        catch (OperationCanceledException) when (pendingDeparture.IsCancellationRequested) { }
        Console.WriteLine("PASS: e-stop button raises the emergency stop and cancels pending AGV 2 departure.");
    }

    private static async Task CheckUnconfiguredPiBlocksStartAsync()
    {
        var station = new StationViewModel();
        SetField(station, "_location", new Location(Screen.Monitor));
        SetField(station, "_rejectSettings", new RejectServoSettings("", 0));
        await (Task)Invoke(station, "StartLineWithRejectServoAsync")!;
        Expect(!station.Running && station.LineStatus.Contains("배출 파이 미설정", StringComparison.Ordinal),
            $"The line must not start without the reject Pi. Actual: {station.LineStatus}");
        Console.WriteLine("PASS: line start is blocked without the reject Pi.");
    }

    private static async Task CheckMissingPiBlocksStartAsync()
    {
        var station = new StationViewModel();
        SetField(station, "_location", new Location(Screen.Monitor));
        MarkCam2Ready(station);
        // A missing Wi-Fi service must block the start.
        SetField(station, "_rejectSettings", new RejectServoSettings("127.0.0.1", 0).WithKey("missing-device-test-key"));
        await ((Task)Invoke(station, "StartLineWithRejectServoAsync")!).WaitAsync(TimeSpan.FromSeconds(10));
        Expect(!station.Running && station.LineStatus.StartsWith("배출 파이 연결 실패", StringComparison.Ordinal),
            $"A missing reject Pi must block the start with a connection notice. Actual: {station.LineStatus}");
        Console.WriteLine("PASS: unplugged reject Pi blocks the line start.");
    }

    internal static async Task<RejectServoRun> AttachTestPiAsync(StationViewModel station)
    {
        MarkCam2Ready(station);
        SetField(station, "_location", new Location(Screen.Monitor));
        SetField(station, "_rejectSettings", new RejectServoSettings("TEST", 0));
        var run = new RejectServoRun(new("TEST", 0), () => new TestPort());
        await run.Ready.WaitAsync(TestTimeout);
        SetField(station, "_rejectRun", run);
        _ = (Task)Invoke(station, "ObserveRejectLinkAsync", run)!;
        return run;
    }

    private static void MarkCam2Ready(StationViewModel station)
    {
        typeof(Cam2Session).GetProperty(nameof(Cam2Session.CameraReady))!.SetValue(station.Cam2, true);
        station.Cam2.Height.Connection.Begin();
        SendHeightMessage(station, """{"type":"preview","observed_mono":100,"active_since_mono":90}""");
        station.Cam2.Height.Connection.Check();
    }

    private static void SendHeightMessage(StationViewModel station, string json) =>
        Invoke(station.Cam2.Height, "ReceiveMessage", json, null);

    private static async Task FinishFixtureAsync(StationViewModel station, RejectServoRun run)
    {
        try
        {
            if (ReferenceEquals(GetField(station, "_rejectRun"), run))
                await run.CloseAsync();
            else
                await ((Task)GetField(station, "_rejectStopping")!).WaitAsync(TestTimeout);
        }
        catch (IOException) { }
    }

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static object? GetField(StationViewModel station, string name) =>
        typeof(StationViewModel).GetField(name, Private)!.GetValue(station);
    private static void SetField(StationViewModel station, string name, object value) =>
        typeof(StationViewModel).GetField(name, Private)!.SetValue(station, value);
    private static object? Invoke(object target, string name, params object?[] arguments) =>
        target.GetType().GetMethod(name, Private)!.Invoke(target, arguments);

    private static bool IsMotion(string command) => command is "OK" or "NG";

    internal sealed class TestPort(bool locked = false, string? delayedCommand = null, int delayMs = 0,
        bool estopAtStart = false, int estopAfterChecks = 0) : IRejectServoPort
    {
        private readonly BlockingCollection<string> _replies = new();
        internal readonly ConcurrentQueue<string> Writes = new();
        internal readonly TaskCompletionSource ReceivedCommand = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SecondCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _replyDue;
        private int _checkCount;
        private bool _armed;
        internal volatile bool Estop;

        public void Write(string command)
        {
            Writes.Enqueue(command);
            _replyDue = Environment.TickCount64 + (command == delayedCommand ? delayMs : 0);
            if (command == "CHECK" && ++_checkCount == 2) SecondCheck.TrySetResult();
            if (command is "STOP" or "ARM") _armed = command == "ARM";
            bool estop = Estop || estopAtStart || (estopAfterChecks > 0 && _checkCount >= estopAfterChecks);
            if (estop && command is not ("PING" or "STOP"))
            {
                _replies.Add("ESTOP");
                return;
            }
            _replies.Add(command switch
            {
                "PING" => "PONG CAM2-REJECT",
                "ARM" => "ARMED",
                "CHECK" => _armed ? "PONG ARMED" : "DISARMED",
                "STOP" => "STOPPED",
                "OK" => "ACK OK",
                "NG" => locked ? "LOCKED" : "ACK NG",
                _ => throw new InvalidOperationException($"Unexpected Pi command {command}.")
            });
        }

        public string Read()
        {
            long remaining = _replyDue - Environment.TickCount64;
            if (remaining > 0)
            {
                Thread.Sleep((int)Math.Min(remaining, 10));
                if (Environment.TickCount64 < _replyDue) throw new TimeoutException();
            }
            if (!_replies.TryTake(out var reply, 50)) throw new TimeoutException();
            if (reply == "ACK NG") ReceivedCommand.TrySetResult();
            return reply;
        }

        public void Dispose() => _replies.Dispose();
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
