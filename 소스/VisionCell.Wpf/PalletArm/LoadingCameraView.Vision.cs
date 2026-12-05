using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace VisionCell.Wpf.PalletArm;

public partial class LoadingCameraView
{
    private static readonly string RegionPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "pallet-camera-regions.json");
    private static readonly string ReferencePath = Path.Combine(Path.GetDirectoryName(RegionPath)!, "pallet-reference-object.json");
    private readonly Dictionary<int, PalletRegion> _regions = LoadRegionSettings();
    private PalletObject? _reference = ReadFixedCalibration<PalletObject>("pallet-reference-object.json") is { Valid: true } saved ? saved : null;
    private readonly TextBlock[] _cells;
    private readonly PalletPresenceModel? _presence = ReadFixedCalibration<PalletPresenceModel>("pallet-presence-model.json");

    private static string RegionOverridePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "pallet-camera-regions.override.json");

    private static Dictionary<int, PalletRegion> LoadRegionSettings()
    {
        var regions = ReadFixedCalibration<Dictionary<int, PalletRegion>>("pallet-camera-regions.json") ?? [];
        var overrides = ReadCalibration<Dictionary<int, PalletRegion>>(RegionOverridePath);
        if (overrides is not null)
            foreach (var (slot, region) in overrides)
                if (slot is >= 0 and <= 6 && region is { Valid: true }) regions[slot] = region;
        return regions;
    }

    private static T? ReadFixedCalibration<T>(string name) where T : class
    {
        try
        {
            using var data = typeof(LoadingCameraView).Assembly.GetManifestResourceStream("CAM3." + name);
            return data is null ? null : JsonSerializer.Deserialize<T>(data);
        }
        catch (Exception ex) when (IsPoseFileError(ex)) { return null; }
    }

    private static T? ReadCalibration<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
        catch (Exception ex) when (IsPoseFileError(ex)) { return null; }
    }

    private static void SaveCalibration<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private bool HasRegion(int slot) => _regions.GetValueOrDefault(slot) is { Valid: true };

    private BitmapSource? CurrentFrame() => (CameraFeed.Content as LiveFeed)?.LoadingInspectionImage;

    private PalletOccupancy Classify(int slot, BitmapSource frame)
    {
        PalletObject? reference = slot == 0 ? _pickupReference : _reference;
        if (reference is null || _regions.GetValueOrDefault(slot) is not { Valid: true } region)
            return PalletOccupancy.Unknown;
        try
        {
            var pixels=region.Sample(frame);
            var original=reference.Classify(pixels,region.SampleWidth,region.SampleHeight);
            if(slot==0 || original==PalletOccupancy.Occupied || _presence is not {Valid:true}) return original;
            return _presence.Classify(pixels,region.SampleWidth,region.SampleHeight);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        { return PalletOccupancy.Unknown; }
    }

    private BitmapSource? _lastFullFrame;
    private int _fullFrames;

    private void UpdateVisibleObjects(LiveFeed feed)
    {
        CameraStatus.Text = $"CAM 3 · {feed.Connection.Status} · 마지막 수신 {feed.LastFrame}";
        var frame = CurrentFrame();
        if (frame is null) { _station?.CancelPalletExchange(); _station?.Cam2.PlacementTrace.Reset(); }
        if (frame is null && _autoArmed) StopArmed("CAM 3 영상이 끊겨 자동 적재를 정지했습니다.");
        UpdatePickupPreview(frame);
        UpdatePalletProjection(frame);
        if (_operation is not null)
        {
            _fullFrames = 0;
            return;
        }

        var occupied = new List<int>();
        int firstEmpty = 0;
        for (int index = 0; index < _cells.Length; index++)
        {
            int slot = index + 1;
            PalletOccupancy state = frame is null ? PalletOccupancy.Unknown : Classify(slot, frame);
            if (state == PalletOccupancy.Occupied) occupied.Add(slot);
            if (state == PalletOccupancy.Empty && firstEmpty == 0) firstEmpty = slot;
            _cells[index].Text = $"{slot}번 · {OccupancyLabel(state)}";
            if (_cells[index].Parent is Border card)
                card.SetResourceReference(BackgroundProperty, IsOccupied(state) ? "GoodSurfaceBrush" : "PanelBrush");
        }
        if (!_autoArmed || frame is null || occupied.Count != 6 || _station?.LoadingResumePending != false)
            _fullFrames = 0;
        else if (!ReferenceEquals(frame, _lastFullFrame) && ++_fullFrames == 3 && _station is { } station)
        {
            _fullFrames = 0;
            _ = HandleFullPalletAsync(station);
        }
        _lastFullFrame = frame;
        PalletSummary.Text = frame is null ? "CAM 3 영상 수신 대기" :
            $"제품 감지 {occupied.Count}/6" + (firstEmpty > 0 ? $" · 다음 후보 {firstEmpty}번" : "");
        DetectionText.Text = string.Join(", ", occupied.Select(slot => $"{slot}번 칸")) + " · 기준 제품 감지";
        DetectionBadge.Visibility = occupied.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshActions();
    }

    private static string OccupancyLabel(PalletOccupancy state) => state switch
    {
        PalletOccupancy.Occupied => "제품 감지",
        PalletOccupancy.Empty => "비어 있음",
        _ => "확인 대기"
    };

    private async Task<PalletOccupancy[]> ReadStableOccupancyAsync(CancellationToken ct)
    {
        if (_reference is null) throw new InvalidOperationException("1번 칸의 정상 제품을 기준으로 먼저 등록하세요.");
        for (int slot = 1; slot <= 6; slot++)
            if (!HasRegion(slot)) throw new InvalidOperationException($"{slot}번 칸의 카메라 확인 영역을 설정하세요.");

        BitmapSource? lastFrame = CurrentFrame();
        PalletOccupancy[]? previous = null;
        int matchingFrames = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(250, ct);
            BitmapSource? frame = CurrentFrame();
            if (frame is null)
            {
                previous = null;
                matchingFrames = 0;
                continue;
            }
            if (ReferenceEquals(lastFrame, frame)) continue;
            lastFrame = frame;
            var current = Enumerable.Range(1, 6).Select(slot => Classify(slot, frame)).ToArray();
            if (current.Contains(PalletOccupancy.Unknown))
            {
                previous = null;
                matchingFrames = 0;
                continue;
            }
            matchingFrames = previous is not null && previous.SequenceEqual(current) ? matchingFrames + 1 : 1;
            previous = current;
            if (matchingFrames == 3) return current;
        }
        throw new InvalidOperationException("팔레트 영상에서 6칸의 물체 유무를 안정적으로 확인하지 못했습니다.");
    }

    private async Task VerifyManualPlacementAsync(int slot, PalletOccupancy before, CancellationToken ct)
    {
        if (before != PalletOccupancy.Empty)
        {
            VerificationStatus.Text = $"{slot}번 칸 · 적재 전 빈 칸 여부를 확인하지 못했습니다. 영상을 확인하세요.";
            return;
        }

        BitmapSource? last = CurrentFrame();
        int matched = 0;
        for (int frameNumber = 0; frameNumber < 12; frameNumber++)
        {
            await Task.Delay(250, ct);
            if (CurrentFrame() is not { } frame || ReferenceEquals(frame, last)) continue;
            last = frame;
            matched = IsOccupied(Classify(slot, frame)) ? matched + 1 : 0;
            if (matched != 3) continue;
            ConfirmPlacement(slot);
            return;
        }
        VerificationStatus.Text = $"{slot}번 칸 · 영상에서 적재 여부를 확인하세요.";
        RecordEvent(VerificationStatus.Text);
    }

    private void RegisterObject(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _autoArmed) return;
        if (CurrentFrame() is not { } frame || _regions.GetValueOrDefault(1) is not { Valid: true } region)
        {
            VerificationStatus.Text = "CAM 3과 1번 칸 확인 영역을 먼저 설정하세요.";
            return;
        }
        if (MessageBox.Show(Window.GetWindow(this), "1번 칸에 정상 제품 한 개가 있는지 확인하세요. 이 영상으로 기준을 저장할까요?",
            "기준 제품 등록", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;

        try
        {
            var profile = PalletObject.Extract(region.Sample(frame), region.SampleWidth, region.SampleHeight);
            if (profile is not { Valid: true })
            {
                VerificationStatus.Text = "1번 칸의 밝은 제품이 충분히 보이지 않습니다.";
                return;
            }
            SaveCalibration(ReferencePath, profile);
            _reference = profile;
            SetActionStatus("1번 칸의 정상 제품을 기준으로 저장했습니다.");
            RefreshActions();
        }
        catch (Exception ex) when (IsPoseFileError(ex) || ex is ArgumentException or InvalidOperationException or NotSupportedException)
        { VerificationStatus.Text = "기준 저장 실패 · " + ex.Message; }
    }

}
