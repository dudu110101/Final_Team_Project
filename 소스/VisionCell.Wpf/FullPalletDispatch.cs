using System.Diagnostics;
using VisionCell.Wpf.PalletArm;

namespace VisionCell.Wpf;

internal sealed class FullPalletDispatch(string folder)
{
    // Keep the claim across restarts and lost START replies until CAM3 sees an empty pallet.
    private readonly string _claim = Path.Combine(folder, "full-pallet.claim");

    internal static bool IsFull(PalletOccupancy[] cells) =>
        cells.Length == 6 && cells.All(state => state == PalletOccupancy.Occupied);

    private readonly string _full = Path.Combine(folder, "exchange-pending");
    internal bool AwaitingReplacement => File.Exists(_full) || File.Exists(_claim);

    internal void MarkFull()
    {
        Directory.CreateDirectory(folder);
        using var marker = new FileStream(_full, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        marker.Flush(true);
    }

    internal static bool Docked(Agv1Snapshot state, int run) =>
        state.Token == run && state.State == "completed" && state.Action == "none" &&
        state.Marker == 4 && state.ForkAngle == 70 && state.Fault is null;

    internal bool TryClaim()
    {
        Directory.CreateDirectory(folder);
        FileStream file;
        try { file = new FileStream(_claim, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (IOException) when (File.Exists(_claim)) { return false; }
        using (file)
        {
            file.WriteByte(1);
            file.Flush(flushToDisk: true);
        }
        return true;
    }

    internal void ConfirmEmpty()
    {
        try { File.Delete(_claim); File.Delete(_full); }
        catch (DirectoryNotFoundException) { }
    }

    internal static async Task WaitForDepartureAsync(Agv1Snapshot accepted,
        Func<CancellationToken, Task<Agv1Snapshot>> read, Action moving, CancellationToken token)
    {
        var feedbackWait = Stopwatch.StartNew();
        var snapshot = accepted;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            RequireSameRun(snapshot, accepted.Token);
            if (snapshot.State == "running" && snapshot.Action is "reverse" or "turn_left" or "turn_right" or "follow")
                break;
            if (feedbackWait.Elapsed >= TimeSpan.FromSeconds(20))
                throw new InvalidOperationException("AGV 1의 첫 주행 동작이 확인되지 않았습니다.");
            await Task.Delay(250, token);
            snapshot = await read(token);
        }
        var sinceMotion = Stopwatch.StartNew();
        moving();
        var interval = TimeSpan.FromSeconds(3);
        while (sinceMotion.Elapsed < interval)
        {
            var remaining = interval - sinceMotion.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            await Task.Delay(remaining < TimeSpan.FromMilliseconds(250) ? remaining : TimeSpan.FromMilliseconds(250), token);
            token.ThrowIfCancellationRequested();
            if (sinceMotion.Elapsed < interval) RequireSameRun(await read(token), accepted.Token);
        }
    }

    internal static void RequireSameRun(Agv1Snapshot snapshot, int expectedToken)
    {
        if (snapshot.Token != expectedToken || !snapshot.Active || snapshot.Fault is not null)
            throw new InvalidOperationException("AGV 1의 운행이 중단되었거나 운행 번호가 바뀌었습니다.");
    }
}
