using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VisionCell.Wpf.PalletArm;

namespace VisionCell.Wpf;

public partial class MainWindow
{
    public static readonly RoutedUICommand LoginConnectionCommand =
        new("로그인 장비 연결", nameof(LoginConnectionCommand), typeof(MainWindow));

    private void ConnectDevicesAfterLogin()
    {
        Station.StartDeviceConnections();
        LoadingArmView.EnsureConnectionSession(Station);
    }

    private void OpenLoginConnection(string? device)
    {
        switch (device)
        {
            case "server": OpenServer(this, new RoutedEventArgs()); break;
            case "camera": OpenVideoSettings(this, new RoutedEventArgs()); break;
            case "supply": ShowSupplyConnection(); break;
            case "loading":
                if (Station.LoggedIn) LoadingArmView.ShowConnectionSettings(this, Station);
                else ShowTokenSettings("적재부 로봇팔 · CAM3", LoadingCameraView.SavedToken.Length > 0,
                    $"{PalletArmClient.Endpoint.Host} · 제어 {PalletArmClient.Endpoint.Port} · 영상 {Station.LoadingCameraFeed.Endpoint.Port}",
                    (token, _) => { LoadingCameraView.SaveToken(token); return Task.CompletedTask; });
                break;
            case "agv": ShowAgvConnections(); break;
        }
    }

    internal async void ShowSupplyConnection()
    {
        if (Station.LoggedIn)
        {
            ConnectionDialog.Show(this, "공급부 로봇팔 연결 · CAM1",
                new SupplyPanel(connectionOnly: true) { DataContext = Station.Supply });
            return;
        }
        var supply = Station.Supply;
        try { await supply.LoadAsync(); }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "CAM1 설정", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_closing || Station.LoggedIn) return;
        ShowTokenSettings("공급부 로봇팔 · CAM1", supply.TokenForEndpoint.Length > 0,
            $"{supply.Host} · 제어 {supply.ControlPort} · 영상 {supply.CameraPort}",
            (token, _) => { supply.SaveToken(token); return Task.CompletedTask; });
    }

    private void ShowAgvConnections()
    {
        var selected = Station.SelectedAgv;
        string title = selected is null ? "AGV 실차 연결" : $"{selected.Name} 실차 연결";
        ConnectionDialog.Show(this, title, BuildAgvConnectionPanels(Station), selected is null ? 900 : 520);
    }

    internal static Grid BuildAgvConnectionPanels(StationViewModel station)
    {
        var selected = station.SelectedAgv;
        var columns = new Grid { Margin = new Thickness(4) };
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        if (selected is null)
        {
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            columns.ColumnDefinitions.Add(new ColumnDefinition());
        }
        if (selected is null || !selected.IsRejectVehicle)
        {
            var (address, id) = StationViewModel.ReadAgv1ConnectionSettings();
            AddAgvPanel("AGV 1 · ESP-01", 0, id, "AGV1", address,
                (url, _, deviceId) => station.SetAgv1ConnectionAsync(url, deviceId), esp: true);
        }
        if (selected is null || selected.IsRejectVehicle)
        {
            var (address, id) = StationViewModel.ReadAgv2ConnectionSettings();
            AddAgvPanel("AGV 2 · 라즈베리 파이", selected is null ? 2 : 0, id, "AGV2",
                address.AbsoluteUri, station.SetAgv2CredentialAsync);
        }
        return columns;

        void AddAgvPanel(string heading, int column, string? savedId, string defaultId, string address,
            Func<string, string, string, Task> submit, bool esp = false)
        {
            var endpoint = new TextBox { Text = address, MinHeight = 30 };
            var panel = BuildTokenSettings(station.DeviceCommunicationEnabled, savedId is not null, null,
                (token, id) => submit(endpoint.Text, token, id), savedId ?? defaultId, endpoint, esp);
            panel.Children.Insert(0, new TextBlock { Text = heading, FontWeight = FontWeights.Bold, FontSize = 19 });
            Grid.SetColumn(panel, column);
            columns.Children.Add(panel);
        }
    }

    private void ShowTokenSettings(string title, bool registered, string? address,
        Func<string, string, Task> submit, string? deviceId = null, TextBox? addressInput = null)
    {
        ConnectionDialog.Show(this, title, BuildTokenSettings(Station.DeviceCommunicationEnabled,
            registered, address, submit, deviceId, addressInput), 580);
    }

    private static StackPanel BuildTokenSettings(bool reconnect, bool registered, string? address,
        Func<string, string, Task> submit, string? deviceId, TextBox? addressInput, bool esp = false)
    {
        var panel = new StackPanel { Margin = new Thickness(10) };
        var token = new PasswordBox { MinHeight = 30 };
        var device = new TextBox { Text = deviceId ?? "", MinHeight = 30 };
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
        var save = new Button
        {
            Content = reconnect ? "저장 및 재연결" : addressInput is null ? "토큰 저장" : "연결 설정 저장",
            MinHeight = 32,
            Margin = new Thickness(0, 14, 0, 0)
        };
        if (addressInput is not null) AddField(esp ? "ESP-01 IP 주소 또는 HTTP URL" : "라파 IP 주소 또는 URL", addressInput);
        else panel.Children.Add(new TextBlock { Text = address, TextWrapping = TextWrapping.Wrap });
        if (!esp)
        {
            panel.Children.Add(new TextBlock { Text = registered ? "토큰이 등록되어 있습니다. 변경할 때만 다시 입력하세요."
                : "처음 한 번 장비의 연결 토큰을 등록하세요.", Margin = new Thickness(0, 8, 0, 0) });
            AddField("연결 토큰", token);
        }
        if (deviceId is not null) AddField("중앙 서버에 등록된 AGV 장비 ID", device);
        panel.Children.Add(save);
        panel.Children.Add(result);
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false;
            try
            {
                await submit(token.Password.Trim(), device.Text.Trim());
                result.Text = reconnect ? "장비 응답을 확인했습니다." : "저장했습니다. 로그인하면 장비에 연결합니다.";
                token.Clear();
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or CryptographicException
                or HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException)
            {
                result.Text = error.Message;
            }
            finally { save.IsEnabled = true; }
        };
        return panel;

        void AddField(string label, Control field)
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 9, 0, 2) });
            System.Windows.Automation.AutomationProperties.SetName(field, label);
            panel.Children.Add(field);
        }
    }
}
