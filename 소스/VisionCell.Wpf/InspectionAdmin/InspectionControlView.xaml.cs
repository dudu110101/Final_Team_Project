using System.Windows;
using System.Windows.Controls;
using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin;

public partial class InspectionControlView : UserControl
{
    public InspectionControlView() => InitializeComponent();

    public InspectionPanel SelectedPanel => InspectionTabs.SelectedItem == CameraSettingsTab ? InspectionPanel.CameraSettings
        : InspectionTabs.SelectedItem == ResultsTab ? InspectionPanel.Results
        : InspectionTabs.SelectedItem == PerformanceTab ? InspectionPanel.Performance
        : InspectionTabs.SelectedItem == DeveloperTab ? InspectionPanel.Developer : InspectionPanel.DeviceStatus;
    public void ShowPanel(InspectionPanel panel)
    {
        InspectionTabs.SelectedItem = panel switch
        {
            InspectionPanel.CameraSettings => CameraSettingsTab,
            InspectionPanel.Results => ResultsTab,
            InspectionPanel.Performance => PerformanceTab,
            InspectionPanel.Developer => DeveloperTab,
            _ => DeviceStatusTab
        };
    }
    public event Action? ConnectionHistoryRequested;

    private void OpenConnectionHistory(object sender, RoutedEventArgs e)
    {
        ConnectionHistoryRequested?.Invoke();
    }
}
