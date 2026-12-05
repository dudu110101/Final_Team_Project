namespace VisionCell.Wpf.PalletArm;

internal static class PickupSensorVerifier
{
    internal static async Task<bool> ReadStableAsync(Func<CancellationToken, Task<bool>> read,
        CancellationToken cancellation, TimeSpan? interval = null, TimeSpan? timeout = null)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        bounded.CancelAfter(timeout ?? TimeSpan.FromSeconds(6));

        bool? previous = null;
        int consecutive = 0;
        try
        {
            while (true)
            {
                bool detected = await read(bounded.Token);
                bounded.Token.ThrowIfCancellationRequested();
                consecutive = previous == detected ? consecutive + 1 : 1;
                if (consecutive == 3) return detected;
                previous = detected;
                await Task.Delay(interval ?? TimeSpan.FromMilliseconds(150), bounded.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && bounded.IsCancellationRequested)
        {
            throw new InvalidOperationException("D22 센서 상태가 안정되지 않아 자동 적재를 중단했습니다.");
        }
    }
}
