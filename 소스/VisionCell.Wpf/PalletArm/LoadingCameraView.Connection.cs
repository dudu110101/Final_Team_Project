using System.Windows;

namespace VisionCell.Wpf.PalletArm;

public partial class LoadingCameraView
{
    // Reuse the permanent CAM3 view's connection controls and session. Closing
    // this dialog must not dispose the session or lose the token/pose selection.
    internal void ShowConnectionSettings(Window owner, StationViewModel station)
    {
        EnsureConnectionSession(station);
        HeaderConnectionSettings.Visibility = Visibility.Visible;
        ConnectionSettingsButton.Content = "연결 설정 ▴";
        ArmLayout.Children.Remove(ConnectionHeader);
        try { ConnectionDialog.Show(owner, "적재부 로봇팔 연결 · CAM3", ConnectionHeader); }
        finally { ArmLayout.Children.Insert(0, ConnectionHeader); }
    }

    private void ToggleConnectionSettings(object sender,RoutedEventArgs e)
    {
        bool open=HeaderConnectionSettings.Visibility!=Visibility.Visible;
        HeaderConnectionSettings.Visibility=open?Visibility.Visible:Visibility.Collapsed;
        ConnectionSettingsButton.Content=open?"연결 설정 ▴":"연결 설정 ▾";
    }

    private async void ConnectDevice(object sender,RoutedEventArgs e)
    {
        await ConnectEnteredTokenAsync();
    }

    private async Task ConnectEnteredTokenAsync()
    {
        if (_view is null || _station is not { DeviceCommunicationEnabled: true } || _operation is not null || _beltBusy || _autoArmed) return;
        try
        {
            SaveToken(LocalToken.Password);
            _enteredToken = LocalToken.Password;
        }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            HeaderConnectionSettings.Visibility=Visibility.Visible;
            ConnectionSettingsButton.Content="연결 설정 ▴";
            LocalToken.Focus();
            UpdateConnection(FeedState.Offline, error.Message);
            return;
        }
        _connectionRequested=true;
        UpdateConnection(FeedState.Connecting);
        await CheckAsync();
    }

    private void DisconnectDevice(object sender,RoutedEventArgs e)
    {
        _connectionRequested=false;
        RecordConnectivity(false, requestedDisconnect: true);
        StopArmed("장비 연결 해제 · 자동 운전과 후속 로봇 명령 중단");
        UpdateConnection(FeedState.Offline,"장비 연결을 누르면 다시 연결합니다.");
    }
}
