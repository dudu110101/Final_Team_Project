using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;
using VisionCell.Wpf;
using VisionCell.Wpf.Archive;

internal static class QrHistoryPhotoChecks
{
    internal static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("VisionCell-QR-history-");
        Exception? error = null;
        var ui = new Thread(() => { try { Verify(temp.FullName); } catch (Exception ex) { error = ex; } });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        try { if (error != null) throw new Exception("QR 사진 이력 검증 실패", error); }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(temp.FullName, true);
        }
    }

    private static void Verify(string temp)
    {
        string current = Path.Combine(temp, "VisionCell_current", "Inspection");
        string previous = Path.Combine(temp, "VisionCell_보관", "이전버전", "VisionCell_previous", "Inspection");
        string archive = Path.Combine(temp, "reports");
        string dbDirectory = Directory.CreateDirectory(Path.Combine(archive, "원본")).FullName;
        var at = DateTimeOffset.Parse("2026-12-02T16:16:38.6979921+09:00", CultureInfo.InvariantCulture);
        var inspections = Enumerable.Range(0, 4).Select(i => new Cam2Inspection("repeat-id", at.AddSeconds(i), "PASS")
        {
            HeightSettled = true, QrStatus = i == 3 ? "NO_QR" : "REGISTERED", QrNumber = i == 3 ? null : 8
        }).ToArray();
        var rows = inspections.Select(item => Cam2ArchiveDetail.FromFinal(Cam2WorkEvent.Final(item))!).ToArray();
        string Capture(HistoryRow row, string inspection, long appearance, long? qr, bool qrFile)
        {
            DateTimeOffset captured = row.Cam2!.CapturedAt;
            string folder = Path.Combine(inspection, "captures", "all",
                captured.ToString("yyyyMMdd_HHmmss_ffffff", CultureInfo.InvariantCulture) + "_" + row.Product);
            Directory.CreateDirectory(folder);
            WritePng(Path.Combine(folder, "main.png"), 32);
            if (qrFile) WritePng(Path.Combine(folder, "qr.png"), 213);
            File.WriteAllText(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(new
            {
                product_id = row.Product, captured_at = captured, frame_sequence = appearance,
                qr = new { status = row.Cam2.QrStatus }, qr_burst = new { frame_sequence = qr },
                saved_images = new Dictionary<string,string> { ["annotated"] = "main.png", ["qr_annotated.png"] = "qr.png" }
            }));
            return folder;
        }
        string archivedCapture = Capture(rows[0], previous, 12124, 12128, true);
        Capture(rows[1], current, 200, 200, true);
        Capture(rows[2], current, 300, 301, false);
        Capture(rows[3], current, 400, null, false);
        Check(Cam2CaptureEvidence.Top(previous, rows[0].Product, at.AddTicks(1)) == null, "동일 마이크로초의 다른 검사 시각");
        using (var db = new SqliteConnection("Data Source=" + Path.Combine(dbDirectory, "검사이력.sqlite3")))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE cam2_media(event_key TEXT PRIMARY KEY,next_try INTEGER NOT NULL DEFAULT 0,attempts INTEGER NOT NULL DEFAULT 0);
                INSERT INTO cam2_media VALUES($key,9223372036854775807,3);
                """;
            cmd.Parameters.AddWithValue("$key", rows[0].Key);
            cmd.ExecuteNonQuery();
        }
        var store = new ArchiveStore(archive);
        store.Append(rows);
        using (var service = new ArchiveService(archive, _ => { }, current))
        {
            Check(SpinWait.SpinUntil(() => rows.All(row => File.Exists(ArchiveService.TopFramesPath(archive, row.Day, row.Key))) &&
                File.Exists(ArchiveService.QrPicturePath(archive, rows[0].Day, rows[0].Key)), TimeSpan.FromSeconds(30)),
                "보관 통합본과 완료된 이전 대기열의 QR 사진 복원");
        }
        string qrPath = ArchiveService.QrPicturePath(archive, rows[0].Day, rows[0].Key);
        Check(File.ReadAllBytes(qrPath).SequenceEqual(File.ReadAllBytes(Path.Combine(archivedCapture, "qr.png"))),
            "실제 QR 프레임 바이트 보존");
        Directory.Move(previous, previous + "-moved");
        var view = new ProductHistoryView(archive);
        var grid = (DataGrid)view.FindName("Records");
        var toggle = (Button)view.FindName("SwitchTopPhoto");
        var photo = (Image)view.FindName("TopPhoto");
        var caption = (TextBlock)view.FindName("TopCaption");
        var status = (TextBlock)view.FindName("QrPhotoStatus");
        grid.ItemsSource = rows;
        grid.SelectedItem = rows[0];
        Check(Pixel(photo) == 32 && toggle.Visibility == Visibility.Visible, "다른 프레임에서 외관 사진 기본 표시");
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Pixel(photo) == 213 && caption.Text.Contains("QR"), "별도 QR 판독 사진 전환");
        grid.SelectedItem = rows[1];
        Check(Pixel(photo) == 32 && caption.Text.Contains("동일 프레임") && toggle.Visibility == Visibility.Collapsed,
            "같은 QR 번호 새 행에서 선택 초기화 및 동일 프레임 한 장 표시");
        grid.SelectedItem = rows[2];
        Check(Pixel(photo) == 32 && toggle.Visibility == Visibility.Collapsed && status.Text.Contains("확인 불가"),
            "다른 발생 건의 QR 사진을 차용하지 않음");
        grid.SelectedItem = rows[3];
        Check(status.Text.Contains("QR 미검출") && toggle.Visibility == Visibility.Collapsed, "QR 미검출과 사진 누락 구분");
        grid.SelectedItem = null;
        Check(photo.Source == null && status.Text == "" && toggle.Visibility == Visibility.Collapsed, "선택 해제 후 사진 및 상태 초기화");
        Console.WriteLine("PASS: real QR frame archival, former releases, queued migration, repeated QR, same/different frames, missing evidence, selection reset.");
    }

    private static byte Pixel(Image photo)
    {
        var bitmap = new FormatConvertedBitmap((BitmapSource)photo.Source, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        return pixel[0];
    }

    private static void WritePng(string path, byte gray)
    {
        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { gray, gray, gray, 255 }, 4);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        png.Save(output);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
