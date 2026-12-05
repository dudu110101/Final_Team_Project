using System.Windows;

namespace VisionCell.Wpf.Assistant;

// Wide one-page view of a daily report answer. Read-only; it only displays and copies the report.
public partial class AssistantReportWindow : Window
{
    private readonly AssistantTurn turn;

    internal AssistantReportWindow(AssistantTurn turn)
    {
        this.turn = turn;
        InitializeComponent();
        DataContext = turn;
    }

    private void CopyText(object sender, RoutedEventArgs e) => AssistantPanel.Copy(turn);

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
