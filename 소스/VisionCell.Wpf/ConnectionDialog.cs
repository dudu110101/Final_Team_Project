using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VisionCell.Wpf;

internal static class ConnectionDialog
{
    internal static void Show(Window owner, string title, FrameworkElement content, double width = 1100)
    {
        var dialog = new Window
        {
            Owner = owner, Title = title, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(width, SystemParameters.WorkArea.Width - 40),
            MaxHeight = SystemParameters.WorkArea.Height - 60,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            FontFamily = new FontFamily("Malgun Gothic"), FontSize = 15,
            DataContext = owner.DataContext
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "ConsoleCanvasBrush");
        dialog.SetResourceReference(Window.ForegroundProperty, "ConsoleInkBrush");
        var layout = new StackPanel { Margin = new Thickness(18) };
        layout.Children.Add(new TextBlock { Text = title, FontSize = 24, FontWeight = FontWeights.Bold, Margin = new Thickness(10, 0, 0, 18) });
        layout.Children.Add(content);
        var close = new Button { Content = "닫기", IsCancel = true, MinWidth = 100, Padding = new Thickness(16, 8, 16, 8), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 10, 0) };
        close.Click += (_, _) => dialog.Close();
        layout.Children.Add(close);
        dialog.Content = new ScrollViewer { Content = layout, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        try { dialog.ShowDialog(); }
        finally { layout.Children.Remove(content); }
    }
}
