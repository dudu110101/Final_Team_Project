using System.Windows;
using VisionCell.InspectionAdmin.Models;

namespace VisionCell.InspectionAdmin;

/// <summary>다른 WPF에서 관리자 창·오류 알림을 재사용하는 접점. 호스트의 인증과 통신을 소유하지 않습니다.</summary>
public sealed class InspectionWindowCoordinator : IDisposable
{
    private readonly Window _owner;
    private readonly StationViewModel _station;
    private readonly bool _showFaultAlerts;
    private bool _disposed;
    public event Action<Window>? ConnectionHistoryRequested;
    public InspectionControlWindow? ActiveInspectionWindow { get; private set; }
    public InspectionAlertWindow? ActiveFaultAlert { get; private set; }

    public InspectionWindowCoordinator(Window owner, StationViewModel station, bool showFaultAlerts = true)
    {
        _owner = owner; _station = station; _showFaultAlerts = showFaultAlerts;
        station.InspectionNavigationRequested += Navigate;
        station.EquipmentFaultDetected += Alert;
        owner.Closed += OwnerClosed;
    }

    public void ShowPanel(InspectionPanel panel = InspectionPanel.DeviceStatus)
    {
        _owner.Dispatcher.VerifyAccess();
        if (_disposed || !_owner.IsLoaded || !_station.LoggedIn) return;
        if (ActiveInspectionWindow == null)
        {
            ActiveInspectionWindow = new InspectionControlWindow { Owner = _owner, DataContext = _station,
                Opacity = _owner.Opacity, ShowActivated = _owner.Opacity > 0 };
            if (ConnectionHistoryRequested is { } openHistory)
                ActiveInspectionWindow.ConnectionHistoryRequested += openHistory;
            ActiveInspectionWindow.Closed += (_, _) => ActiveInspectionWindow = null;
            ActiveInspectionWindow.Show();
        }
        ActiveInspectionWindow.ShowPanel(panel);
        if (ActiveInspectionWindow.WindowState == WindowState.Minimized) ActiveInspectionWindow.WindowState = WindowState.Normal;
        ActiveInspectionWindow.Activate();
    }

    /// <summary>기존 WPF 경고창의 확인 버튼에서 호출합니다. 문제 기록은 등록한 서비스가 제공합니다.</summary>
    public void ShowProblem(long? alarmId = null)
    {
        _owner.Dispatcher.VerifyAccess();
        if (_disposed) return;
        var alarm = alarmId == null ? null : _station.InspectionAlarms.FirstOrDefault(a => a.Id == alarmId);
        if (alarm != null) _station.SelectedAlarm = alarm;
        ShowPanel(InspectionPanel.DeviceStatus);
    }

    private void Navigate(InspectionNavigationRequest request) => ShowPanel(request.Panel);
    private void Alert(InspectionAlarm alarm)
    {
        if (_disposed || !_showFaultAlerts || !_owner.IsLoaded || !_station.LoggedIn) return;
        var notice = InspectionPresentation.Describe(alarm);
        if (ActiveFaultAlert != null) { ActiveFaultAlert.UpdateNotice(notice); return; }
        ActiveFaultAlert = new InspectionAlertWindow(notice) { Owner = _owner, Opacity = _owner.Opacity, ShowActivated = _owner.Opacity > 0 };
        ActiveFaultAlert.ProblemRequested += () =>
        {
            if (ActiveFaultAlert?.DataContext is InspectionFaultNotice current) ShowProblem(current.AlarmId);
        };
        ActiveFaultAlert.Closed += (_, _) => ActiveFaultAlert = null;
        ActiveFaultAlert.Show();
    }

    public void CloseWindows() { ActiveFaultAlert?.Close(); ActiveInspectionWindow?.Close(); }
    private void OwnerClosed(object? sender, EventArgs e) => Dispose();
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _station.InspectionNavigationRequested -= Navigate;
        _station.EquipmentFaultDetected -= Alert;
        _owner.Closed -= OwnerClosed;
        CloseWindows();
    }
}
