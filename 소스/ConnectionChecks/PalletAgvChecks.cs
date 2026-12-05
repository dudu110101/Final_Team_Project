using System.Diagnostics;
using System.IO;
using VisionCell.Wpf;
using VisionCell.Wpf.PalletArm;

internal static class PalletAgvChecks
{
    internal static async Task RunAsync()
    {
        var cells = Enumerable.Repeat(PalletOccupancy.Occupied, 6).ToArray();
        Require(FullPalletDispatch.IsFull(cells) && !FullPalletDispatch.IsFull(cells[..5]), "Six slots required");
        foreach (var other in new[] { PalletOccupancy.Unknown, PalletOccupancy.Empty })
        {
            for (int slot = 0; slot < cells.Length; slot++)
            {
                cells[slot] = other;
                Require(!FullPalletDispatch.IsFull(cells), "Unconfirmed pallet treated as full");
                cells[slot] = PalletOccupancy.Occupied;
            }
        }
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var latch = new FullPalletDispatch(folder);
        try
        {
            latch.MarkFull();
            Require(new FullPalletDispatch(folder).AwaitingReplacement, "Pending exchange lost before vehicle START");
            Require(latch.TryClaim() && !new FullPalletDispatch(folder).TryClaim(), "Duplicate after restart");
            latch.ConfirmEmpty();
            Require(!new FullPalletDispatch(folder).AwaitingReplacement, "Exchange latch not cleared");
            Require(latch.TryClaim(), "Empty replacement must enable the next load");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }

        CheckDockEvidence();
        var elapsed = Stopwatch.StartNew();
        int reads = 0;
        TimeSpan? firstDrive = null;
        await FullPalletDispatch.WaitForDepartureAsync(Snapshot("starting", "none"), _ =>
        {
            var row = ++reads switch
            {
                1 => Snapshot("running", "wait"), 2 => Snapshot("running", "fork"),
                _ => Snapshot("running", "reverse")
            };
            return Task.FromResult(row);
        }, () =>
        {
            Require(reads == 3, "Timer started before AGV 1 reported drive");
            firstDrive = elapsed.Elapsed;
        }, default);
        Require(firstDrive.HasValue && elapsed.Elapsed - firstDrive.Value >= TimeSpan.FromSeconds(3),
            "AGV 2 became eligible too early");
        foreach (var stopped in new[] { Snapshot("paused", "reverse"), Snapshot("fault", "none"),
                     Snapshot("running", "reverse", 8) })
        {
            try
            {
                await FullPalletDispatch.WaitForDepartureAsync(Snapshot("starting", "none"),
                    _ => Task.FromResult(stopped), () => throw new Exception("Invalid start"), default);
                throw new Exception("Stopped or superseded run allowed");
            }
            catch (InvalidOperationException) { }
        }
        using var stop = new CancellationTokenSource();
        try
        {
            await FullPalletDispatch.WaitForDepartureAsync(Snapshot("running", "reverse"),
                _ => throw new Exception("Read after cancellation"), stop.Cancel, stop.Token);
            throw new Exception("Stop during delay allowed dispatch");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Console.WriteLine("PASS: full-pallet latch, motion feedback, three-second delay, stop/fault and run identity.");
        await PalletAgvTransportChecks.RunAsync();
    }

    private static void CheckDockEvidence()
    {
        byte[][] Image(byte value) => Enumerable.Range(0, 6).Select(_ =>
            PalletDockReference.DescribeRim(Enumerable.Repeat(value, 4096).ToArray())).ToArray();
        var absent = Image(40);
        var seated = Image(110);
        var series = new PalletDockCapture();
        var frame = new object();
        Require(!series.Observe("original", frame, absent) && !series.Observe("original", frame, absent) &&
            !series.Observe("original", new(), seated) && !series.Observe("original", new(), seated) &&
            series.Observe("original", new(), seated), "A repeated frame or moving scene was captured");
        Require(!series.Observe("changed", new(), seated), "Capture survived a geometry change");
        var reference = new PalletDockReference("original", absent, seated);
        var gear = Enumerable.Repeat((byte)110, 4096).ToArray();
        for (int y = 5; y < 27; y++)
            for (int x = 5; x < 27; x++)
                Array.Fill(gear, (byte)240, (y * 32 + x) * 4, 4);
        Require(PalletDockReference.DescribeRim(gear).SequenceEqual(seated[0]),
            "A gear at initial Start changed the pallet rim reference");
        var pixels = Enumerable.Repeat((byte)110, 64 * 96 * 4).ToArray();
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(64, 96, 96, 96, System.Windows.Media.PixelFormats.Bgra32,
            null, pixels, 64 * 4);
        var quad = new PalletQuad([0, 1, 1, 0], [0, 0, 1, 1]);
        Require(reference.Matches("original", PalletDockReference.SampleRims(bitmap, quad)),
            "Rectified camera frame did not produce six valid rims");
        Console.WriteLine("PASS: automatic capture uses three distinct stable frames and ignores gear centres.");
        Require(reference.Matches("original", Image(113)), "Seated reference not recognised");
        Require(!reference.Matches("original", absent) && !reference.Matches("original", Image(80)) &&
            !reference.Matches("moved", seated) && !reference.Matches("original", seated[..5]), "Missing or uncertain pallet accepted");
        var misaligned = Image(110);
        misaligned[5] = absent[5];
        Require(!reference.Matches("original", misaligned), "Wrong sixth region accepted");
        Require(!new PalletDockReference("original", seated, Image(116)).Distinguishable, "Ambiguous calibration accepted");
        Agv1Snapshot Dock(string state = "completed", int marker = 4, int fork = 70, int token = 9, string? fault = null) =>
            new() { State = state, Action = "none", Marker = marker, ForkAngle = fork, Token = token, Fault = fault };
        Require(FullPalletDispatch.Docked(Dock(), 9) &&
            new[] { Dock("paused"), Dock(marker: 3), Dock(fork: 110), Dock(token: 8), Dock(fault: "line_lost") }
            .All(s => !FullPalletDispatch.Docked(s, 9)), "Incorrect AGV dock acceptance");
        Console.WriteLine("PASS: CAM3 absent, misaligned, seated, changed geometry and ambiguous references; AGV dock evidence.");
    }

    private static Agv1Snapshot Snapshot(string state, string action, int token = 7) =>
        new() { State = state, Action = action, Marker = 0, ForkAngle = 90, Token = token };

    private static void Require(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}
