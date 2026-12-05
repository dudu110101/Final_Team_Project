using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace VisionCell.Wpf.PalletArm;

public partial class LoadingCameraView
{
    private void ConfigureRegions(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _autoArmed || CurrentFrame() is not { } frame) return;
        BitmapSource rectified;
        try { rectified = _quad.Warp(frame, PalletViewWidth, PalletViewHeight); }
        catch (ArgumentException ex) { VerificationStatus.Text = "팔레트 모서리를 먼저 맞추세요. " + ex.Message; return; }
        var note = new TextBlock { Text = "칸을 선택하고 드래그하세요. 수평 영상에서 고른 영역은 원본에 기울어진 사각형으로 저장됩니다.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 600, Margin = new Thickness(0,0,0,8) };
        var slot = new ComboBox { ItemsSource = new[] { "1번 · 아래 오른쪽", "2번 · 아래 왼쪽", "3번 · 가운데 오른쪽",
            "4번 · 가운데 왼쪽", "5번 · 위 오른쪽", "6번 · 위 왼쪽", "집기 위치 (원본 영상)" }, SelectedIndex = 0 };
        var corrected = new CheckBox { Content = "팔레트 수평 영상에서 선택", IsChecked = true, Margin = new Thickness(0,8,0,8) };
        var canvas = new Canvas { ClipToBounds = true, Background = Brushes.Transparent };
        var image = new Image { Stretch = Stretch.Fill };
        var outline = new Polygon { Stroke = Brushes.Yellow, StrokeThickness = 2, IsHitTestVisible = false };
        canvas.Children.Add(image); canvas.Children.Add(outline);
        var save = new Button { Content = "선택 영역 저장", Padding = new Thickness(8,4,8,4), Margin = new Thickness(0,8,0,0) };
        var dialog = new Window { Title = "CAM 3 · 수평 영상에서 인식 영역 지정", Owner = Window.GetWindow(this),
            SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Content = new StackPanel { Margin = new Thickness(12), Children = { note, slot, corrected, canvas, save } } };
        dialog.SetResourceReference(BackgroundProperty,"PageBrush");
        dialog.SetResourceReference(ForegroundProperty,"InkBrush");
        corrected.SetResourceReference(CheckBox.ForegroundProperty,"InkBrush");
        Point? first = null, pressedAt = null;
        bool dragging = false;
        PalletRegion? box = _regions.GetValueOrDefault(1);
        int SelectedRegion() => (slot.SelectedIndex+1)%7;
        bool IsCorrected() => corrected.IsChecked == true && SelectedRegion() != 0;
        void ChangeView()
        {
            first = pressedAt = null; dragging = false; canvas.ReleaseMouseCapture();
            BitmapSource shown = IsCorrected() ? rectified : frame;
            double scale = Math.Min(600d/shown.PixelWidth,440d/shown.PixelHeight);
            canvas.Width = image.Width = shown.PixelWidth*scale;
            canvas.Height = image.Height = shown.PixelHeight*scale;
            image.Source = shown;
            box = _regions.GetValueOrDefault(SelectedRegion());
            Draw();
        }
        void SelectBox(Point a,Point b)
        {
            var rect = new PalletRegion(Math.Min(a.X,b.X),Math.Min(a.Y,b.Y),Math.Abs(a.X-b.X),Math.Abs(a.Y-b.Y));
            box = IsCorrected() ? PalletRegion.FromRectified(rect,_quad) : rect;
        }
        slot.SelectionChanged += (_,_) =>
        {
            corrected.IsEnabled = SelectedRegion()!=0;
            corrected.IsChecked = SelectedRegion()!=0;
            ChangeView();
        };
        corrected.Checked += (_,_) => ChangeView();
        corrected.Unchecked += (_,_) => ChangeView();
        canvas.MouseLeftButtonDown += (_,args) =>
        {
            var position = args.GetPosition(canvas);
            var point = NormalizePoint(canvas,position);
            if(first is Point corner) { SelectBox(corner,point);first=null; }
            else { first=point; pressedAt=position;box=null;canvas.CaptureMouse(); }
            args.Handled=true;Draw();
        };
        canvas.MouseMove += (_,args) =>
        {
            var position=args.GetPosition(canvas);
            if(pressedAt is not Point start || first is not Point corner || args.LeftButton!=MouseButtonState.Pressed ||
                (!dragging && (position-start).Length<4)) return;
            dragging=true;SelectBox(corner,NormalizePoint(canvas,position));Draw();
        };
        canvas.MouseLeftButtonUp += (_,args) =>
        {
            if(pressedAt is null) return;
            if(dragging && first is Point corner) { SelectBox(corner,NormalizePoint(canvas,args.GetPosition(canvas)));first=null; }
            pressedAt=null;dragging=false;canvas.ReleaseMouseCapture();Draw();
        };
        canvas.LostMouseCapture += (_,_) =>
        {
            if(pressedAt is null) return;
            first=pressedAt=null;dragging=false;box=null;Draw();
        };
        save.Click += (_,_) =>
        {
            if(box is not { Valid:true } region) return;
            int number=SelectedRegion();
            try
            {
                var updated=ReadCalibration<Dictionary<int,PalletRegion>>(RegionOverridePath) ?? [];
                updated[number]=region;SaveCalibration(RegionOverridePath,updated);_regions[number]=region;
                note.Text=$"{(number==0 ? "집기 위치" : number+"번 칸")} 저장 완료 · 원본의 기울어진 영역으로 인식합니다.";
                _projectedFrame=null;UpdatePalletProjection(CurrentFrame());
            }
            catch(Exception ex) when(IsPoseFileError(ex)) { note.Text="영역 저장 실패 · "+ex.Message; }
        };
        ChangeView();dialog.ShowDialog();RefreshActions();
        void Draw()
        {
            save.IsEnabled=pressedAt is null && box is { Valid:true };
            outline.Visibility=box is { Width:>0,Height:>0 } ? Visibility.Visible : Visibility.Collapsed;
            if(box is null) return;
            try
            {
                outline.Points=new PointCollection(box.Corners.Select(point=>IsCorrected() ? _quad.Unmap(point) : point)
                    .Select(point=>new Point(point.X*canvas.Width,point.Y*canvas.Height)));
            }
            catch(ArgumentException) { outline.Visibility=Visibility.Collapsed;save.IsEnabled=false; }
        }
    }
}
