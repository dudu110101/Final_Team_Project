using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;

namespace ServerManager;

// Two screens: the first line administrator (ADMIN) account, written straight into the database (same password format
// as the server), and fingerprint enrolment for administrator / worker accounts (FingerprintPanel, through the server API).
public sealed class AdminWindow : Window
{
    readonly TextBox username = new() { Text = "admin" };
    readonly PasswordBox password = new() { Padding = new Thickness(8), MaxLength = 128 };
    readonly PasswordBox confirm = new() { Padding = new Thickness(8), MaxLength = 128 };
    readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
    readonly Button submit = new() { Content = "라인 관리자 등록", Margin = new Thickness(0, 18, 0, 0) };
    readonly string dbFile;
    bool working;
    internal readonly Button AccountTab = new() { Content = "관리자 계정", Height = 34, MinWidth = 130 };
    internal readonly Button FingerprintTab = new() { Content = "지문 등록", Height = 34, MinWidth = 130, Margin = new Thickness(8, 0, 0, 0) };
    internal readonly FingerprintPanel Fingerprint;

    public AdminWindow(string databaseFile, Uri server, string fingerprintSettingsFile)
    {
        dbFile = databaseFile;
        Title = "라인 관리자 등록"; Width = 480; Height = 730; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(242, 245, 249));
        FontFamily = new System.Windows.Media.FontFamily("Malgun Gothic");
        submit.Style = (Style)Application.Current.FindResource("BtnPurple");
        submit.Height = 44;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "라인 관리자(ADMIN) 계정을 최초 한 번 등록합니다.", Margin = new Thickness(0, 0, 0, 6) });
        panel.Children.Add(new TextBlock { Text = "DB: " + databaseFile, Foreground = System.Windows.Media.Brushes.Gray, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var (label, control) in new (string, Control)[] { ("계정 이름", username), ("비밀번호 (10~128자)", password), ("비밀번호 확인", confirm) })
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 5) });
            panel.Children.Add(control);
        }
        panel.Children.Add(submit); panel.Children.Add(feedback);
        submit.Click += Submit;

        Fingerprint = new FingerprintPanel(databaseFile, server, fingerprintSettingsFile) { Margin = new Thickness(24, 16, 24, 16) };
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 16, 24, 0) };
        tabs.Children.Add(AccountTab); tabs.Children.Add(FingerprintTab);
        DockPanel.SetDock(tabs, Dock.Top);
        var pages = new Grid();
        pages.Children.Add(panel);
        pages.Children.Add(Fingerprint);
        var layout = new DockPanel();
        layout.Children.Add(tabs);
        layout.Children.Add(new ScrollViewer { Content = pages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;

        void ShowPage(bool fingerprint)
        {
            if (working || Fingerprint.Busy) return;
            panel.Visibility = fingerprint ? Visibility.Collapsed : Visibility.Visible;
            Fingerprint.Visibility = fingerprint ? Visibility.Visible : Visibility.Collapsed;
            var plain = (Style)Application.Current.FindResource(typeof(Button));
            var selected = (Style)Application.Current.FindResource("BtnBlue");
            AccountTab.Style = fingerprint ? plain : selected;
            FingerprintTab.Style = fingerprint ? selected : plain;
            if (fingerprint) Fingerprint.Reload();
        }
        AccountTab.Click += (_, _) => ShowPage(false);
        FingerprintTab.Click += (_, _) => ShowPage(true);
        ShowPage(HasAdmin(databaseFile));     // 관리자 계정이 이미 있으면 지문 등록 화면부터 보여 줍니다.

        bool closeAfterEnrolment = false;
        Fingerprint.Finished += () => { if (closeAfterEnrolment) Dispatcher.BeginInvoke(Close); };
        Closing += (_, e) =>
        {
            if (working) e.Cancel = true;
            else if (Fingerprint.Busy) { e.Cancel = true; closeAfterEnrolment = true; Fingerprint.Cancel(); }   // 센서 대기를 멈춘 뒤 닫습니다.
        };
    }

    static bool HasAdmin(string databaseFile)
    {
        try
        {
            if (!File.Exists(databaseFile)) return false;
            var cs = new SqliteConnectionStringBuilder { DataSource = databaseFile, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 2, Pooling = false }.ToString();
            using var con = new SqliteConnection(cs);
            con.Open();
            using var c = con.CreateCommand();
            c.CommandText = "SELECT count(*) FROM users WHERE role='ADMIN' AND is_active=1";
            return Convert.ToInt64(c.ExecuteScalar()) > 0;
        }
        catch (SqliteException) { return false; }
    }

    // pbkdf2_sha256$600000$<salt hex>$<digest hex>  (identical to the server)
    static string Hash(string pw)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var digest = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pw), salt, 600000, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2_sha256$600000${Convert.ToHexString(salt).ToLowerInvariant()}${Convert.ToHexString(digest).ToLowerInvariant()}";
    }

    async void Submit(object sender, RoutedEventArgs e)
    {
        string name = username.Text.Trim(), pw = password.Password;
        if (pw.Length < 10 || pw != confirm.Password || name.Length < 1 || name.Length > 80)
        { feedback.Text = "계정 이름(1~80자)과 10자 이상의 일치하는 비밀번호를 입력하세요."; return; }
        working = true; submit.IsEnabled = false;
        try
        {
            string result = await Task.Run(() =>
            {
                if (!File.Exists(dbFile)) return "DB 파일이 없습니다: " + dbFile;
                string encoded = Hash(pw);
                var cs = new SqliteConnectionStringBuilder { DataSource = dbFile, Mode = SqliteOpenMode.ReadWrite, DefaultTimeout = 5, Pooling = false }.ToString();
                using var con = new SqliteConnection(cs);
                con.Open();
                using (var c = con.CreateCommand()) { c.CommandText = "BEGIN IMMEDIATE"; c.ExecuteNonQuery(); }
                try
                {
                    using (var c = con.CreateCommand())
                    {
                        c.CommandText = "SELECT count(*) FROM users WHERE role='ADMIN' AND is_active=1";
                        if (Convert.ToInt64(c.ExecuteScalar()) > 0) throw new InvalidOperationException("EXISTS");
                    }
                    using (var c = con.CreateCommand())
                    {
                        c.CommandText = "INSERT INTO users(user_id,username,password_hash,role) VALUES ($i,$u,$h,'ADMIN')";
                        c.Parameters.AddWithValue("$i", "ADMIN-" + Guid.NewGuid().ToString("N"));
                        c.Parameters.AddWithValue("$u", name);
                        c.Parameters.AddWithValue("$h", encoded);
                        c.ExecuteNonQuery();
                    }
                    using (var c = con.CreateCommand()) { c.CommandText = "COMMIT"; c.ExecuteNonQuery(); }
                    return "OK";
                }
                catch
                {
                    using var c = con.CreateCommand(); c.CommandText = "ROLLBACK"; try { c.ExecuteNonQuery(); } catch { }
                    throw;
                }
            });
            feedback.Text = result == "OK" ? "라인 관리자 등록이 완료됐습니다." : result;
        }
        catch (InvalidOperationException ex) when (ex.Message == "EXISTS")
        { feedback.Text = "관리자 계정이 이미 있습니다. 로그인 후 사용자 관리 API를 이용하세요."; }
        catch (SqliteException ex)
        { feedback.Text = ex.SqliteErrorCode == 19 ? "같은 계정 이름이 이미 있습니다." : "등록 실패: " + ex.Message; }
        catch (Exception ex) { feedback.Text = "등록 실패: " + ex.Message; }
        finally { password.Clear(); confirm.Clear(); working = false; submit.IsEnabled = true; }
    }
}
