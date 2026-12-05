using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace VisionCell.Wpf;

public partial class SupplyPanel : UserControl
{
    private SupplyController? controller;

    private readonly bool connectionOnly;

    public SupplyPanel() : this(false) { }

    public SupplyPanel(bool connectionOnly)
    {
        this.connectionOnly = connectionOnly;
        InitializeComponent();
        if (!connectionOnly) return;
        SettingsToggle.IsChecked = true;
        ConnectionLayout.RowDefinitions[1].Height = new GridLength(0);
        StationHost.Visibility = PreparationNotice.Visibility = Visibility.Collapsed;
    }

    private async void PanelLoaded(object sender, RoutedEventArgs e) => await AttachAsync();
    private async void ControllerChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsLoaded) await AttachAsync();
    }
    private void PanelUnloaded(object sender, RoutedEventArgs e) => Detach();

    private async Task AttachAsync()
    {
        Detach();
        controller = DataContext as SupplyController;
        if (controller is null) return;
        controller.PropertyChanged += SupplyChanged;
        Token.Password = controller.TokenForEndpoint;
        ShowStation();
        await HandleAsync(controller, controller.LoadAsync);
    }

    private void Detach()
    {
        if (controller is not null) controller.PropertyChanged -= SupplyChanged;
        controller = null;
        StationHost.Children.Clear();
        Token.Clear();
    }

    private void SupplyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SupplyController.View)) ShowStation();
        if (e.PropertyName == nameof(SupplyController.TokenForEndpoint) && controller is not null)
            Token.Password = controller.TokenForEndpoint;
    }

    private void ShowStation()
    {
        if (connectionOnly) return;
        StationHost.Children.Clear();
        if (controller?.View is not { } view) return;
        if (view.Parent is Panel oldHost) oldHost.Children.Remove(view);
        StationHost.Children.Add(view);
    }

    private async void Connect(object sender, RoutedEventArgs e)
    {
        if (controller is not { } supply) return;
        var token = Token.Password;
        if (token.Length == 0)
        {
            SettingsToggle.IsChecked = true;
            Token.Focus();
            return;
        }
        await HandleAsync(supply, () => supply.ConnectAsync(token));
        if (controller == supply) SettingsToggle.IsChecked = !supply.SessionOpen;
    }
    private async void Disconnect(object sender, RoutedEventArgs e)
    {
        if (controller is { } supply) await HandleAsync(supply, supply.DisconnectAsync);
    }
    private async void Reload(object sender, RoutedEventArgs e)
    {
        if (controller is { } supply) await HandleAsync(supply, supply.LoadAsync);
    }
    private async void ChooseTeaching(object sender, RoutedEventArgs e)
    {
        if (controller is not { CanChooseTeaching: true } supply) return;
        var dialog = new OpenFileDialog
        {
            Title = "CAM1 티칭 파일 선택",
            Filter = "티칭 JSON (*.json)|*.json",
            CheckFileExists = true,
            FileName = System.IO.Path.GetFileName(supply.TeachingFile)
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await HandleAsync(supply, () => supply.SelectTeachingAsync(dialog.FileName));
    }
    private void Grant(object sender, RoutedEventArgs e) => controller?.GrantNextGear();
    private static async Task HandleAsync(SupplyController supply, Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { supply.Report(ex.Message, warning: true); }
    }
}
