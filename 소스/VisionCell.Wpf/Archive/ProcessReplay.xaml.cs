using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VisionCell.Wpf.Archive;

public partial class ProcessReplay : UserControl
{
    private static readonly string[] StageNames = ["공급", "외관·높이 검사", "적재"];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2.2) };
    private readonly Button[] _stages;
    private (HistoryRow? Row, string? Supply, string? Inspection, string? Loading) _record;
    private int _stage;

    private bool HasPhotos => _record.Supply is not null || _record.Inspection is not null || _record.Loading is not null;

    public ProcessReplay()
    {
        InitializeComponent();
        _stages = [Supply, Inspection, Loading];
        _timer.Tick += (_, _) =>
        {
            _stage++;
            if (_stage == StageNames.Length - 1) _timer.Stop();
            Display();
        };
        Loaded += (_, _) =>
        {
            if (HasPhotos && _stage < StageNames.Length - 1) _timer.Start();
            Display();
        };
        Unloaded += (_, _) => _timer.Stop();
        Display();
    }

    internal void SetRecord(HistoryRow? row, string? supply = null, string? inspection = null, string? loading = null)
    {
        var next = (row, supply, inspection, loading);
        if (_record == next) return;
        _timer.Stop();
        _record = next;
        _stage = 0;
        if (HasPhotos && IsLoaded) _timer.Start();
        Display();
    }

    private void SelectStage(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out int stage)) return;
        _timer.Stop();
        _stage = stage;
        Display();
    }

    private void TogglePlayback(object sender, RoutedEventArgs e)
    {
        if (!HasPhotos) return;
        if (_timer.IsEnabled) _timer.Stop();
        else
        {
            if (_stage == StageNames.Length - 1) _stage = 0;
            _timer.Start();
        }
        Display();
    }

    private void Restart(object sender, RoutedEventArgs e)
    {
        if (!HasPhotos) return;
        _timer.Stop();
        _stage = 0;
        _timer.Start();
        Display();
    }

    private void Display()
    {
        HistoryRow? row = _record.Row;
        PlayPause.Content = _timer.IsEnabled ? "일시정지" : "재생";
        PlayPause.IsEnabled = RestartButton.IsEnabled = HasPhotos;
        for (int i = 0; i < _stages.Length; i++)
        {
            _stages[i].IsEnabled = row is not null;
            _stages[i].Opacity = row is not null && i == _stage ? 1 : .7;
        }

        StagePhoto.Source = null;
        Caption.Text = StageDetail.Text = "";
        PhotoStatus.Foreground = Brushes.White;
        PhotoStatus.Text = "기록을 선택하세요.";
        if (row is null) return;

        string stage = StageNames[_stage];
        Caption.Text = $"{_stage + 1} / {StageNames.Length}  ·  {stage}";
        StageDetail.Text = _stage switch
        {
            0 => $"검사 시각  {row.DateTimeLabel}",
            1 => $"외관  {row.Appearance}    높이  {row.Height}",
            _ => row.Destination
        };

        string? path = _stage switch { 0 => _record.Supply, 1 => _record.Inspection, _ => _record.Loading };
        if (path is null)
        {
            PhotoStatus.Text = HasPhotos ? $"저장된 {stage} 사진이 없습니다." : "저장된 공정 사진이 없습니다.";
            return;
        }

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.EndInit();
            StagePhoto.Source = image;
            PhotoStatus.Text = "";
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FormatException)
        {
            PhotoStatus.Text = "사진을 읽을 수 없습니다.";
        }
    }
}
