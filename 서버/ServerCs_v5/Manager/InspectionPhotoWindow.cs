using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;

namespace ServerManager;

// 검사 기록 한 건의 사진: 왼쪽 외관(상단 카메라), 오른쪽 높이(측면 카메라).
// DB와 사진 폴더를 읽기만 합니다. 사진이 아직 도착하지 않았으면 2초마다 다시 확인합니다.
internal sealed class InspectionPhotoWindow : Window
{
    private sealed record Photo(string Kind, string File);

    // 보여 줄 순서와 이름. 처음에는 판정 표시가 있는 사진을 먼저 보여 줍니다.
    private static readonly (string Kind, string Label)[] TopKinds =
        [("ANNOTATED", "판정 표시"), ("ORIGINAL", "원본"), ("COLOR", "이물질 표시"), ("TEETH", "치형 표시"), ("QR", "QR 표시")];

    private readonly string _dbFile, _imageFolder;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly TextBlock _title = new() { FontSize = 18, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    internal readonly WrapPanel TopChoices = new() { Margin = new Thickness(0, 8, 0, 8) };
    internal readonly Image TopImage = new() { Stretch = Stretch.Uniform };
    internal readonly Image SideImage = new() { Stretch = Stretch.Uniform };
    internal readonly TextBlock TopEmpty = Note(), SideEmpty = Note();
    private InspectionRow _row;
    private List<Photo> _photos = [];
    private string _selected = "";

    internal InspectionPhotoWindow(InspectionRow row, string dbFile, string imageFolder)
    {
        _row = row;
        _dbFile = dbFile;
        _imageFolder = imageFolder;
        Title = "검사 사진";
        Width = 1180; Height = 720; MinWidth = 760; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Malgun Gothic");
        SetResourceReference(BackgroundProperty, "Bg");
        SetResourceReference(ForegroundProperty, "Text");

        var layout = new DockPanel { Margin = new Thickness(16) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(_title);
        header.Children.Add(_summary);
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        var pages = new Grid();
        pages.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
        pages.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        pages.ColumnDefinitions.Add(new ColumnDefinition());
        var top = Card("외관 검사 사진 (상단 카메라)", TopChoices, TopImage, TopEmpty);
        var side = Card("높이 검사 사진 (측면 카메라)", null, SideImage, SideEmpty);
        Grid.SetColumn(side, 2);
        pages.Children.Add(top);
        pages.Children.Add(side);
        layout.Children.Add(pages);
        Content = layout;

        _timer.Tick += (_, _) => Reload();
        Closed += (_, _) => _timer.Stop();
        Show(row);
        _timer.Start();
    }

    internal string ShownKey => _row.Key;

    // 다른 기록을 고르면 같은 창의 내용을 바꿉니다.
    internal void Show(InspectionRow row)
    {
        if (row.Key != _row.Key) _selected = "";
        _row = row;
        _photos = [];
        TopImage.Source = SideImage.Source = null;
        Reload(rebuild: true);
    }

    // 표가 새로 읽힌 같은 기록을 반영합니다(늦게 도착한 판정·사진).
    internal void Update(InspectionRow row)
    {
        if (row.Key != _row.Key || row.Signature == _row.Signature) return;
        _row = row;
        Reload(rebuild: true);
    }

    private void Reload() => Reload(rebuild: false);

    private void Reload(bool rebuild)
    {
        _title.Text = $"{_row.DisplayId}   ·   {_row.Time}   ·   종합 판정 {_row.Result}";
        _title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        _summary.Text = $"QR {_row.Qr}   ·   외관 {_row.Appearance}   ·   높이 {_row.Height}\n{_row.Measurements}" +
            (_row.Reason is "—" or "" ? "" : "\n사유: " + _row.Reason);

        List<Photo> photos;
        try { photos = _row.DeviceId.Length == 0 ? [] : ReadPhotos(); }
        catch (SqliteException ex)
        {
            TopEmpty.Text = SideEmpty.Text = "사진 목록을 읽지 못했습니다. " + ex.Message;
            TopEmpty.Visibility = SideEmpty.Visibility = Visibility.Visible;
            return;
        }
        if (!rebuild && photos.SequenceEqual(_photos)) return;
        _photos = photos;

        var upper = TopKinds.Select(kind => (kind.Kind, kind.Label, Photo: _photos.FirstOrDefault(p => p.Kind == kind.Kind)))
            .Where(item => item.Photo is not null).ToList();
        if (upper.All(item => item.Kind != _selected)) _selected = upper.Count > 0 ? upper[0].Kind : "";
        TopChoices.Children.Clear();
        foreach (var item in upper)
        {
            var button = new Button { Content = item.Label, Tag = item.Kind, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(12, 5, 12, 5) };
            button.Style = (Style)Application.Current.FindResource(item.Kind == _selected ? (object)"BtnBlue" : typeof(Button));
            button.Click += (_, _) => { _selected = item.Kind; Reload(rebuild: true); };
            TopChoices.Children.Add(button);
        }
        Put(TopImage, TopEmpty, _photos.FirstOrDefault(p => p.Kind == _selected), _row.DeviceId.Length == 0
            ? "이 기록에는 검사 사진이 없습니다."
            : "아직 외관 사진이 도착하지 않았습니다.\n작업자 PC가 보내면 자동으로 표시됩니다.");
        Put(SideImage, SideEmpty, _photos.FirstOrDefault(p => p.Kind == "SIDE"), _row.DeviceId.Length == 0
            ? "이 기록에는 검사 사진이 없습니다."
            : _row.SideEventId.Length == 0
                ? _row.State == "PENDING" ? "높이 검사 결과를 기다리는 중입니다." : "이 기어에는 연결된 높이 측정이 없습니다."
                : "아직 높이 사진이 도착하지 않았습니다.\n작업자 PC가 보내면 자동으로 표시됩니다.");
    }

    private List<Photo> ReadPhotos()
    {
        var text = new SqliteConnectionStringBuilder { DataSource = _dbFile, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 1, Pooling = false }.ToString();
        using var con = new SqliteConnection(text);
        con.Open();
        using var command = con.CreateCommand();
        command.CommandText = @"SELECT kind,file_path FROM cam2_images WHERE device_id=$d AND (product_id=$p OR side_event_id=$s)
            ORDER BY uploaded_at, image_id";
        command.Parameters.AddWithValue("$d", _row.DeviceId);
        command.Parameters.AddWithValue("$p", _row.ProductId);
        command.Parameters.AddWithValue("$s", _row.SideEventId);
        using var reader = command.ExecuteReader();
        var list = new List<Photo>();
        while (reader.Read()) list.Add(new Photo(reader.GetString(0), reader.GetString(1)));
        return list;
    }

    private void Put(Image target, TextBlock empty, Photo? photo, string missing)
    {
        target.Source = null;
        if (photo is not null)
        {
            string root = Path.GetFullPath(_imageFolder) + Path.DirectorySeparatorChar;
            string path = Path.GetFullPath(Path.Combine(_imageFolder, photo.File));
            try
            {
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new IOException("사진 경로를 확인하세요.");
                var bitmap = new BitmapImage();
                using (var stream = File.OpenRead(path))
                {
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;      // 파일을 잠그지 않습니다.
                    bitmap.StreamSource = stream;
                    bitmap.EndInit();
                }
                bitmap.Freeze();
                target.Source = bitmap;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                missing = "사진 파일을 열 수 없습니다.\n" + path;
            }
        }
        empty.Text = missing;
        empty.Visibility = target.Source is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private static TextBlock Note() => new()
    {
        TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20)
    };

    private static Border Card(string heading, Panel? choices, Image image, TextBlock empty)
    {
        var body = new DockPanel();
        var title = new TextBlock { Text = heading, FontSize = 15, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        DockPanel.SetDock(title, Dock.Top);
        body.Children.Add(title);
        if (choices is not null)
        {
            DockPanel.SetDock(choices, Dock.Top);
            body.Children.Add(choices);
        }
        empty.SetResourceReference(TextBlock.ForegroundProperty, "Sub");
        var picture = new Grid();
        picture.Children.Add(image);
        picture.Children.Add(empty);
        body.Children.Add(picture);
        var card = new Border { Child = body, Padding = new Thickness(14), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BackgroundProperty, "Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        return card;
    }
}
