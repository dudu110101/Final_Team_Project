using System;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace VisionCell.Wpf.Archive;

public sealed class SavedStatistics : INotifyPropertyChanged, IDisposable
{
    private readonly ReportStatistics reports;

    private readonly string folder;

    private readonly DispatcherTimer timer = new DispatcherTimer
    {
        Interval = TimeSpan.FromSeconds(1.0)
    };

    private SavedTotals? totals;

    private bool disposed;

    public Task Ready { get; private set; } = Task.CompletedTask;

    public long? Total => totals?.Total;

    public long? Good => totals?.Good;

    public long? Bad => totals?.Bad;

    public double? YieldPercent => totals?.YieldPercent;

    public double? RejectPercent => totals?.RejectPercent;

    public double GaugeRejectPercent => totals?.RejectPercent ?? 0.0;

    public bool HasData => totals is { Total: > 0 };

    public string Status { get; private set; } = "저장 이력 확인 중…";

    public string Details { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal SavedStatistics(string root)
    {
        reports = new ReportStatistics(root);
        folder = Path.Combine(root, "Excel");
        Details = folder;
        timer.Tick += OnTick;
        Ready = Refresh();
        timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (Ready.IsCompleted && !disposed)
        {
            Ready = Refresh();
        }
    }

    private async Task Refresh()
    {
        SavedTotals? savedTotals;
        string text;
        string text2;
        try
        {
            savedTotals = await Task.Run((Func<SavedTotals>)reports.Read);
            text = "전체 저장 이력 기준";
            text2 = "제품 이력과 동일한 Excel 파일의 전체 기간을 집계합니다.\n" + folder;
        }
        catch (Exception ex) when (ReportStatistics.IsReadError(ex))
        {
            savedTotals = null;
            text = "저장 파일 확인 필요";
            text2 = ex.Message + "\n" + folder;
        }
        if (!disposed && (!(totals == savedTotals) || !(Status == text) || !(Details == text2)))
        {
            totals = savedTotals;
            Status = text;
            Details = text2;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        timer.Tick -= OnTick;
    }
}
