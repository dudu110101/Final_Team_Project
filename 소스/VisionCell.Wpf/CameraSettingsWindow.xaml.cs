using System.Windows;
using VisionCell.Wpf.Models;

namespace VisionCell.Wpf;

public partial class CameraSettingsWindow : Window
{
    private readonly StationViewModel _station;

    public CameraSettingsWindow(StationViewModel station)
    {
        InitializeComponent();
        _station = station;
        DataContext = station;
        Cam3Ip.Text = station.LoadingCameraFeed.Endpoint.Host;
        if (!station.LoggedIn)
        {
            Cam2Settings.Content = "작업자 로그인 후 자동 연결";
            Cam2Settings.IsEnabled = false;
            Reconnect.Visibility = Visibility.Collapsed;
        }
    }

    private void OpenSupplySettings(object sender, RoutedEventArgs e)
    {
        var main = Owner as MainWindow;
        Close();
        if (_station.LoggedIn) _station.OpenSupplyCameraCommand.Execute(null);
        else main?.ShowSupplyConnection();
    }

    private void OpenCam2Settings(object sender, RoutedEventArgs e)
    {
        if (!_station.DeviceCommunicationEnabled) return;
        Close();
        _station.OpenCam2();
    }

    private void Apply(object sender, RoutedEventArgs e)
    {
        if (!_station.DeviceCommunicationEnabled) return;
        _station.ReconnectLoadingCamera();
        Problem.Text = "CAM 3 영상 연결을 요청했습니다. 아래 수신 상태를 확인하세요.";
    }
}
