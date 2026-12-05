using System.Windows;
using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin;

public partial class InspectionControlWindow : Window
{
    public InspectionControlWindow()
    {
        InitializeComponent();
        InspectionView.ConnectionHistoryRequested += OpenConnectionHistory;
        Width = Math.Min(1160, SystemParameters.WorkArea.Width);
        Height = Math.Min(850, SystemParameters.WorkArea.Height);
    }
    public InspectionPanel SelectedPanel => InspectionView.SelectedPanel;
    public void ShowPanel(InspectionPanel panel) => InspectionView.ShowPanel(panel);

    public event Action<Window>? ConnectionHistoryRequested;

    private void OpenConnectionHistory()
    {
        if (ConnectionHistoryRequested is { } openHistory) openHistory(this);
        else new AlarmHistoryWindow { Owner = this, DataContext = DataContext }.ShowDialog();
    }
}
