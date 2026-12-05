using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionCell.Wpf;
using VisionCell.Wpf.Archive;

internal static class ProductHistorySelectionChecks
{
    internal static void Run()
    {
        Exception? failure = null;
        var ui = new Thread(() =>
        {
            string root = Directory.CreateTempSubdirectory("visioncell-history-selection-").FullName;
            try { Verify(root); }
            catch (Exception e) { failure = e; }
            finally { Directory.Delete(root, true); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        if (failure is not null) throw new Exception("제품 이력의 행 선택 검증 실패", failure);
    }

    private static void Verify(string root)
    {
        DateTimeOffset at = DateTimeOffset.Now;
        var ok = new Cam2Inspection("gear", at, "PASS")
            { HeightSettled = true, HeightStatus = "NORMAL", HeightMm = 4.1m, DiameterMm = 3.765,
              QrStatus = "REGISTERED", QrNumber = 8 };
        var ng = ok with { CapturedAt = at.AddSeconds(2), Status = "DEFECT", AppearanceFailureReason = "구멍 직경 초과" };
        var first = Cam2ArchiveDetail.FromFinal(Cam2WorkEvent.Final(ok))!;
        var second = Cam2ArchiveDetail.FromFinal(Cam2WorkEvent.Final(ng))!;
        Save(first, false, Colors.Red);
        Save(first, true, Colors.Green);
        Save(second, false, Colors.Blue);
        var view = new ProductHistoryView(root);
        var grid = (DataGrid)view.FindName("Records");
        var top = (Image)view.FindName("TopPhoto");
        var side = (Image)view.FindName("SidePhoto");
        var details = (TextBlock)view.FindName("Details");
        if (((DataGridTextColumn)grid.Columns[1]).Binding is not Binding idBinding ||
            idBinding.Path.Path != nameof(HistoryRow.DisplayProductId))
            throw new Exception("제품 목록의 표시 ID 바인딩 오류");
        var liveGrid = new InspectionGrid();
        liveGrid.BeginInit();
        liveGrid.RecentOnly = true;
        liveGrid.Resources["RecentVerdictLink"] = new DataTemplate();
        liveGrid.EndInit();
        if (((DataGridTextColumn)liveGrid.Columns[1]).Binding is not Binding liveIdBinding ||
            liveIdBinding.Path.Path != nameof(Cam2Inspection.DisplayProductId))
            throw new Exception("실시간 판정 이력의 표시 ID 바인딩 오류");
        if (grid.Columns.Any(column => Equals(column.Header, "처리 위치")))
            throw new Exception("제품 이력 목록에 처리 위치 열이 보임");
        string displayId = first.Day.Replace("-", "") + "-008";
        CheckCam2DetailIds(ok, displayId);
        if (ok.DisplayProductId != displayId || first.DisplayProductId != displayId || second.DisplayProductId != displayId)
            throw new Exception("같은 QR 판독에서 표시 ID가 다름");
        grid.ItemsSource = new[] { first, second };
        grid.SelectedItem = first;
        if (top.Source is null || side.Source is null || !details.Text.Contains("3.765") || !details.Text.Contains(displayId) ||
            details.Text.Contains("처리 위치"))
            throw new Exception("첫 번째 실검사 사진 또는 구멍 직경 표시 오류");
        var original = top.Source;
        grid.SelectedItem = second;
        if (top.Source is null || ReferenceEquals(top.Source, original) || side.Source is not null || !details.Text.Contains(displayId) ||
            !details.Text.Contains("구멍 직경 초과"))
            throw new Exception("두 번째 검사에서 이전 사진이 남았거나 해당 불량 사유를 표시하지 못함");
        Console.WriteLine("PASS: WPF product selection shows exact capture pair, changes detail and clears missing side.");
        foreach (var (status, expected) in new[] { ("NO_QR", "QR 미검출"), ("UNREADABLE", "QR 판독 실패"),
            ("MIXED", "QR 복수 판독"), ("UNREGISTERED", "미등록 QR") })
        {
            var ambiguous = Cam2ArchiveDetail.FromFinal(Cam2WorkEvent.Final(ok with { QrStatus = status }))! with
                { UnconfirmedQrSequence = 1 };
            grid.ItemsSource = new[] { ambiguous };
            grid.SelectedItem = ambiguous;
            if (!details.Text.Contains(expected) || details.Text.Contains(displayId) ||
                !details.Text.Contains(first.Day.Replace("-", "") + "-N001"))
                throw new Exception("QR 상태에 맞지 않는 제품 ID: " + status);
        }
        Console.WriteLine("PASS: history distinguishes repeated QR numbers, absent, unreadable and mixed QR results.");

        var yesterday = Cam2ArchiveDetail.FromFinal(Cam2WorkEvent.Final(ok with { CapturedAt = at.AddDays(-1) }))!;
        foreach (var row in new[] { yesterday, first })
        {
            string path = ReportHistory.FilePath(root, row.Day);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var file = File.Create(path);
            Reports.WriteExcel(file, [row]);
        }
        var dayView = new ProductHistoryView(root);
        var dayGrid = (DataGrid)dayView.FindName("Records");
        using var hidden = new HwndSource(new HwndSourceParameters("Product history test") { WindowStyle = 0 });
        hidden.RootVisual = dayView;
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (dayGrid.Items.Count == 0 && deadline.Elapsed < TimeSpan.FromSeconds(8))
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(10);
        }
        if (dayGrid.Items.Count != 1 || dayGrid.Items[0] is not HistoryRow shown || shown.Key != first.Key)
            throw new Exception("오늘 검사 이력에 다른 날짜가 포함되었거나 오늘 행이 누락됨");
        hidden.RootVisual = null;
        Console.WriteLine("PASS: today-only WPF history excludes yesterday's occurrence of the same QR.");

        void Save(HistoryRow row, bool sideCamera, Color color)
        {
            string path = ArchiveService.PicturePath(root, row.Day, row.Key, sideCamera);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var pixels = new byte[] { color.B, color.G, color.R, 255 };
            var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 4);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(path);
            png.Save(output);
        }
    }

    private static void CheckCam2DetailIds(Cam2Inspection registered, string expectedId)
    {
        var screen = new Cam2Screen();
        using var surface = new HwndSource(new HwndSourceParameters("CAM2 display ID test")
            { WindowStyle = 0, Width = 1280, Height = 720 });
        surface.RootVisual = screen;
        screen.UpdateLayout();
        var latest = (StackPanel)screen.FindName("LatestResult");
        var history = (DataGrid)screen.FindName("Results");
        var idRow = latest.Children.OfType<Border>().Select(border => border.Child).OfType<DockPanel>()
            .Single(row => row.Children.OfType<TextBlock>().Any(text => text.Text == "제품 ID"));
        var value = idRow.Children.OfType<TextBlock>().Single(text => text.GetBindingExpression(TextBlock.TextProperty) is not null);
        var column = (DataGridTextColumn)history.Columns.Single(col => Equals(col.Header, "제품 ID"));
        if (column.Binding is not Binding binding || binding.Path.Path != nameof(Cam2Inspection.DisplayProductId))
            throw new Exception("CAM2 검사 이력이 내부 제품 ID를 표시합니다.");

        var unread = registered with { QrStatus = "NO_QR", QrNumber = null, UnconfirmedQrSequence = 1 };
        foreach (var (inspection, expected) in new[] { (registered, expectedId),
            (unread, expectedId[..8] + "-N001"), (unread with { UnconfirmedQrSequence = null }, "—") })
        {
            latest.DataContext = inspection;
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            if (value.Text != expected || !Equals(value.ToolTip, expected))
                throw new Exception($"CAM2 최근 판정 제품 ID 불일치: {value.Text} / {value.ToolTip} / {expected}");
        }
        latest.DataContext = null;
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        if (value.Text != "—") throw new Exception("CAM2 검사 대기 중 이전 제품 ID가 남았습니다.");
        Console.WriteLine("PASS: CAM2 detail and history share the display ID for registered, unread and waiting results.");
    }
}
