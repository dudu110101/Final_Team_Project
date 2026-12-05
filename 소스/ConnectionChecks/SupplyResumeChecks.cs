using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Teaching.Core;
using VisionCell.Supply;
using VisionCell.Wpf;
using VisionCell.Wpf.Models;

// Exercise the packaged CAM1 teaching route with the firmware simulator and synthetic camera frames.
internal static class SupplyResumeChecks
{
    internal static Task RunAsync(string package, string firmware, bool changeInlet, bool pallet = false)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try { await CheckAsync(package, firmware, changeInlet, pallet); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static async Task CheckAsync(string package, string firmware, bool changeInlet, bool pallet)
    {
        string frame = Path.Combine(Path.GetTempPath(), $"supply-resume-{Guid.NewGuid():N}.jpg");
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.DimGray, null, new Rect(0, 0, 640, 480));
            foreach (var center in new Point[] { new(84, 58), new(558, 56), new(558, 416), new(82, 417) })
                drawing.DrawEllipse(Brushes.OrangeRed, null, center, 18, 18);
            drawing.DrawEllipse(Brushes.White, null, new Point(317, 226), 36, 36);
            drawing.DrawEllipse(Brushes.DimGray, null, new Point(317, 226), 5, 5);
        }
        var bitmap = new RenderTargetBitmap(640, 480, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var jpeg = new JpegBitmapEncoder();
        jpeg.Frames.Add(BitmapFrame.Create(bitmap));
        using (var output = File.Create(frame)) jpeg.Save(output);
        var info = new ProcessStartInfo("python") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        var token = Guid.NewGuid().ToString("N");
        foreach (var arg in new[] { "-B", Path.Combine(package, "소스", "ConnectionChecks", "cam1_relay_fixture.py"),
            Path.Combine(package, "장비", "CAM1", "pi", "relay.py"), firmware, frame }) info.ArgumentList.Add(arg);
        info.Environment["CAM1_CHECK_TOKEN"] = token;
        string inlet = frame + ".inlet";
        info.Environment["TEACHING_SIM_INLET_FILE"] = inlet;
        using var relay = Process.Start(info)!;
        try
        {
            string[] ports = (await relay.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) ?? "").Split(',');
            if (ports.Length != 3 || ports[0] != "LISTEN") throw new Exception("Firmware simulator did not start.");
            var settings = Cam1Settings.Load(Path.Combine(package, "Windows-x64_CAM3_ServerEvents", "calibration", "cam1.settings.json"))
                with { Host = "127.0.0.1", ControlPort = int.Parse(ports[1]), CameraPort = int.Parse(ports[2]) };
            await using var station = await SupplyStation.OpenAsync(settings, Path.Combine(package, "teaching-arm-v1.json"), new SupplyHistory());
            await station.ConnectAsync(token);
            await station.InitializeAsync();
            var motors = (MotorSession)Field("motors")!;
            object? Field(string name) => typeof(SupplyStation).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(station);
            async Task Until(Func<bool> ready, string reason, int seconds = 20)
            {
                long start = Stopwatch.GetTimestamp();
                while (!ready())
                {
                    if (Stopwatch.GetElapsedTime(start).TotalSeconds >= seconds)
                        throw new Exception(reason + " · " + station.Status.Phase + " · " + station.Status.Detail + " · " + Field("playbackMessage"));
                    await Task.Delay(15);
                }
            }
            await Until(() => station.Status.ReadyToSupply, "Gear camera not ready");
            int started = 0;
            station.GearStarted += (_, _) => started++;
            bool buttonPressed = false;
            var resetPorts = new ConcurrentQueue<RejectServoChecks.TestPort>();
            var line = new StationViewModel(() =>
            {
                var port = new RejectServoChecks.TestPort { Estop = Volatile.Read(ref buttonPressed) };
                resetPorts.Enqueue(port);
                return port;
            });
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(StationViewModel).GetField("<PalletDispatch>k__BackingField", hidden)!
                .SetValue(line, new FullPalletDispatch(frame + ".dispatch"));
            var controller = line.Supply;
            controller.GetType().GetField("station", hidden)!.SetValue(controller, station);
            controller.GetType().GetField("sessionOpen", hidden)!.SetValue(controller, true);
            var notify = controller.GetType().GetMethod("OnStatusChanged", hidden)!.CreateDelegate<EventHandler>(controller);
            station.StatusChanged += notify;
            string? loadingIssue = null;
            line.LoadingStartIssue = () => loadingIssue;
            line.StartLoadingAsync = () => Task.CompletedTask;
            line.StopLoadingAsync = () => Task.CompletedTask;
            var pi = await RejectServoChecks.AttachTestPiAsync(line);
            line.SetDriveCommand.Execute(DriveState.Running);
            try { await Until(() => station.Status.Phase == "이동 중" && motors.Snapshot.Mode == MotorMode.Moving, "No transfer move"); }
            catch (Exception error)
            {
                throw new InvalidOperationException($"공급 시작 확인 실패 · {line.LineStatusDetail} · {line.RejectServoStatus} · " +
                    $"CAM1 준비 {station.Status.CanStartMainLine}, CAM2 측면 {line.Cam2.IsHeightObserving}/{line.Cam2.Height.Connection.Status}, " +
                    $"운전 허가 {line.CanOperateEquipment}, 교체 대기 {line.PalletDispatch.AwaitingReplacement}", error);
            }
            string step = (string)Field("playbackMessage")!;
            if (!line.Running) throw new Exception("Main start did not start the line");
            if (pallet)
            {
                await PalletAgvTransportChecks.ExchangeOnRunningLineAsync(line, station);
                if (started != 1) throw new Exception("Restart began a new gear instead of continuing the held route");
                station.StatusChanged -= notify;
                return;
            }
            line.SetDriveCommand.Execute(DriveState.Stopped);
            await ((Task)line.GetType().GetField("_stopWork", hidden)!.GetValue(line)!).WaitAsync(TimeSpan.FromSeconds(5));
            var stopped = motors.Snapshot.PositionUs!;
            if (!station.Status.MainPaused || !motors.Snapshot.CanRecover || !line.Stopped || pi.Completion.IsCompleted) throw new Exception("Lost route on STOP");
            try { station.Resume(); throw new Exception("Local resume bypassed main stop."); } catch (InvalidOperationException) { }
            await Task.Delay(350);
            if (!stopped.SequenceEqual(motors.Snapshot.PositionUs!) || !Equals(step, Field("playbackMessage"))) throw new Exception("Moved while held");
            loadingIssue = "SIM CAM3 unavailable";
            line.SetDriveCommand.Execute(DriveState.Running);
            await Until(() => line.LineStatus.Contains(loadingIssue) &&
                !(bool)line.GetType().GetField("_resumingMainHold", hidden)!.GetValue(line)!, "CAM3 interlock not reported");
            if (!line.Stopped || !station.Status.MainPaused || !stopped.SequenceEqual(motors.Snapshot.PositionUs!))
                throw new Exception("Failed restart must retain the same six outputs.");
            loadingIssue = null;
            line.SetDriveCommand.Execute(DriveState.Running);
            await Until(() => line.Running && !station.Status.MainPaused, "Main button did not resume supply");
            await Until(() => !Equals(step, Field("playbackMessage")) && motors.Snapshot.Mode == MotorMode.Moving, "Interrupted group did not finish");
            if (started != 1 || motors.Snapshot.PositionUs![5] != stopped[5]) throw new Exception("Re-picked or opened the gripper on resume");
            var beltReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            line.StopLoadingAsync = () => beltReply.Task;
            line.SetDriveCommand.Execute(DriveState.Stopped);
            await Until(() => motors.Snapshot.CanRecover && station.Status.MainPaused, "Second hold failed");
            var stale = await station.PrepareMainHoldResumeAsync() ?? throw new Exception("Second hold failed.");
            line.EmergencyStopCommand.Execute(null);
            await Until(() => motors.Snapshot.CanRecover && line.EmergencyWarning, "Emergency stop waited for the pending belt reply");
            beltReply.TrySetResult();
            await ((Task)line.GetType().GetField("_stopWork", hidden)!.GetValue(line)!).WaitAsync(TimeSpan.FromSeconds(5));
            if (stale() || !station.Status.MainPaused || !station.Status.Running || !line.EmergencyWarning)
                throw new Exception("E-stop must halt immediately, invalidate old approvals and retain this supply route.");
            var emergencyPose = motors.Snapshot.PositionUs!;
            if (!station.Status.EmergencyPaused || await station.PrepareMainHoldResumeAsync() is not null)
                throw new Exception("Emergency checkpoint must require its own confirmed reset.");
            line.SetDriveCommand.Execute(DriveState.Running);
            Volatile.Write(ref buttonPressed, true);
            line.AcknowledgeCommand.Execute(null);
            await Until(() => resetPorts.Count == 1 && !(bool)line.GetType().GetField("_checkingEmergencyReset", hidden)!.GetValue(line)!,
                "Pressed contact was not checked");
            if (!line.EmergencyWarning || resetPorts.First().Writes.Contains("ARM"))
                throw new Exception("Physical contact still active: reset must remain blocked with no ARM.");

            Volatile.Write(ref buttonPressed, false);
            line.AcknowledgeCommand.Execute(null);
            await Until(() => !line.EmergencyWarning, "Released contact did not permit reset");
            await Task.Delay(450);
            var livePort = resetPorts.Last();
            if (!line.Stopped || !motors.Snapshot.CanRecover || !emergencyPose.SequenceEqual(motors.Snapshot.PositionUs!) ||
                livePort.Writes.Contains("ARM") || livePort.Writes.Count(c => c == "CHECK") < 2)
                throw new Exception("Acknowledgement must keep all axes halted and monitor the released contact.");
            line.SetDriveCommand.Execute(DriveState.Running);
            await Until(() => line.Running && motors.Snapshot.Mode == MotorMode.Moving, "Main Start did not resume after the emergency");
            if (started != 1 || motors.Snapshot.PositionUs![5] != emergencyPose[5] || livePort.Writes.Count(c => c == "ARM") != 1)
                throw new Exception("Wrong gear or grip after emergency resume.");

            livePort.Estop = true;
            await Until(() => line.EmergencyWarning && station.Status.EmergencyPaused && motors.Snapshot.CanRecover,
                "Physical ESTOP did not stop the ongoing move");
            await ((Task)line.GetType().GetField("_stopWork", hidden)!.GetValue(line)!).WaitAsync(TimeSpan.FromSeconds(5));
            if (changeInlet)
            {
                File.WriteAllText(inlet, "1");
                await Until(() => !station.Status.Running, "Changed inlet must invalidate the emergency checkpoint");
                File.Delete(inlet);
                if (station.Status.EmergencyPaused || await station.PrepareMainHoldResumeAsync() is not null || !line.Stopped)
                    throw new Exception("Stale checkpoint survived an inlet change.");
                station.StatusChanged -= notify;
                Console.WriteLine("PASS: inlet change during e-stop invalidates the route even after the input is restored.");
                return;
            }
            line.AcknowledgeCommand.Execute(null);
            await Until(() => !line.EmergencyWarning, "Second reset failed");
            if (!line.Stopped || !motors.Snapshot.CanRecover) throw new Exception("Reset initiated motion");
            line.SetDriveCommand.Execute(DriveState.Running);
            await Until(() => line.Running && !station.Status.MainPaused, "Physical e-stop resume did not run");
            File.WriteAllText(inlet, "1");
            await Until(() => motors.Cylinder is { Phase: 1 or 2 or 3 }, "Cylinder did not start", 45);
            line.EmergencyStopCommand.Execute(null);
            await Until(() => !station.Status.Running && motors.Snapshot.CanRecover && motors.Cylinder is { Phase: 5 },
                "Active cylinder must stop without finishing the stroke");
            if (station.Status.MainPaused || await station.PrepareMainHoldResumeAsync() is not null || started != 1)
                throw new Exception("An interrupted stroke must not be replayed.");
            station.StatusChanged -= notify;
            Console.WriteLine("PASS: normal pause, UI and physical e-stops, disarmed reset, pressed-contact block, same-gear resume, and immediate stroke abort.");
        }
        finally
        {
            if (!relay.HasExited) relay.Kill(entireProcessTree: true);
            await relay.WaitForExitAsync();
            File.Delete(inlet);
            File.Delete(frame);
        }
    }
}
