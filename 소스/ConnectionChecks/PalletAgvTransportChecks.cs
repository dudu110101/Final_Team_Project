using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Windows.Threading;
using VisionCell.Wpf;

internal static class PalletAgvTransportChecks
{
    internal static Task RunAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try { await CheckAsync(); done.SetResult(); }
                catch (Exception e) { done.SetException(e); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    private static async Task CheckAsync()
    {
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var station = new StationViewModel();
        using var session = new CancellationTokenSource();
        var cars = new Vehicles();
        using var first = new Agv1EspClient(new Uri("http://first.invalid"), cars);
        using var second = new Agv2BridgeClient(new Uri("http://second.invalid"), "test", "AGV2", cars);
        void Inject(string name, object? value) =>
            typeof(StationViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(station, value);
        void Ready()
        {
            cars.FirstState = "idle";
            Inject("_agv1MotionPossible", false);
            Inject("_agv1Snapshot", cars.First());
            Inject("_agv1Online", true);
        }
        Inject("_location", new Location(Screen.Agvs));
        Inject("_deviceSession", session);
        Inject("_agv1Link", first);
        Inject("_agv2Link", second);
        Inject("_agv1EventRecorder", new Agv1EventRecorder(_ => true));
        Inject("<PalletDispatch>k__BackingField", new FullPalletDispatch(folder));
        station.Fleet[0].EnableAgv1Live(true);
        station.Fleet[1].ResetLive();
        try
        {
            Ready();
            cars.DuringPreparation = true;
            var log = new List<string>();
            var dispatch = station.DispatchFullPalletAsync(log.Add, default);
            await station.DispatchFullPalletAsync(log.Add, default);
            await Task.Delay(400);
            Require(cars.FirstStarts == 1 && cars.SecondStarts == 0, "Preparation triggered AGV 2");
            cars.DuringPreparation = false;
            await dispatch;
            Require(cars.SecondStarts == 1 && cars.DriveSeen.HasValue &&
                cars.SecondDeparture - cars.DriveSeen.Value >= TimeSpan.FromSeconds(3), string.Join(" | ", log));
            Console.WriteLine($"PASS: CAM3 dispatch to both mock HTTP vehicles, AGV 2 START {(cars.SecondDeparture - cars.DriveSeen!.Value).TotalSeconds:F3}s after AGV 1 motion.");

            Ready();
            await station.DispatchFullPalletAsync(log.Add, default);
            Require(cars.FirstStarts == 1 && cars.SecondStarts == 1, "Duplicate full pallet re-sent START");
            station.PalletDispatch.ConfirmEmpty();
            using var cancel = new CancellationTokenSource();
            await station.DispatchFullPalletAsync(s => { if (s.Contains("3초")) cancel.Cancel(); }, cancel.Token);
            Require(cars.FirstStarts == 2 && cars.SecondStarts == 1, "Cancelled dispatch moved AGV 2");
            Ready();
            station.PalletDispatch.ConfirmEmpty();
            cars.SecondState = "fault";
            await station.DispatchFullPalletAsync(log.Add, default);
            Require(cars.FirstStarts == 3 && cars.SecondStarts == 1, "Faulted AGV 2 accepted automatic START");
            Console.WriteLine("PASS: duplicate/concurrent full signal, next pallet, cancellation and AGV 2 fault.");
            Ready();
            station.PalletDispatch.ConfirmEmpty();
            Inject("_agv2Link", null);
            bool docked = false;
            int awayReads = 0;
            var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var trip = station.DispatchFullPalletAsync(log.Add, default, async (read, run, t) =>
            {
                Require(FullPalletDispatch.Docked(await read(t), run), "Return from another mission");
                docked = true;
            }, () =>
            {
                Require(cars.FirstState == "running" && cars.RunningMarker is 1 or 2, "Captured the dock at the wrong marker");
                if (++awayReads == 3) sampled.SetResult();
            });
            await Task.Delay(3350);
            Require(awayReads == 0, "Departure captured as an absent pallet");
            cars.RunningMarker = 1;
            await sampled.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Require(!docked && !trip.IsCompleted, "Line resumed before the AGV returned");
            cars.FirstState = "completed";
            await trip.WaitAsync(TimeSpan.FromSeconds(3));
            Require(docked && cars.FirstStarts == 4 && cars.SecondStarts == 1, "Dock confirmation failed without AGV 2");
            Console.WriteLine("PASS: same-run dock after departure, AGV 2 disconnected, no early return.");

            // Start the standalone CAM3 scenarios with the previous transport-only fixture cleared.
            station.PalletDispatch.ConfirmEmpty();
            int replacements = 0, starts = 0, beltStops = 0;
            station.StartLoadingAsync = () => { starts++; return Task.CompletedTask; };
            station.StopLoadingAsync = () => { beltStops++; return Task.CompletedTask; };
            for (int tripNumber = 1; tripNumber <= 3; tripNumber++)
            {
                Ready();
                int retreats = 0, seated = 0;
                bool cancelOnReturn = tripNumber == 3;
                try
                {
                    await station.ExchangePalletAsync(default, _ =>
                    {
                        Require(station.Stopped && beltStops == tripNumber, "Arm checked before loading stopped");
                        retreats++;
                        return Task.CompletedTask;
                    }, _ =>
                    {
                        Require(FullPalletDispatch.Docked(cars.First(), 7 + cars.FirstStarts) &&
                            station.PalletDispatch.AwaitingReplacement, "CAM3 checked without a pending docked exchange");
                        seated++;
                        if (cancelOnReturn) station.CancelPalletExchange();
                        return Task.CompletedTask;
                    }, () =>
                    {
                        Require(retreats == 2 && seated == 1, "Replacement accepted without CAM3 and both retreat checks");
                        replacements++;
                        station.PalletDispatch.ConfirmEmpty();
                    }, message =>
                    {
                        if (message.Contains("마지막 마커 정차 대기")) cars.FirstState = "completed";
                    });
                    Require(!cancelOnReturn, "Operator stop was ignored during CAM3 verification");
                }
                catch (OperationCanceledException) when (cancelOnReturn) { }
                Require(seated == 1 && replacements == Math.Min(tripNumber, 2) && starts == 0 &&
                    station.Stopped && !station.PalletExchangeActive &&
                    station.PalletDispatch.AwaitingReplacement == cancelOnReturn &&
                    cars.FirstStarts == 4 + tripNumber, "Standalone confirmation, cancellation or next cycle failed");
            }
            Console.WriteLine("PASS: two standalone CAM3 returns automatically clear the latch without starting motion; cancellation retains recovery.");
        }
        finally
        {
            Inject("_agv1Link", null);
            Inject("_agv2Link", null);
            await station.DisposeAsync();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    internal static async Task ExchangeOnRunningLineAsync(StationViewModel line, VisionCell.Supply.SupplyStation supply)
    {
        using var cars = new Vehicles();
        using var agv = new Agv1EspClient(new Uri("http://first.invalid"), cars);
        using var session = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        void Set(string name, object value) =>
            typeof(StationViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(line, value);
        Set("_deviceSession", session);
        Set("_agv1Link", agv);
        Set("_agv1Snapshot", cars.First());
        Set("_agv1Online", true);
        Set("_agv1EventRecorder", new Agv1EventRecorder(_ => true));
        Set("<PalletDispatch>k__BackingField", new FullPalletDispatch(folder));
        line.Fleet[0].EnableAgv1Live(true);
        int stops = 0, resumes = 0, camChecks = 0;
        bool replaced = false;
        line.StopLoadingAsync = () => { stops++; return Task.CompletedTask; };
        line.StartLoadingAsync = async () =>
        {
            Require(line.PalletResumeAuthorized && line.CheckPalletBeforeRestart is not null, "Unverified loading start");
            await line.CheckPalletBeforeRestart!(session.Token);
            resumes++;
        };
        try
        {
            var log = new List<string>();
            await line.ExchangePalletAsync(session.Token, _ =>
            {
                Require(stops == 1 && supply.Status is { MainPaused: true, OperatorPaused: true, Motor: "Halted" },
                    "AGV dispatch before confirmed supply and loading stop");
                return Task.CompletedTask;
            }, _ =>
            {
                Require(cars.FirstState == "completed" && line.Stopped, "Camera checked before dock or after release");
                camChecks++;
                return Task.CompletedTask;
            }, () => { line.PalletDispatch.ConfirmEmpty(); replaced = true; }, message =>
            {
                log.Add(message);
                if (message.Contains("마지막 마커 정차 대기"))
                {
                    line.SetDriveCommand.Execute(VisionCell.Wpf.Models.DriveState.Running);
                    Require(resumes == 0 && line.Stopped, "Manual Start bypassed an active exchange");
                    cars.FirstState = "completed";
                }
            });
            Require(replaced && resumes == 1 && camChecks >= 1 && cars.FirstStarts == 1 &&
                line.Running && !supply.Status.MainPaused && !line.PalletDispatch.AwaitingReplacement, string.Join(" | ", log));
            Console.WriteLine("PASS: running supply firmware held, belt stop acknowledged, AGV 1 round trip, same route resumed once.");
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    private sealed class Vehicles : HttpMessageHandler
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        internal int FirstStarts, SecondStarts, RunningMarker;
        internal string FirstState = "idle", SecondState = "idle";
        internal bool DuringPreparation;
        internal TimeSpan? DriveSeen;
        internal TimeSpan SecondDeparture;
        internal Agv1Snapshot First() => new() { State = FirstState, Token = 7 + FirstStarts, Marker = FirstState == "completed" ? 4 : RunningMarker,
            Action = FirstState == "running" ? (DuringPreparation ? "fork" : "reverse") : "none", ForkAngle = FirstState == "completed" ? 70 : 90 };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            object result;
            if (uri.Host == "first.invalid")
            {
                if (request.Method == HttpMethod.Post)
                {
                    Require(uri.PathAndQuery == "/start?t=" + (7 + FirstStarts), "Unexpected AGV 1 command");
                    FirstStarts++;
                    FirstState = "running";
                }
                else Require(uri.AbsolutePath == "/status", "Unexpected AGV 1 query");
                var status = First();
                if (status.Action == "reverse") DriveSeen ??= _clock.Elapsed;
                result = status;
            }
            else if (request.Method == HttpMethod.Post)
            {
                Require(uri.AbsolutePath == "/start", "Unexpected AGV 2 command");
                SecondStarts++;
                SecondDeparture = _clock.Elapsed;
                result = new { accepted = true };
            }
            else
            {
                Require(uri.AbsolutePath == "/status", "Unexpected AGV 2 query");
                result = new { journal_id = "test", cursor = 0, state = SecondState,
                    action = "wait", position = "equipment", events = Array.Empty<object>() };
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
