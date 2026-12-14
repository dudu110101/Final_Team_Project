using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Data.Sqlite;

namespace ServerManager;

// '라인 관리자 등록' 창의 [지문 등록] 화면.
internal sealed class FingerprintPanel : StackPanel
{
    private sealed record Saved(string Port, string Sensor);

    private readonly string _dbFile, _settingsFile;
    private readonly Uri _server;
    internal readonly ComboBox Account = new() { Padding = new Thickness(8, 6, 8, 6) };
    internal readonly ComboBox Sensor = new() { Padding = new Thickness(8, 6, 8, 6) };
    internal readonly ComboBox Port = new() { Padding = new Thickness(8, 6, 8, 6), IsEditable = true };
    internal readonly TextBox AdminName = new() { Text = "admin" };
    internal readonly PasswordBox AdminPassword = new() { Padding = new Thickness(8), MaxLength = 128 };
    internal readonly Button Start = new() { Content = "지문 등록 시작", Height = 44 };
    internal readonly Button Remove = new() { Content = "지문 삭제", Height = 44, MinWidth = 120, Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
    internal Func<string, bool> Confirm;      // 삭제 전 확인 창
    internal readonly TextBlock Status = new()
    { TextWrapping = TextWrapping.Wrap, FontSize = 15, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 12, 0, 0), MinHeight = 66 };
    private readonly Button _refresh = new() { Content = "새로고침", Margin = new Thickness(8, 0, 0, 0) };
    private CancellationTokenSource? _running;
    private bool _loading;

    internal bool Busy => _running is not null;
    internal event Action? Finished;

    internal FingerprintPanel(string dbFile, Uri server, string settingsFile)
    {
        _dbFile = dbFile;
        _server = server;
        _settingsFile = settingsFile;
        Start.Style = (Style)Application.Current.FindResource("BtnBlue");
        Remove.Style = (Style)Application.Current.FindResource("BtnRed");
        Confirm = question => MessageBox.Show(Window.GetWindow(this)!, question, "지문 삭제",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

        Children.Add(new TextBlock
        {
            Text = "지문센서를 이 PC에 꽂고 등록합니다. 등록한 뒤 같은 센서를 작업자 PC에 옮겨 꽂으면 지문으로 로그인할 수 있습니다.",
            TextWrapping = TextWrapping.Wrap
        });
        Add("계정 (지문을 등록하거나 삭제할 계정)", Account);
        Add("지문센서 장치 ID", Sensor);
        var portRow = new DockPanel();
        DockPanel.SetDock(_refresh, Dock.Right);
        portRow.Children.Add(_refresh);
        portRow.Children.Add(Port);
        Add("지문 보드 COM 포트 (로드셀 등 다른 보드의 포트는 고르지 마세요)", portRow);
        Add("승인 · 라인 관리자 계정 이름", AdminName);
        Add("라인 관리자 비밀번호", AdminPassword);
        var actions = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(Remove, Dock.Right);
        actions.Children.Add(Remove);
        actions.Children.Add(Start);
        Children.Add(actions);
        Children.Add(Status);

        Sensor.SelectionChanged += (_, _) => { if (!_loading) LoadAccounts(); };
        _refresh.Click += (_, _) => Reload();
        Start.Click += async (_, _) => await ToggleAsync();
        Remove.Click += async (_, _) => await RemoveAsync();
        Account.SelectionChanged += (_, _) => UpdateRemove();
    }

    private void Add(string label, FrameworkElement field)
    {
        Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 9, 0, 4) });
        System.Windows.Automation.AutomationProperties.SetName(field, label);
        Children.Add(field);
    }

    internal void Reload()
    {
        if (Busy) return;
        Saved? saved = null;
        try { if (File.Exists(_settingsFile)) saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(_settingsFile)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

        string port = Port.Text.Trim().Length > 0 ? Port.Text.Trim() : saved?.Port ?? "";
        try { Port.ItemsSource = FpLink.PortNames(); }
        catch (Win32Exception ex) { Status.Text = "COM 포트 목록을 읽지 못했습니다. " + ex.Message; }
        Port.Text = port;      // 포트는 자동으로 고르지 않습니다(다른 장비 보드를 건드리지 않도록).

        _loading = true;
        try
        {
            string? current = Sensor.SelectedItem as string ?? saved?.Sensor;
            var sensors = FingerprintEnrollment.ReadSensors(_dbFile);
            Sensor.ItemsSource = sensors;
            Sensor.SelectedItem = current is not null && sensors.Contains(current) ? current : sensors.FirstOrDefault();
            if (sensors.Count == 0) Status.Text = "등록된 지문센서 장치가 없습니다. 서버 폴더의 지문_초기설정.cmd를 먼저 실행하세요.";
        }
        catch (Exception ex) when (ex is EnrollmentException or SqliteException) { Status.Text = ex.Message; }
        finally { _loading = false; }
        LoadAccounts();
    }

    private void LoadAccounts()
    {
        string? selected = (Account.SelectedItem as FingerprintAccount)?.UserId;
        try
        {
            var accounts = Sensor.SelectedItem is string sensor ? FingerprintEnrollment.ReadAccounts(_dbFile, sensor) : new();
            Account.ItemsSource = accounts;
            Account.SelectedItem = accounts.FirstOrDefault(account => account.UserId == selected) ?? accounts.FirstOrDefault();
        }
        catch (Exception ex) when (ex is EnrollmentException or SqliteException) { Status.Text = ex.Message; }
    }

    internal void Cancel() => _running?.Cancel();

    private async Task ToggleAsync()
    {
        if (_running is not null) { _running.Cancel(); Start.IsEnabled = false; return; }
        string port = Port.Text.Trim(), admin = AdminName.Text.Trim(), password = AdminPassword.Password;
        if (Account.SelectedItem is not FingerprintAccount account || Sensor.SelectedItem is not string sensor)
        { Status.Text = "등록할 계정과 지문센서 장치를 선택하세요."; return; }
        if (port.Length == 0) { Status.Text = "지문 보드의 COM 포트를 선택하세요."; return; }
        if (admin.Length == 0 || password.Length == 0) { Status.Text = "라인 관리자 계정 이름과 비밀번호를 입력하세요."; return; }

        await RunBusyAsync(port, sensor, cancellable: true, (progress, token) =>
            FingerprintEnrollment.RunAsync(_server, _dbFile, admin, password, account, sensor, port, progress, token));
    }

    private async Task RemoveAsync()
    {
        if (Busy) return;
        string port = Port.Text.Trim(), admin = AdminName.Text.Trim(), password = AdminPassword.Password;
        if (Account.SelectedItem is not FingerprintAccount account || Sensor.SelectedItem is not string sensor) return;
        if (admin.Length == 0 || password.Length == 0) { Status.Text = "라인 관리자 계정 이름과 비밀번호를 입력하세요."; return; }
        if (!Confirm($"{account.Username} 계정의 지문 등록을 삭제할까요?\n\n" +
            "이 지문으로는 로그인할 수 없게 되고, 이 계정으로 로그인해 있는 PC의 서버 연결도 끊깁니다.")) return;

        await RunBusyAsync(port, sensor, cancellable: false, (progress, token) =>
            FingerprintEnrollment.DeleteAsync(_server, _dbFile, admin, password, account, sensor, port, progress, token));
    }

    private async Task RunBusyAsync(string port, string sensor, bool cancellable,
        Func<Action<string>, CancellationToken, Task<string>> work)
    {
        try { File.WriteAllText(_settingsFile, JsonSerializer.Serialize(new Saved(port, sensor))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        _running = new CancellationTokenSource();
        if (cancellable) Start.Content = "취소";
        else Start.IsEnabled = false;
        SetInputs(false);
        Status.ClearValue(TextBlock.ForegroundProperty);
        try
        {
            Status.Text = await work(text => Dispatcher.BeginInvoke(() => { if (Busy) Status.Text = text; }), _running.Token);
            Status.Foreground = new SolidColorBrush(Color.FromRgb(46, 125, 50));
            AdminPassword.Clear();
        }
        catch (EnrollmentException ex)
        {
            Status.Text = ex.Message;
            Status.Foreground = new SolidColorBrush(Color.FromRgb(200, 45, 55));
        }
        catch (Exception ex)
        {
            Status.Text = "작업 실패: " + ex.Message;
            Status.Foreground = new SolidColorBrush(Color.FromRgb(200, 45, 55));
        }
        finally
        {
            var done = _running;
            _running = null;       // 이후에 도착한 진행 문구가 결과를 덮지 않습니다.
            done?.Dispose();
            Start.Content = "지문 등록 시작";
            Start.IsEnabled = true;
            SetInputs(true);
            LoadAccounts();
            Finished?.Invoke();
        }
    }

    private void SetInputs(bool enabled)
    {
        Account.IsEnabled = Sensor.IsEnabled = Port.IsEnabled = _refresh.IsEnabled = AdminName.IsEnabled = AdminPassword.IsEnabled = enabled;
        UpdateRemove();
    }

    // 지문이 등록된 계정을 골랐을 때만 삭제할 수 있습니다.
    private void UpdateRemove() => Remove.IsEnabled = !Busy &&
        Account.SelectedItem is FingerprintAccount { } account && (account.Slot is not null || account.OtherSensor is not null);
}
