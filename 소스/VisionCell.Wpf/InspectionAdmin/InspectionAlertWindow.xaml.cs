using System.Windows;
using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin;

public partial class InspectionAlertWindow : Window
{
    public event Action? ProblemRequested;
    public InspectionAlertWindow(InspectionFaultNotice notice)
    {
        InitializeComponent();
        DataContext = notice;
    }
    public void UpdateNotice(InspectionFaultNotice notice) => DataContext = notice;
    private void Dismiss(object sender, RoutedEventArgs e) => Close();
    private void OpenProblem(object sender, RoutedEventArgs e)
    {
        ProblemRequested?.Invoke();
        Close();
    }
}
