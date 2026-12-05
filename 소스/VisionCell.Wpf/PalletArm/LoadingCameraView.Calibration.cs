using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;

namespace VisionCell.Wpf.PalletArm;

public partial class LoadingCameraView
{
    private static readonly string PickupReferencePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "pickup-reference-object.json");
    private PalletObject? _pickupReference = ReadCalibration<PalletObject>(PickupReferencePath) is { Valid: true } saved ? saved : null;

    private void ApplySuggestedRegions(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _autoArmed || CurrentFrame() is null) return;
        const string prompt = "11월 21일 카메라 구도에 맞춘 팔레트 6칸과 기준 제품을 적용할까요? 카메라를 옮겼으면 검사 영역을 다시 지정하세요. 기존 설정은 백업됩니다.";
        if (MessageBox.Show(Window.GetWindow(this), prompt, "팔레트 설정 적용", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;

        try
        {
            using var regionData = typeof(LoadingCameraView).Assembly.GetManifestResourceStream("CAM3.pallet-camera-regions.json");
            using var referenceData = typeof(LoadingCameraView).Assembly.GetManifestResourceStream("CAM3.pallet-reference-object.json");
            var regions = regionData is null ? null : JsonSerializer.Deserialize<Dictionary<int, PalletRegion>>(regionData);
            var reference = referenceData is null ? null : JsonSerializer.Deserialize<PalletObject>(referenceData);
            if (regions is null || reference is not { Valid: true } ||
                Enumerable.Range(1, 6).Any(slot => regions.GetValueOrDefault(slot) is not { Valid: true }))
                throw new InvalidDataException("동봉된 팔레트 설정을 읽지 못했습니다.");

            var updated = new Dictionary<int, PalletRegion>(_regions);
            for (int slot = 1; slot <= 6; slot++) updated[slot] = regions[slot];
            SavePreset(updated, reference);
            foreach (var (slot, region) in updated) _regions[slot] = region;
            _reference = reference;
            SetActionStatus("새 구도 팔레트 6칸 적용됨 · 영역 크게 보기에서 실제 칸을 확인하세요.");
            RefreshActions();
        }
        catch (Exception ex) when (IsPoseFileError(ex))
        { VerificationStatus.Text = "팔레트 설정 적용 실패 · " + ex.Message; }
    }

    private static void SavePreset(Dictionary<int, PalletRegion> regions, PalletObject reference)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fffffff");
        string regionBackup = RegionPath + ".backup-" + stamp;
        string referenceBackup = ReferencePath + ".backup-" + stamp;
        if (File.Exists(RegionPath)) File.Copy(RegionPath, regionBackup);
        if (File.Exists(ReferencePath)) File.Copy(ReferencePath, referenceBackup);
        SaveCalibration(RegionPath, regions);
        try { SaveCalibration(ReferencePath, reference); }
        catch
        {
            if (File.Exists(regionBackup)) File.Copy(regionBackup, RegionPath, overwrite: true);
            else File.Delete(RegionPath);
            throw;
        }
    }

    private void UpdatePickupPreview(BitmapSource? frame)
    {
        PickupPreview.Source = null;
        PickupPreview.Visibility = Visibility.Collapsed;
        PickupVisionStatus.Text = "집기 확인 · D22 적외선 센서";
    }

    private void RegisterPickupObject(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _autoArmed || CurrentFrame() is not { } frame) return;
        if (_regions.GetValueOrDefault(0) is not { Valid: true } region)
        {
            VerificationStatus.Text = "CAM 3 영역 설정에서 집기 위치를 먼저 지정하세요.";
            return;
        }
        const string prompt = "집기 위치에 제품 한 개가 보이는지 확인했으면 현재 영상으로 기준을 등록하세요.";
        if (MessageBox.Show(Window.GetWindow(this), prompt, "집기 기준 제품 등록", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;

        try
        {
            if (PalletObject.Extract(region.Sample(frame), region.SampleWidth, region.SampleHeight) is not { Valid: true } profile)
            {
                VerificationStatus.Text = "집기 영역에서 제품을 찾지 못했습니다.";
                return;
            }
            SaveCalibration(PickupReferencePath, profile);
            _pickupReference = profile;
            SetActionStatus("집기 기준 제품 저장됨");
            UpdatePickupPreview(CurrentFrame());
        }
        catch (Exception ex) when (IsPoseFileError(ex) || ex is ArgumentException or InvalidOperationException or NotSupportedException)
        { VerificationStatus.Text = "집기 기준 저장 실패 · " + ex.Message; }
    }
}
