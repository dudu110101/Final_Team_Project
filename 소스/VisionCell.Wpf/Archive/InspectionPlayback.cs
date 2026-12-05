using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VisionCell.Wpf.Archive;

internal sealed class InspectionPlayback : Window
{
    public InspectionPlayback(HistoryRow row, string file)
    {
        Title = "검사 영상 · " + row.Product;
        base.Width = 760.0;
        base.Height = 520.0;
        base.MinWidth = 480.0;
        base.MinHeight = 340.0;
        base.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        base.FontFamily = new FontFamily("Malgun Gothic");
        UseLayoutRounding = SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SetResourceReference(Control.BackgroundProperty, "PageBrush");
        SetResourceReference(Control.ForegroundProperty, "InkBrush");
        DockPanel dockPanel = new DockPanel
        {
            Margin = new Thickness(12.0)
        };
        TextBlock element = new TextBlock
        {
            Text = row.Product,
            FontSize = 17.0,
            Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
        };
        DockPanel.SetDock(element, Dock.Top);
        dockPanel.Children.Add(element);
        DockPanel dockPanel2 = new DockPanel
        {
            Margin = new Thickness(0.0, 8.0, 0.0, 0.0)
        };
        Button button = new Button
        {
            Content = "다시 재생",
            Padding = new Thickness(12.0, 3.0, 12.0, 3.0)
        };
        Button button2 = new Button
        {
            Content = "닫기",
            IsCancel = true,
            Margin = new Thickness(5.0, 0.0, 0.0, 0.0),
            Padding = new Thickness(12.0, 3.0, 12.0, 3.0)
        };
        DockPanel.SetDock(button2, Dock.Right);
        dockPanel2.Children.Add(button2);
        DockPanel.SetDock(button, Dock.Right);
        dockPanel2.Children.Add(button);
        TextBlock status = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center
        };
        dockPanel2.Children.Add(status);
        DockPanel.SetDock(dockPanel2, Dock.Bottom);
        dockPanel.Children.Add(dockPanel2);
        MediaElement media = new MediaElement
        {
            Source = new Uri(file),
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Close
        };
        media.MediaFailed += delegate
        {
            status.Text = "영상을 재생할 수 없습니다.";
        };
        base.Loaded += delegate
        {
            media.Play();
        };
        base.Closed += delegate
        {
            media.Close();
        };
        button.Click += delegate
        {
            media.Position = TimeSpan.Zero;
            media.Play();
        };
        dockPanel.Children.Add(media);
        Content = dockPanel;
    }
}
