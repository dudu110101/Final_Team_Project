using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using VisionCell.Wpf;
using VisionCell.Wpf.Models;

internal static class Agv1Checks
{
    internal static void Run()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckDetailScreen(); }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Expect(thread.Join(TimeSpan.FromSeconds(20)), "The AGV detail screen did not load.");
        if (failure is not null) throw failure;
    }

    private static void CheckDetailScreen()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string dictionary in new[] { "Theme", "Screens/Equipment", "Themes/ConsoleInputs",
            "Screens/LiveVideo", "Screens/Agv", "Screens/Login", "Screens/Monitor", "Screens/CameraDetail", "Themes/Light" })
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"/VisionCell.Wpf;component/{dictionary}.xaml", UriKind.Relative) });
        }

        var station = new StationViewModel();
        var content = new ContentPresenter
        {
            Content = station,
            ContentTemplate = (DataTemplate)app.Resources["LoginScreen"]
        };
        var window = new Window
        {
            Content = content, DataContext = station, ShowActivated = false, ShowInTaskbar = false,
            Left = -5000, Top = -5000, Width = 1280, Height = 760, WindowStyle = WindowStyle.None
        };
        try
        {
            window.Show();
            Layout(window);
            Expect(!station.LoggedIn && !station.CanOperateEquipment &&
                FindVisibleButton(window, "데모 로그인") is null && FindVisibleButton(window, "관리자 설정") is not null,
                "Startup must wait for the fingerprint sensor and keep its maintenance settings available.");
            Expect(!station.Footer.Contains("모의") && new[] { "AGV 1", "AGV 2", "CAM1", "CAM2", "CAM3" }
                .All(device => station.Footer.Contains(device + " 미연결")),
                "The login footer must report disconnected hardware before any real readings.");
            Console.WriteLine("PASS: fingerprint-only login screen and offline status for both AGVs and all cameras.");
            CheckConnectionPanels(station, "AGV 1 · ESP-01", "AGV 2 · 라즈베리 파이");
            content.ContentTemplate = (DataTemplate)app.Resources["AgvDetailScreen"];
            OpenVehicle(station, 0);
            Layout(window);
            var start = FindVisibleButton(window, "AGV 1 시작");
            CheckConnectionPanels(station, "AGV 1 · ESP-01");
            var stop = FindVisibleButton(window, "AGV 1 일시정지");
            Expect(start is { IsEnabled: false } && stop is { IsEnabled: false } &&
                FindVisibleButton(window, "AGV 1 연결") is not null,
                "Disconnected AGV 1 must show the connection control and disable movement.");
            var first = station.Fleet[0];
            Expect(!first.ShowAgv1Marker && !first.ShowOverviewMarker && first.LastUpdate == "—" &&
                !first.IsRunning && first.History.Count == 0 && first.Position == "—",
                "Disconnected AGV 1 must wait for a vehicle report.");
            station.SetAgv1DriveCommand.Execute(DriveState.Running);
            Expect(!first.IsRunning && first.History.Count == 0, "A start request without equipment must leave AGV 1 idle.");
            Console.WriteLine("PASS: disconnected AGV 1 detail and drive controls.");

            OpenVehicle(station, 1);
            Layout(window);
            CheckConnectionPanels(station, "AGV 2 · 라즈베리 파이");
            Expect(FindVisibleButton(window, "AGV 2 연결") is not null &&
                FindVisibleButton(window, "AGV 2 시작") is { IsEnabled: false } &&
                FindVisibleButton(window, "AGV 1 시작") is null,
                "Disconnected AGV 2 must show its connection control and disable start.");
            Console.WriteLine("PASS: existing AGV 2 detail controls.");
        }
        finally
        {
            window.Close();
            app.Shutdown();
        }
    }

    private static void OpenVehicle(StationViewModel station, int index)
    {
        // Select the actual detail view without starting the device login flow.
        typeof(StationViewModel).GetField("_location", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(station, new Location(Screen.Agvs));
        station.OpenAgvCommand.Execute(station.Fleet[index]);
    }

    private static void CheckConnectionPanels(StationViewModel station, params string[] headings)
    {
        var grid = MainWindow.BuildAgvConnectionPanels(station);
        var panels = grid.Children.Cast<StackPanel>().ToArray();
        Expect(panels.Length == headings.Length, "Unexpected vehicle count in the connection dialog.");
        Expect(grid.ColumnDefinitions.Count == (panels.Length == 1 ? 1 : 3), "Unexpected empty connection column.");
        for (int i = 0; i < panels.Length; i++)
        {
            var controls = panels[i].Children;
            Expect(Grid.GetColumn(panels[i]) == 2 * i, "Vehicle panel placed in the wrong column.");
            Expect(controls[0] is TextBlock title && title.Text == headings[i], "Unexpected vehicle heading.");
            bool esp = headings[i].Contains("ESP-01", StringComparison.Ordinal);
            Expect(controls.OfType<PasswordBox>().Count() == (esp ? 0 : 1), "Incorrect connection token field.");
            // An empty address exercises the real save handler without saving or contacting equipment.
            controls.OfType<TextBox>().First().Text = "";
            controls.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            string result = controls.OfType<TextBlock>().Last().Text;
            Expect(result.StartsWith(esp ? "ESP-01 IP" : "라파 IP", StringComparison.Ordinal),
                "Save did not use the selected vehicle's address validation.");
        }
        Console.WriteLine("PASS: connection fields and save target for " + string.Join(", ", headings));
    }

    private static void Layout(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        window.UpdateLayout();
    }

    private static Button? FindVisibleButton(DependencyObject root, string label)
    {
        if (root is Button { IsVisible: true, Content: string text } button && text.Contains(label, StringComparison.Ordinal)) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindVisibleButton(VisualTreeHelper.GetChild(root, i), label);
            if (found is not null) return found;
        }
        return null;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
