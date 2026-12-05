using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace VisionCell.Wpf;

public partial class Cam2Screen : UserControl
{
    private WebView2CompositionControl? _browser;
    private StationViewModel? _station;
    private bool _browserExited;
    private bool _browserReady;

    public Cam2Screen() => InitializeComponent();

    private void OpenRejectServoSettings(object sender, RoutedEventArgs e)
    {
        if (DataContext is not StationViewModel station) return;
        var current = station.RejectSettings;
        var host = new TextBox { Text = current.Host, Margin = new Thickness(0, 4, 0, 10) };
        var key = new PasswordBox { Margin = new Thickness(0, 4, 0, 10) };
        var delay = new TextBox { Text = current.DelayMs.ToString(), Margin = new Thickness(0, 4, 0, 10) };
        var status = new TextBlock { Text = station.RejectServoStatus, TextWrapping = TextWrapping.Wrap };
        var save = new Button { Content = "저장", IsDefault = true, Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 10, 0, 0) };
        var probe = new Button { Content = "연결 확인", Padding = save.Padding, Margin = save.Margin };
        var form = new StackPanel { Margin = new Thickness(16) };
        form.Children.Add(new TextBlock { Text = $"배출 파이 Wi-Fi IP (TCP {RejectPiConnection.PortNumber})" });
        form.Children.Add(host);
        form.Children.Add(new TextBlock { Text = current.SharedKey() is null
            ? "파이 공유 키 (16자 이상)" : "파이 공유 키 (저장됨 · 변경 시 입력)" });
        form.Children.Add(key);
        form.Children.Add(new TextBlock { Text = "판정 후 배출 지연 (ms)" });
        form.Children.Add(delay);
        form.Children.Add(status);
        form.Children.Add(probe);
        form.Children.Add(save);
        var window = new Window
        {
            Title = "CAM2 배출 설정", Owner = Window.GetWindow(this), Width = 350,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Content = form
        };

        using var closed = new CancellationTokenSource();
        window.Closed += (_, _) => closed.Cancel();
        probe.Click += async (_, _) =>
        {
            probe.IsEnabled = save.IsEnabled = false;
            try
            {
                var settings = station.PrepareRejectSettings(host.Text, key.Password, current.DelayMs);
                if (settings.Host.Length == 0) throw new ArgumentException("파이의 Wi-Fi IP를 입력하세요.");
                status.Text = "배출 파이 연결 확인 중";
                var token = closed.Token;
                status.Text = await Task.Run(() => RejectPiConnection.Probe(settings, token), token);
            }
            catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
            catch (Exception error) when (RejectServoRun.IsLinkError(error)) { status.Text = error.Message; }
            finally { probe.IsEnabled = save.IsEnabled = true; }
        };
        save.Click += (_, _) =>
        {
            if (!int.TryParse(delay.Text, out int delayMs))
            {
                status.Text = "배출 지연을 정수(ms)로 입력하세요.";
                return;
            }
            try
            {
                station.ConfigureRejectServo(host.Text, key.Password, delayMs);
                window.DialogResult = true;
            }
            catch (Exception error) when (RejectServoRun.IsLinkError(error))
            {
                status.Text = error.Message;
            }
        };
        window.ShowDialog();
    }


    private void OpenHeightCameraSettings(object sender, RoutedEventArgs e)
    {
        if (DataContext is not StationViewModel station) return;
        new HeightCameraSettingsWindow(station.Cam2) { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private void OpenHeightPreview(object sender, RoutedEventArgs e)
    {
        if (!HeightPreviewExpand.IsEnabled) return;
        HeightPreviewOverlay.Visibility = Visibility.Visible;
        HeightPreviewClose.Focus();
    }

    private void CloseHeightPreview(object sender, RoutedEventArgs e)
    {
        HeightPreviewOverlay.Visibility = Visibility.Collapsed;
        HeightPreviewExpand.Focus();
    }

    private void HeightPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseHeightPreview(sender, e);
    }

    private async void AttachBrowser(object sender, RoutedEventArgs e)
    {
        if (_browser is not null || DataContext is not StationViewModel station) return;
        _station = station;
        station.PropertyChanged += StationChanged;
        station.Cam2.PropertyChanged += SessionChanged;
        station.Cam2.Height.SetPreviewVisible(true);
        RefreshResults();
        var browser = new WebView2CompositionControl
        {
            CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "WebView2")
            },
            Visibility = Visibility.Hidden
        };
        _browser = browser;
        _browserExited = false;
        _browserReady = false;
        BrowserHost.Children.Add(browser);
        ShowSessionNotice();
        try
        {
            await browser.EnsureCoreWebView2Async();
            if (_browser != browser) return;
            browser.CoreWebView2.ProcessFailed += (_, args) =>
            {
                if (_browser != browser ||
                    args.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited) return;
                _browserExited = true;
                browser.Visibility = Visibility.Hidden;
                BrowserNotice.Text = "검사 화면이 종료되었습니다. 뒤로 간 뒤 CAM 2를 다시 열어 주세요.";
                BrowserPlaceholder.Visibility = Visibility.Visible;
            };
            ApplyTheme();
            ulong? inspectionNavigation = null;
            ulong? inspectionContent = null;
            browser.NavigationStarting += (_, args) =>
            {
                if (station.Cam2.Address is not { } address ||
                    !Uri.TryCreate(args.Uri, UriKind.Absolute, out var target) ||
                    target.GetLeftPart(UriPartial.Authority) != address.GetLeftPart(UriPartial.Authority))
                {
                    args.Cancel = true;
                    return;
                }
                inspectionNavigation = args.NavigationId;
            };
            // The MJPEG image stays open and can keep full-page navigation pending.
            browser.CoreWebView2.ContentLoading += (_, args) =>
            {
                if (_browser != browser || _browserExited || station.Cam2.Address is null ||
                    args.NavigationId != inspectionNavigation || args.IsErrorPage) return;
                inspectionContent = args.NavigationId;
                browser.Visibility = Visibility.Visible;
                BrowserPlaceholder.Visibility = Visibility.Collapsed;
            };
            browser.NavigationCompleted += (_, args) =>
            {
                if (_browser != browser || _browserExited || station.Cam2.Address is null ||
                    args.NavigationId != inspectionNavigation || args.NavigationId == inspectionContent ||
                    args.IsSuccess) return;
                browser.Visibility = Visibility.Hidden;
                BrowserPlaceholder.Visibility = Visibility.Visible;
                BrowserNotice.Text = $"검사 화면 연결을 확인하세요. ({args.WebErrorStatus})";
            };
            _browserReady = true;
            NavigateWhenReady();
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or InvalidOperationException
                                   or System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException)
        {
            if (_browser != browser) return;
            BrowserNotice.Text = ex is WebView2RuntimeNotFoundException
                ? "Microsoft Edge WebView2 Runtime을 설치한 뒤 화면을 다시 여세요."
                : $"검사 화면을 열 수 없습니다.\n{ex.Message}";
        }
    }

    private void StationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StationViewModel.Cam2DarkTheme)) ApplyTheme();
        else if (e.PropertyName == nameof(StationViewModel.Filter)) RefreshResults();
    }

    private void ApplyTheme()
    {
        if (!_browserExited && _browser?.CoreWebView2 is { } core)
            core.Profile.PreferredColorScheme = _station?.Cam2DarkTheme == true
                ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
    }

    private void SessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Cam2Session.RecentInspections)) RefreshResults();
        else if (e.PropertyName == nameof(Cam2Session.Address)) NavigateWhenReady();
        else if (e.PropertyName == nameof(Cam2Session.Status) && _station?.Cam2.Address is null)
            ShowSessionNotice();
    }

    private void RefreshResults()
    {
        if (_station is not { } station) return;
        var history = station.Cam2.RecentInspections;
        LatestResult.DataContext = history.FirstOrDefault();
        var rows = history
            .Where(result => station.Filter == "전체" || result.Verdict == station.Filter)
            .Take(4).ToArray();
        Results.ItemsSource = rows;
        EmptyHistory.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyHistory.Text = history.Count == 0 ? "이번 실행의 검사 결과를 기다리는 중입니다." : "조건에 맞는 검사 결과가 없습니다.";
    }

    private void NavigateWhenReady()
    {
        if (!_browserReady || _browserExited || _station?.Cam2.Address is not { } address)
        {
            ShowSessionNotice();
            return;
        }
        _browser?.CoreWebView2.Navigate(address.AbsoluteUri);
    }

    private void ShowSessionNotice()
    {
        if (_browser is not null) _browser.Visibility = Visibility.Hidden;
        BrowserNotice.Text = _station?.Cam2.Address is not null
            ? "검사 화면 연결 중"
            : _station?.Cam2.Detail ?? "검사 프로그램 준비 중";
        BrowserPlaceholder.Visibility = Visibility.Visible;
    }

    private void DetachBrowser(object sender, RoutedEventArgs e)
    {
        HeightPreviewOverlay.Visibility = Visibility.Collapsed;
        if (_station is not null)
        {
            _station.PropertyChanged -= StationChanged;
            _station.Cam2.PropertyChanged -= SessionChanged;
            _station.Cam2.Height.SetPreviewVisible(false);
            _station = null;
        }
        if (_browser is not { } browser) return;
        _browser = null;
        BrowserHost.Children.Remove(browser);
        browser.Dispose();
    }
}
