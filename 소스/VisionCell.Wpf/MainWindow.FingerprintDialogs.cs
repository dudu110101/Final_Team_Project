using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace VisionCell.Wpf;

public partial class MainWindow
{
    private void ShowAdminSensorSettings()
    {
        if (_closing || Station.WorkerLoginPending) return;
        if (_fingerprintSettings.Address is not { } address)
        {
            MessageBox.Show(this, "중앙 서버 주소를 확인하세요.", "관리자 설정", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var panel = new StackPanel { Margin = new Thickness(10, 0, 10, 0) };
        var username = new TextBox { MinHeight = 32, Padding = new Thickness(6, 4, 6, 4) };
        var password = new PasswordBox { MinHeight = 32, Padding = new Thickness(6, 4, 6, 4) };
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
        var login = new Button { Content = "관리자 인증", IsDefault = true, MinHeight = 36, Margin = new Thickness(0, 14, 0, 0) };
        AddField(panel, "관리자 아이디", username);
        AddField(panel, "비밀번호", password);
        panel.Children.Add(login);
        panel.Children.Add(result);
        bool authorized = false;

        AdminToggle.IsChecked = false;
        using var dialogLifetime = CancellationTokenSource.CreateLinkedTokenSource(_loginLifetime.Token);
        login.Click += async (_, _) =>
        {
            if (username.Text.Trim().Length == 0 || password.Password.Length == 0)
            {
                result.Text = "아이디와 비밀번호를 입력하세요.";
                return;
            }
            login.IsEnabled = false;
            result.Text = "관리자 계정을 확인하고 있습니다.";
            try
            {
                bool admin = await WorkerAccount.ConfirmAdministratorAsync(address, username.Text.Trim(), password.Password, dialogLifetime.Token);
                if (_closing || dialogLifetime.IsCancellationRequested) return;
                if (!admin) { result.Text = "관리자 계정으로 인증해주세요."; return; }
                authorized = true;
                Window.GetWindow(panel)?.Close();
            }
            catch (Exception ex) when (WorkerAccount.IsExpected(ex))
            {
                if (!dialogLifetime.IsCancellationRequested) result.Text = WorkerAccount.Explain(ex, finger: false);
            }
            finally { password.Clear(); login.IsEnabled = true; }
        };
        panel.Loaded += (_, _) => username.Focus();
        ConnectionDialog.Show(this, "관리자 설정", panel, 460);
        dialogLifetime.Cancel();
        if (authorized && !_closing) ShowFingerprintSettings();
    }

    private void ShowFingerprintSettings()
    {
        var current = _fingerprintSettings;
        var panel = new StackPanel { Margin = new Thickness(10, 0, 10, 0) };
        var server = new TextBox { Text = current.Server, MinHeight = 32, Padding = new Thickness(6, 4, 6, 4) };
        var port = new ComboBox { IsEditable = true, MinHeight = 32 };
        var device = new TextBox { Text = current.DeviceId, MinHeight = 32, Padding = new Thickness(6, 4, 6, 4) };
        var secret = new PasswordBox { MinHeight = 32, Padding = new Thickness(6, 4, 6, 4) };
        var state = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
        var save = new Button { Content = "저장하고 연결", MinHeight = 36, Margin = new Thickness(0, 14, 0, 0) };
        try { port.ItemsSource = FpLink.PortNames(); }
        catch (Win32Exception ex) { state.Text = "COM 포트 목록을 읽지 못했습니다. " + ex.Message; }
        port.Text = current.Port;
        AddField(panel, "중앙 서버 주소", server);
        AddField(panel, "지문 보드 COM 포트 (지문 보드만 선택하세요)", port);
        AddField(panel, "서버에 등록한 센서 장치 ID", device);
        AddField(panel, FingerprintSettings.LooksLikeSecret(current.Secret()) ? "장치 비밀값 (바꿀 때만 입력)"
            : "장치 비밀값 (초기 설정에서 발급받은 43자)", secret);
        panel.Children.Add(save);
        panel.Children.Add(state);

        void ShowState() => state.Text = "현재 상태 · " + _fingerprint.Message;
        void SensorChanged() => OnUi(ShowState);
        save.Click += async (_, _) =>
        {
            if (FingerprintSettings.ParseAddress(server.Text) is not { } address)
            {
                state.Text = "서버 주소를 http://IP:포트 형식으로 입력하세요.";
                return;
            }
            string id = device.Text.Trim(), com = port.Text.Trim(), typed = secret.Password.Trim();
            string? effective = typed.Length > 0 ? typed : _fingerprintSettings.Secret();
            if (id.Length == 0)
            {
                state.Text = "센서 장치 ID를 입력하세요.";
                return;
            }
            // 포트를 비워 저장하면(센서 사용 중지) 비밀값은 검사하지 않습니다.
            if ((typed.Length > 0 || com.Length > 0) && !FingerprintSettings.LooksLikeSecret(effective))
            {
                state.Text = "저장하지 않았습니다. 장치 비밀값은 초기 설정에서 발급받은 43자 값입니다" +
                    (typed.Length > 0 ? $" (입력한 값 {typed.Length}자)." : ". 다시 입력하세요.");
                return;
            }

            save.IsEnabled = false;
            string note = "저장했습니다.";
            try
            {
                if (com.Length > 0)
                {
                    state.Text = "서버와 비밀값을 확인하는 중입니다.";
                    var check = await CheckSecretAsync(address, id, effective!);
                    if (check == false)
                    {
                        state.Text = "저장하지 않았습니다. " + new DeviceSecretException().Message;
                        return;
                    }
                    note = check == true ? "저장했습니다. 서버의 장치 비밀값과 일치합니다."
                        : "저장했습니다. 장치 인증은 다음 지문 로그인 때 확인합니다.";
                }
                var next = new FingerprintSettings(address.AbsoluteUri, com, id,
                    typed.Length > 0 ? FingerprintSettings.Protect(typed) : _fingerprintSettings.ProtectedSecret);
                next.Save();
                _fingerprintSettings = next;
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
                or System.Security.Cryptography.CryptographicException)
            {
                state.Text = "설정을 저장하지 못했습니다. " + ex.Message;
                return;
            }
            finally { save.IsEnabled = true; }
            secret.Clear();
            state.Text = note;
            if (!_closing) _fingerprint.Start(_fingerprintSettings.Port);
        };
        ShowState();
        _fingerprint.StateChanged += SensorChanged;
        try { ConnectionDialog.Show(this, "지문센서 설정", panel, 520); }
        finally { _fingerprint.StateChanged -= SensorChanged; }
        if (!Station.LoggedIn) ShowSensorState();
    }

    // 같은 서버에 작업자로 로그인해 있을 때만 확인할 수 있습니다. 확인하지 못하면 null.
    private async Task<bool?> CheckSecretAsync(Uri address, string deviceId, string secret)
    {
        if (_server?.SessionClient is not { } client || _server.Session?.Role != "OPERATOR" ||
            client.ServerAddress != address.AbsoluteUri) return null;
        try
        {
            await client.FingerprintSlotAsync(deviceId, secret, null, _loginLifetime.Token);
            return true;
        }
        catch (DeviceSecretException) { return false; }
        catch (Exception ex) when (WorkerAccount.IsExpected(ex)) { return null; }
    }

    private static void AddField(Panel panel, string label, Control field)
    {
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 9, 0, 3) });
        System.Windows.Automation.AutomationProperties.SetName(field, label);
        panel.Children.Add(field);
    }
}
