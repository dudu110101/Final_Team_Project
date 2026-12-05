using System.IO;
using System.ComponentModel;
using VisionCell.Wpf.Archive;
using VisionCell.Wpf.Controls;
using System.Windows;
using System.Windows.Input;
using VisionCell.Wpf.Models;
using Admin = VisionCell.InspectionAdmin;

namespace VisionCell.Wpf;

public partial class MainWindow : Window
{
    public StationViewModel Station { get; } = new();
    private static readonly string ArchiveRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "VisionCell", "검사이력");
    private readonly ArchiveService _archive;
    private readonly ConsoleTheme _theme;
    public static readonly RoutedUICommand ProductHistoryCommand = new("제품 이력 조회", nameof(ProductHistoryCommand), typeof(MainWindow));
    public static readonly RoutedUICommand Cam2HistoryCommand = new("CAM2 검사 이력", nameof(Cam2HistoryCommand), typeof(MainWindow));
    private ServerMonitorWindow? _server;
    private Task _serverCleanup = Task.CompletedTask;
    private Admin.StationViewModel? _inspection;
    private CameraAlarmService? _cameraAlarms;
    private bool _closing, _cleanupComplete;

    public MainWindow()
    {
        InitializeComponent();
        CommandBindings.Add(new CommandBinding(Cam2HistoryCommand, (_, _) => Station.OpenCam2(),
            (_, e) => e.CanExecute = Station.LoggedIn));
        _theme = new ConsoleTheme(Application.Current.Resources, InspectionView.Resources);
        bool dark = _theme.Load();
        (dark ? DarkTheme : LightTheme).IsChecked = true;
        Station.SetCam2Theme(dark);
        CommandBindings.Add(new CommandBinding(ProductHistoryCommand,
            (_, _) => ShowProductHistory(),
            (_, args) => args.CanExecute = Station.LoggedIn && !Station.WarningVisible));
        _archive = new ArchiveService(ArchiveRoot, message => Dispatcher.BeginInvoke(() =>
        {
            if (message is null)
                ArchiveStatus.ClearValue(System.Windows.Controls.TextBlock.TextProperty);
            else
                ArchiveStatus.Text = "저장 상태 확인";
            ArchiveStatus.ToolTip = message ?? ArchiveRoot;
        }));
        Station.ProductArchive = _archive;
        Station.SupplyOperationFailed += ShowSupplyError;
        InitializeWorkerLogin();
        ArchiveStatus.ToolTip = ArchiveRoot;

        DataContext = Station;
        InitializeAssistant();
        Station.OperatorLoggedIn += ConnectDevicesAfterLogin;
        Station.DeviceSessionEnded += LoadingArmView.Stop;
        CommandBindings.Add(new CommandBinding(LoginConnectionCommand,
            (_, args) => OpenLoginConnection(args.Parameter as string),
            (_, args) => args.CanExecute = Station.WorkspaceEnabled));
        InspectionView.DataContext = null;
        InspectionView.ConnectionHistoryRequested += () => ShowAlarmHistory(this);
        Width = Math.Min(1320, SystemParameters.WorkArea.Width);
        Height = Math.Min(800, SystemParameters.WorkArea.Height);
        Loaded += (_, _) => Station.Start();
        Closed += (_, _) =>
        {
            Station.OperatorLoggedIn -= ConnectDevicesAfterLogin;
            Station.DeviceSessionEnded -= LoadingArmView.Stop;
            CloseInspection();
            Station.ProductArchive = null;
            Station.SupplyOperationFailed -= ShowSupplyError;
            Station.DeviceSessionEnded -= EndWorkerSession;
            _loginLifetime.Dispose();
            _archive.Dispose();
        };
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _cleanupComplete) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        StopAssistant();
        IsEnabled = false;
        _loginLifetime.Cancel();
        var client = _server?.SessionClient;
        var devices = _server?.RegisteredDevices ?? [];
        var address = client?.ServerAddress ?? (_workerAddress ?? ServerMonitorWindow.FixedAddress).AbsoluteUri;
        var polling = _server?.PauseForShutdown() ?? Task.CompletedTask;
        async Task FlushAgv2(Agv2BridgeClient link, string journal, long observed, CancellationToken token)
        {
            await polling;
            var registered = ServerDevice.IsRegistered(devices, link.DeviceId, "AGV");
            await Agv2WorkDelivery.FinishAtShutdownAsync(address, registered ? client : null, link.DeviceId, journal, observed,
                (id, cursor, ct) => link.ReadAsync(id, cursor, ct), token);
        }
        try { await Task.WhenAll(Station.ShutdownAsync(FlushAgv2).AsTask(), _workerAuthentication, _fingerprint.DisposeAsync().AsTask()); }
        catch (Exception ex) { ShowSupplyError($"공급부 종료 상태를 확인하세요.\n{ex.Message}"); }
        finally
        {
            try
            {
                _server?.EndMonitoring();
                await _serverCleanup;
            }
            catch (Exception ex) { ShowSupplyError($"서버 연결 종료 상태를 확인하세요.\n{ex.Message}"); }
            finally
            {
                _cleanupComplete = true;
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
        }
    }

    private void ShowSupplyError(string message) =>
        MessageBox.Show(this, message, "CAM1 공급부", MessageBoxButton.OK, MessageBoxImage.Warning);

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (Station.WarningVisible && e.Key is Key.Enter or Key.Escape)
        {
            if (!e.IsRepeat)
            {
                if (e.Key == Key.Enter) OpenWarningProblem();
                else if (Station.Supply.Status?.EmergencyPaused != true) Station.AcknowledgeCommand.Execute(null);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (AccountMenu.IsOpen) AdminToggle.IsChecked = false;
            else if (InspectionScreen.IsVisible) ReturnFromInspection();
            else if (ProductHistoryHost.IsVisible) CloseProductHistory();
            else Station.Back();
            e.Handled = true;
        }
    }

    private void WarningVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (WarningLayer.IsVisible) WarningConfirm.Focus();
        else if (Station.LoggedIn && IsActive)
        {
            if (InspectionScreen.IsVisible) InspectionBack.Focus();
            else AlarmButton.Focus();
        }
    }

    private void LogOut(object sender, RoutedEventArgs e)
    {
        AdminToggle.IsChecked = false;
        CloseInspection();
        CloseProductHistory();
        Station.LogoutCommand.Execute(null);
    }

    private void ThemeChanged(object sender, RoutedEventArgs e)
    {
        bool dark = sender == DarkTheme;
        Station.SetCam2Theme(dark);
        try { _theme.Select(dark); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "다음 실행을 위한 테마 설정을 저장할 수 없습니다.", "테마 설정",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ShowProductHistory()
    {
        if (!Station.LoggedIn || Station.WarningVisible) return;
        var view = new ProductHistoryView(ArchiveRoot);
        view.BackRequested += CloseProductHistory;
        StationContent.Visibility = Visibility.Collapsed;
        ProductHistoryHost.Content = view;
        ProductHistoryHost.Visibility = Visibility.Visible;
    }

    private void CloseProductHistory()
    {
        ProductHistoryHost.Visibility = Visibility.Collapsed;
        ProductHistoryHost.Content = null;
        StationContent.ClearValue(VisibilityProperty);
    }

    private void OpenEquipment(object sender, RoutedEventArgs e)
    {
        AdminToggle.IsChecked = false;
        CloseProductHistory();
        Station.OpenEquipment();
    }

    private void OpenAlarmHistory(object sender, RoutedEventArgs e)
    {
        if (!Station.LoggedIn) return;
        ShowAlarmHistory(this);
    }

    private void ShowAlarmHistory(Window owner)
    {
        var history = new AlarmHistoryWindow { Owner = owner, DataContext = Station };
        if (history.ShowDialog() == true && history.SelectedAlarm is { } alarm)
            ShowCameraProblem(alarm);
    }

    private void OpenWarningProblem(object sender, RoutedEventArgs e) => OpenWarningProblem();

    private void OpenWarningProblem()
    {
        if (!Station.LoggedIn || !Station.WarningVisible) return;
        var alarm = Station.EmergencyWarning ? null : Station.WarningAlarm;
        Station.AcknowledgeCommand.Execute(null);
        if (alarm is not null) ShowCameraProblem(alarm);
    }

    private void ShowCameraProblem(ConnectionAlarm alarm)
    {
        if (!Station.LoggedIn) return;
        if (_cameraAlarms is null)
        {
            _cameraAlarms = new CameraAlarmService(Station);
            _inspection = new Admin.StationViewModel(_cameraAlarms);
            _inspection.InspectionNavigationRequested += NavigateToInspection;
            InspectionView.DataContext = _inspection;
            _inspection.Login();
        }

        _inspection!.OpenProblemCommand.Execute(_cameraAlarms.Select(alarm));
    }

    private void NavigateToInspection(Admin.Models.InspectionNavigationRequest request)
    {
        if (!Station.LoggedIn) return;
        InspectionView.ShowPanel(request.Panel);
        WorkSurface.Visibility = Visibility.Collapsed;
        bool opening = !InspectionScreen.IsVisible;
        InspectionScreen.Visibility = Visibility.Visible;
        if (opening) InspectionBack.Focus();
    }

    private void GoBackFromInspection(object sender, RoutedEventArgs e) => ReturnFromInspection();

    private void ReturnFromInspection()
    {
        InspectionScreen.Visibility = Visibility.Collapsed;
        WorkSurface.Visibility = Visibility.Visible;
        if (Station.LoggedIn) AlarmButton.Focus();
    }

    private void CloseInspection()
    {
        ReturnFromInspection();
        InspectionView.DataContext = null;
        if (_inspection is not null)
        {
            _inspection.InspectionNavigationRequested -= NavigateToInspection;
            _inspection.Dispose();
        }
        _inspection = null;
        _cameraAlarms = null;
    }

    private ServerMonitorWindow GetServerWindow()
    {
        if (_server is null)
        {
            var server = new ServerMonitorWindow(Station.Equipment, Station.Cam3Events, Station.Cam1Events, Station) { Owner = this };
            _server = server;
            server.StatusChanged += Station.SetServerStatus;
            server.WorkerSessionExpired += () =>
            {
                Station.RequireWorkerReauthentication(true);
                Station.SetServerStatus("작업자 재인증 필요 · 같은 지문을 센서에 올려주세요.");
            };
            server.Closed += (_, _) =>
            {
                _serverCleanup = server.SessionEnding;
                _server = null;
                Station.SetServerStatus("미연결");
            };
        }
        return _server;
    }

    private async void OpenServer(object sender, RoutedEventArgs e)
    {
        await _serverCleanup;
        if (_closing) return;
        AdminToggle.IsChecked = false;
        var server = GetServerWindow();
        server.Show();
        if (server.WindowState == WindowState.Minimized) server.WindowState = WindowState.Normal;
        server.Activate();
    }

    private void OpenVideoSettings(object sender, RoutedEventArgs e)
    {
        AdminToggle.IsChecked = false;
        CloseProductHistory();
        new CameraSettingsWindow(Station) { Owner = this }.ShowDialog();
    }
}
