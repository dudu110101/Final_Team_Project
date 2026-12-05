using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VisionCell.Wpf.Archive;

public partial class ProductHistoryView : UserControl
{
    private readonly string _root;
    private readonly ReportHistory _reports;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime _day;
    private IReadOnlyList<ReportFile>? _lastFiles;
    private string? _selectedKey;
    private (long Db, long Wal, long Size)? _lastDatabase;
    private bool _updatingRecords;
    private bool _showQrPhoto;
    private bool _reading;
    private int _queryVersion;

    internal ProductHistoryView(string root)
    {
        _root = root;
        _reports = new ReportHistory(root);
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _lastFiles = null;
            _ = Refresh();
            _timer.Start();
        };
        Unloaded += (_, _) =>
        {
            _timer.Stop();
            _queryVersion++;
        };
        _timer.Tick += (_, _) => { RefreshPictures(Records.SelectedItem as HistoryRow); _ = Refresh(); };
    }

    public event Action? BackRequested;
    private void GoBack(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private async Task Refresh()
    {
        if (!IsLoaded) return;
        var today = DateTime.Today;
        if (_day != today)
        {
            _day = today;
            _queryVersion++;
            _lastFiles = null;
            Records.ItemsSource = null;
            UpdateSelection(null);
            Status.Text = $"오늘 {today:yyyy-MM-dd} · 조회 중…";
        }
        if (_reading) return;
        _reading = true;
        int version = _queryVersion;
        var previous = _lastFiles;
        try
        {
            var (result, stamp) = await Task.Run(() =>
            {
                var files = _reports.Snapshot(today, today);
                var stamp = _reports.DatabaseStamp();
                var records = previous is not null && previous.SequenceEqual(files) && stamp == _lastDatabase
                    ? null : _reports.Search(today, today, "");
                return (records, stamp);
            });
            if (!IsLoaded || version != _queryVersion || result is null) return;
            _lastFiles = result.Errors.Count == 0 ? result.Files : null;
            _lastDatabase = stamp;
            var rows = result.Rows;
            HistoryRow? selected = rows.FirstOrDefault(row => row.Key == _selectedKey) ?? rows.FirstOrDefault();
            _updatingRecords = true;
            try
            {
                Records.ItemsSource = rows;
                Records.SelectedItem = selected;
            }
            finally { _updatingRecords = false; }
            UpdateSelection(selected);
            if (selected is not null) Records.ScrollIntoView(selected);
            Status.Text = $"오늘 {today:yyyy-MM-dd} · 검사 {rows.Count:N0}건" +
                (result.Errors.Count > 0 ? " · 일부 파일을 읽을 수 없습니다." : "");
            Status.ToolTip = result.Errors.Count == 0 ? null : string.Join(Environment.NewLine, result.Errors);
        }
        catch (Exception ex) when (ReportStatistics.IsReadError(ex))
        {
            if (!IsLoaded || version != _queryVersion) return;
            Records.ItemsSource = null;
            UpdateSelection(null);
            Status.Text = "저장 파일 확인 필요";
            Status.ToolTip = ex.Message;
        }
        finally
        {
            _reading = false;
            if (IsLoaded && version != _queryVersion) _ = Refresh();
        }
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingRecords) UpdateSelection(Records.SelectedItem as HistoryRow);
    }

    private void UpdateSelection(HistoryRow? row)
    {
        if (_selectedKey != row?.Key)
        {
            _showQrPhoto = false;
            TopPhoto.Source = null;
            SidePhoto.Source = null;
        }
        _selectedKey = row?.Key;
        DetailTitle.Text = row is null ? "선택 제품 상세" : $"{row.DisplayProductId} · {row.DateTimeLabel}";
        Details.Text = row is null ? "기록을 선택하세요." :
            $"제품 ID    {row.DisplayProductId}\nQR 판독    {row.QrReadingLabel}\n검사 시각    {row.DateTimeLabel}\n" +
            $"외관 판정    {row.Appearance}\n높이    {row.MeasuredHeight}    ·    {row.HeightVerdict}\n" +
            $"구멍 직경    {row.HoleDiameter}\n종합 판정    {row.Verdict}\n불량 사유    {row.DefectReason}";
        RefreshPictures(row);
    }

    private void RefreshPictures(HistoryRow? row)
    {
        var frames = row == null ? null : ArchiveService.ReadTopFrames(_root, row.Day, row.Key, row.Product);
        string? qrPath = row == null ? null : ArchiveService.QrPicturePath(_root, row.Day, row.Key);
        string? qrStatus = frames?.QrStatus ?? row?.Cam2?.QrStatus;
        bool separate = frames?.DifferentFrames == true && qrStatus != "NO_QR" && File.Exists(qrPath);
        if (_showQrPhoto && !separate)
        {
            _showQrPhoto = false;
            TopPhoto.Source = null;
        }
        bool combined = frames?.SameFrame == true && qrStatus != "NO_QR";
        SwitchTopPhoto.Visibility = separate ? Visibility.Visible : Visibility.Collapsed;
        SwitchTopPhoto.Content = _showQrPhoto ? "외관 사진 보기" : "QR 사진 보기";
        TopCaption.Text = _showQrPhoto ? "상단 · QR 판독 사진" : combined ? "상단 · 외관·QR 동일 프레임" : "상단 · 외관 검사 사진";
        QrPhotoStatus.Text = row == null ? "" : qrStatus == "NO_QR" ? "QR 미검출" :
            separate ? $"외관 프레임 {frames!.AppearanceFrame} · QR 프레임 {frames.QrFrame}" :
            combined ? $"외관·QR 프레임 {frames!.AppearanceFrame}" :
            qrStatus == "UNREADABLE" ? "QR 판독 실패 · QR 사진 확인 불가" :
            qrStatus == null ? "QR 판독 기록 없음" : "QR 판독 사진 확인 불가";
        QrPhotoStatus.Visibility = QrPhotoStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        string? appearance = row == null ? null : ArchiveService.PicturePath(_root, row.Day, row.Key, false);
        string? side = row == null ? null : ArchiveService.PicturePath(_root, row.Day, row.Key, true);
        ReadPicture(TopPhoto, TopMessage, _showQrPhoto ? qrPath : appearance,
            _showQrPhoto ? "저장된 QR 사진 확인 불가" : "저장된 외관 사진 확인 불가");
        ReadPicture(SidePhoto, SideMessage, side, "저장된 측면 사진 확인 불가");
    }

    private void SwitchTopPhotoClick(object sender, RoutedEventArgs e)
    {
        if (SwitchTopPhoto.Visibility != Visibility.Visible) return;
        _showQrPhoto = !_showQrPhoto;
        TopPhoto.Source = null;
        RefreshPictures(Records.SelectedItem as HistoryRow);
    }

    private static void ReadPicture(Image image, TextBlock message, string? path, string missing)
    {
        if (image.Source is not null) return;
        message.Text = path == null ? "기록을 선택하세요." : missing;
        if (path == null || !File.Exists(path)) return;
        try
        {
            using var stream = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 900;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            image.Source = bitmap;
            message.Text = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            message.Text = "사진을 읽을 수 없습니다.";
        }
    }
}
