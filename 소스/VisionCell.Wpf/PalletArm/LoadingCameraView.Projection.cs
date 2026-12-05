using System.Globalization;
using Path = System.IO.Path;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace VisionCell.Wpf.PalletArm;

public partial class LoadingCameraView
{
    private const int PalletViewWidth = 360;
    private const int PalletViewHeight = 540;
    private static readonly string QuadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "pallet-view-corners.json");
    private static readonly Brush LabelBackground = new SolidColorBrush(Color.FromArgb(190, 12, 25, 35));
    private PalletQuad _quad = ReadCalibration<PalletQuad>(QuadPath) is { Valid: true } saved ? saved : PalletQuad.CurrentView;
    private BitmapSource? _projectedFrame;

    private void ProjectionModeChanged(object sender, RoutedEventArgs e)
    {
        if (CameraFeed is null || PalletViewNotice is null) return;
        _projectedFrame = null;
        UpdatePalletProjection(CurrentFrame());
    }

    private void UpdatePalletProjection(BitmapSource? frame)
    {
        bool corrected = PalletViewMode.IsChecked == true;
        CameraFeed.Visibility = corrected ? Visibility.Hidden : Visibility.Visible;
        PalletViewImage.Visibility = corrected ? Visibility.Visible : Visibility.Collapsed;
        PalletViewNotice.Visibility = corrected && frame is null ? Visibility.Visible : Visibility.Collapsed;
        PalletViewNotice.Text = "CAM 3 영상 수신 대기";
        if (!corrected || frame is null)
        {
            PalletViewImage.Source = null;
            _projectedFrame = null;
            return;
        }
        if (ReferenceEquals(frame, _projectedFrame)) return;

        try
        {
            var correctedFrame = _quad.Warp(frame, PalletViewWidth, PalletViewHeight);
            var drawing = new DrawingVisual();
            using (DrawingContext canvas = drawing.RenderOpen())
            {
                canvas.DrawImage(correctedFrame, new Rect(0, 0, PalletViewWidth, PalletViewHeight));
                for (int row = 0; row < 3; row++)
                    for (int column = 0; column < 2; column++)
                        DrawVideoLabel(canvas, $"{6 - row * 2 - column}번", new Point(column * 180 + 10, row * 180 + 10));
            }
            PalletViewImage.Source = RenderVideoDrawing(drawing, PalletViewWidth, PalletViewHeight);
            _projectedFrame = frame;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            PalletViewImage.Source = null;
            PalletViewNotice.Visibility = Visibility.Visible;
            PalletViewNotice.Text = "수평 보기 설정을 확인하세요. 팔레트 모서리를 다시 지정할 수 있습니다.";
        }
    }

    private void ConfigurePalletQuad(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _autoArmed || CurrentFrame() is not { } frame) return;
        const string guidance = "팔레트 바깥 모서리를 왼쪽 위 → 오른쪽 위 → 오른쪽 아래 → 왼쪽 아래 순서로 클릭하세요.\n카메라를 옮겼으면 검사 영역도 다시 지정하세요.";
        var canvas = CalibrationCanvas(frame, 800, 520);
        var outline = new Polygon { Stroke = Brushes.Yellow, StrokeThickness = 2, IsHitTestVisible = false };
        canvas.Children.Add(outline);
        var instruction = new TextBlock { Text = guidance, TextWrapping = TextWrapping.Wrap, MaxWidth = canvas.Width, Margin = new Thickness(0, 0, 0, 8) };
        var save = new Button { Content = "네 모서리 저장", IsEnabled = false };
        var reset = new Button { Content = "다시 지정", Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0), Children = { save, reset } };
        var dialog = new Window
        {
            Title = "팔레트 수평 보기 · 네 모서리 지정", Owner = Window.GetWindow(this),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            Content = new StackPanel { Margin = new Thickness(12), Children = { instruction, canvas, buttons } }
        };
        dialog.SetResourceReference(BackgroundProperty, "PageBrush");
        dialog.SetResourceReference(ForegroundProperty, "InkBrush");

        var points = new List<Point>(4);
        PalletQuad? selected = null;
        reset.Click += (_, _) =>
        {
            points.Clear();
            Draw();
            instruction.Text = guidance;
        };
        canvas.MouseLeftButtonDown += (_, args) =>
        {
            if (points.Count == 4) points.Clear();
            points.Add(NormalizePoint(canvas, args.GetPosition(canvas)));
            Draw();
            instruction.Text = points.Count < 4 ? $"{points.Count}/4개 선택 · 다음 모서리를 클릭하세요." :
                save.IsEnabled ? "선택한 테두리를 확인한 뒤 저장하세요." : "모서리 순서가 잘못됐거나 겹칩니다. 다시 지정하세요.";
        };
        save.Click += (_, _) =>
        {
            if (selected is not { Valid: true } quad) return;
            try
            {
                quad.Transform();
                SaveCalibration(QuadPath, quad);
                _quad = quad;
                PalletViewMode.IsChecked = true;
                _projectedFrame = null;
                UpdatePalletProjection(CurrentFrame());
                dialog.Close();
            }
            catch (Exception ex) when (IsPoseFileError(ex) || ex is ArgumentException)
            { instruction.Text = "설정 저장 실패 · " + ex.Message; }
        };
        dialog.ShowDialog();

        void Draw()
        {
            outline.Points = new PointCollection(points.Select(point => new Point(point.X * canvas.Width, point.Y * canvas.Height)));
            selected = points.Count == 4 ? new PalletQuad(points.Select(point => point.X).ToArray(),
                points.Select(point => point.Y).ToArray()) : null;
            save.IsEnabled = selected is { Valid: true };
        }
    }

    private void ShowRegionMonitor(object sender, RoutedEventArgs e)
    {
        var preview = new Image { Stretch = Stretch.Uniform };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) };
        DockPanel.SetDock(status, Dock.Bottom);
        var dialog = new Window
        {
            Title = "CAM 3 · 지정 영역 및 판정 (보기 전용)", Owner = Window.GetWindow(this),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 900, Height = 700,
            Content = new DockPanel { Children = { status, preview } }
        };
        dialog.SetResourceReference(BackgroundProperty, "PageBrush");
        dialog.SetResourceReference(ForegroundProperty, "InkBrush");

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) => Draw();
        dialog.Closed += (_, _) => timer.Stop();
        Draw();
        timer.Start();
        dialog.ShowDialog();

        void Draw()
        {
            if (CurrentFrame() is not { } frame)
            {
                preview.Source = null;
                status.Text = "CAM 3 영상 수신 대기 · 판정 불가";
                return;
            }

            var drawing = new DrawingVisual();
            var summary = new List<string>();
            using (DrawingContext canvas = drawing.RenderOpen())
            {
                canvas.DrawImage(frame, new Rect(0, 0, frame.PixelWidth, frame.PixelHeight));
                foreach (var (slot, region) in _regions.OrderBy(pair => pair.Key))
                {
                    if (slot is < 0 or > 6 || region is not { Valid: true }) continue;
                    var state = slot == 0 ? PalletOccupancy.Unknown : Classify(slot, frame);
                    Brush color = state switch
                    {
                        PalletOccupancy.Occupied => Brushes.Lime,
                        PalletOccupancy.Empty => Brushes.Cyan,
                        _ => Brushes.Yellow
                    };
                    var points = region.Corners.Select(point => new Point(point.X*frame.PixelWidth,point.Y*frame.PixelHeight)).ToArray();
                    var geometry = new StreamGeometry();
                    using (var path = geometry.Open()) { path.BeginFigure(points[0],false,true);path.PolyLineTo(points.Skip(1).ToArray(),true,false); }
                    canvas.DrawGeometry(null,new Pen(color,2),geometry);
                    DrawVideoLabel(canvas, slot == 0 ? "집기" : $"{slot}번", points[0]);
                    summary.Add(slot == 0 ? "집기 · D22 적외선 판정" : $"{slot}번 · {OccupancyLabel(state)}");
                }
            }
            preview.Source = RenderVideoDrawing(drawing, frame.PixelWidth, frame.PixelHeight);
            status.Text = summary.Count == 0 ? "설정된 영역이 없습니다." :
                "초록 · 제품    하늘 · 비어 있음    노랑 · 확인 대기\n" + string.Join("   /   ", summary);
        }
    }

    private static Canvas CalibrationCanvas(BitmapSource frame, double maxWidth, double maxHeight)
    {
        double scale = Math.Min(maxWidth / frame.PixelWidth, maxHeight / frame.PixelHeight);
        var canvas = new Canvas { Width = frame.PixelWidth * scale, Height = frame.PixelHeight * scale, ClipToBounds = true };
        canvas.Children.Add(new Image { Source = frame, Width = canvas.Width, Height = canvas.Height, Stretch = Stretch.Fill });
        return canvas;
    }

    private static Point NormalizePoint(Canvas canvas, Point position) =>
        new(Math.Clamp(position.X / canvas.Width, 0, 1), Math.Clamp(position.Y / canvas.Height, 0, 1));

    private static void DrawVideoLabel(DrawingContext canvas, string label, Point corner)
    {
        var text = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Malgun Gothic"), 18, Brushes.White, 1);
        canvas.DrawRoundedRectangle(LabelBackground, null, new Rect(corner, new Size(text.Width + 16, text.Height + 8)), 4, 4);
        canvas.DrawText(text, corner + new Vector(8, 4));
    }

    private static BitmapSource RenderVideoDrawing(DrawingVisual drawing, int width, int height)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        bitmap.Freeze();
        return bitmap;
    }
}
