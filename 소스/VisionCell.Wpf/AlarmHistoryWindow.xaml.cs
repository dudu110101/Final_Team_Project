using System.Windows;
using System.Windows.Input;
using VisionCell.Wpf.Models;

namespace VisionCell.Wpf;

public partial class AlarmHistoryWindow : Window
{
    public AlarmHistoryWindow() => InitializeComponent();

    public ConnectionAlarm? SelectedAlarm => AlarmTable.SelectedItem as ConnectionAlarm;

    private void OpenProblem(object sender, RoutedEventArgs e)
    {
        if (SelectedAlarm is not null) DialogResult = true;
    }

    private void OpenProblemOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || SelectedAlarm is null) return;
        e.Handled = true;
        DialogResult = true;
    }
}
