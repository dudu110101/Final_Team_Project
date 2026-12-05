using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using Teaching.Core;

namespace VisionCell.Supply;

public partial class SupplyMonitor : UserControl
{
    private const int TargetJitterPixels = 3;
    private readonly SupplyHistory history;
    private bool savingHistory, showAll;
    private SupplyTimeline? rendered;
    private int renderedCount = -1;

    public SupplyMonitor() : this(new SupplyHistory()) { }

    internal SupplyMonitor(SupplyHistory history)
    {
        this.history = history;
        InitializeComponent();
        RenderHistory();
    }

    private SupplyTimeline CurrentTimeline => history.Hardware;

    public bool ShowHeader
    {
        get => PageHeader.Visibility == Visibility.Visible;
        set => PageHeader.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }
    private CameraFrame? displayedFrame;
    private DetectedCircle? displayedTarget;
    private bool displayedPriorityTarget;
    internal event Action<CameraFrame, int, int>? GearClicked;

    private void SensorPlane_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (displayedFrame is not { IsFresh: true } frame) return;
        var point = e.GetPosition(SensorPlane);
        if (point.X < 0 || point.Y < 0 || point.X >= frame.Image.PixelWidth || point.Y >= frame.Image.PixelHeight) return;
        GearClicked?.Invoke(frame, (int)point.X, (int)point.Y);
        e.Handled = true;
    }

    internal event Action? CancelPriorityRequested;
    private void CancelPriority_Click(object sender, RoutedEventArgs e) => CancelPriorityRequested?.Invoke();

    internal event RoutedEventHandler? SingleRequested;
    internal event RoutedEventHandler? ContinuousRequested;
    public event RoutedEventHandler? BackRequested;
    internal event RoutedEventHandler? StopRequested;
    internal event RoutedEventHandler? RecoverRequested;
    internal event RoutedEventHandler? ResumeRequested;
    private void Recover_Click(object sender, RoutedEventArgs e) => RecoverRequested?.Invoke(this, e);
    private void Resume_Click(object sender, RoutedEventArgs e) => ResumeRequested?.Invoke(this, e);
    private void Single_Click(object sender, RoutedEventArgs e) => SingleRequested?.Invoke(this, e);
    private void Continuous_Click(object sender, RoutedEventArgs e) => ContinuousRequested?.Invoke(this, e);
    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, e);
    private void Halt_Click(object sender, RoutedEventArgs e) => StopRequested?.Invoke(this, e);

    private void RobotHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var stackButtons = e.NewSize.Width < 310;
        Grid.SetRow(RobotHeaderActions, stackButtons ? 1 : 0);
        Grid.SetColumn(RobotHeaderActions, stackButtons ? 0 : 1);
        Grid.SetColumnSpan(RobotHeaderActions, stackButtons ? 2 : 1);
        RobotHeaderActions.Margin = stackButtons ? new Thickness(0, 0, 0, 2) : new Thickness(0);
    }

    internal void ShowCamera(CameraFrame? frame, string? problem, bool usesStickerCalibration, int? remaining, int? pickable,
        DetectedCircle? target, DetectedCircle? coordinates, bool priorityTarget, bool canCancelPriority)
    {
        var previousFrame = displayedFrame;
        displayedFrame = frame;
        FeedImage.Source = frame?.Image;
        var (label, surface, ink) = frame switch
        {
            null when problem is null => ("연결 대기", "ConsoleBandBrush", "ConsoleMutedBrush"),
            null => ("영상 확인 필요", "ConsoleWarningSurfaceBrush", "ConsoleClockBrush"),
            { CalibrationNotice: Cam1Calibration.MarkersMissing } => (Cam1Calibration.MarkersMissing, "ConsoleWarningSurfaceBrush", "ConsoleClockBrush"),
            { CalibrationNotice: not null } => ("기준점 확인 필요", "ConsoleWarningSurfaceBrush", "ConsoleClockBrush"),
            _ => (usesStickerCalibration ? "기준점 확인됨" : "실시간", "ConsoleRunFillBrush", "ConsoleRunInkBrush"),
        };
        if (LiveLabel.Text != label)
        {
            LiveLabel.Text = label;
            LiveStatus.SetResourceReference(Border.BackgroundProperty, surface);
            LiveLabel.SetResourceReference(TextBlock.ForegroundProperty, ink);
            LiveDot.SetResourceReference(Shape.FillProperty, ink);
        }
        LiveStatus.ToolTip = frame?.CalibrationNotice == Cam1Calibration.MarkersMissing
            ? "기준점이 다시 보이면 자동으로 확인합니다. 영상은 계속 표시합니다."
            : frame?.CalibrationNotice ?? problem;
        NoFeed.Text = problem ?? "카메라 연결 대기";
        NoFeed.Visibility = frame is null ? Visibility.Visible : Visibility.Collapsed;
        Remaining.Text = remaining is not int n ? "—" : pickable is int available && available < n
            ? $"{n}개 중 {available}개 집기 가능" : $"{n}개";
        TargetLabel.Text = priorityTarget ? "우선 집기" : "다음 집기";
        CancelPriority.Visibility = canCancelPriority ? Visibility.Visible : Visibility.Collapsed;
        if (frame is not null && coordinates is { } point)
        {
            PickupCoordinates.Visibility = Visibility.Visible;
            NoPickupTarget.Visibility = Visibility.Collapsed;
            ValueX.Text = point.X.ToString();
            ValueY.Text = point.Y.ToString();
        }
        else
        {
            PickupCoordinates.Visibility = Visibility.Collapsed;
            NoPickupTarget.Visibility = Visibility.Visible;
            NoPickupTarget.Text = remaining.HasValue ? "집기 대상 없음" : "집기 대상 확인 대기";
        }
        if (frame is not null)
        {
            SensorPlane.Width = frame.Image.PixelWidth;
            SensorPlane.Height = frame.Image.PixelHeight;
        }
        TargetFrame.Visibility = TargetTag.Visibility = frame is not null && target.HasValue
            ? Visibility.Visible : Visibility.Collapsed;
        if (frame is null || target is not { } circle)
        {
            displayedTarget = null;
            return;
        }
        if (displayedTarget is { } shown && displayedPriorityTarget == priorityTarget
            && previousFrame is { } previous && previous.Epoch == frame.Epoch && previous.Continuity == frame.Continuity
            && previous.CalibrationContinuity == frame.CalibrationContinuity
            && previous.Image.PixelWidth == frame.Image.PixelWidth && previous.Image.PixelHeight == frame.Image.PixelHeight
            && NearestGearSelector.Distance(shown.X, shown.Y, circle.X, circle.Y) <= TargetJitterPixels * TargetJitterPixels
            && Math.Abs(shown.Radius - circle.Radius) <= TargetJitterPixels)
            circle = shown;
        displayedTarget = circle;
        displayedPriorityTarget = priorityTarget;
        var radius = Math.Max(10, circle.Radius + 5);
        var left = Math.Max(0, circle.X - radius);
        var top = Math.Max(0, circle.Y - radius);
        TargetFrame.Width = Math.Max(1, Math.Min(SensorPlane.Width, circle.X + radius) - left);
        TargetFrame.Height = Math.Max(1, Math.Min(SensorPlane.Height, circle.Y + radius) - top);
        Canvas.SetLeft(TargetFrame, left);
        Canvas.SetTop(TargetFrame, top);
        Canvas.SetLeft(TargetTag, Math.Clamp(circle.X - 30, 0, Math.Max(0, SensorPlane.Width - 65)));
        Canvas.SetTop(TargetTag, top >= 24 ? top - 24 : top + 2);
    }

    internal void ShowOperation(bool? activeContinuous, bool finishing, bool canStart, bool canStop,
        string phase, string? blocker, string sensorStatus, string cylinderStatus,
        bool halted, bool held, bool canRecover, bool canResume, bool lineRunning, bool pausePending)
    {
        var running = activeContinuous.HasValue;
        ContinuousAction.Content = activeContinuous == true ? (finishing ? "종료 예약됨" : "이번 기어까지만") : "연속 공급 시작";
        ContinuousAction.IsEnabled = !lineRunning && (running ? activeContinuous == true && !finishing : canStart);
        SingleAction.IsEnabled = !running && canStart;
        RecoveryActions.Visibility = held || halted ? Visibility.Visible : Visibility.Collapsed;
        SingleAction.Visibility = held || halted ? Visibility.Collapsed : Visibility.Visible;
        RecoverAction.IsEnabled = canRecover;
        ResumeAction.Visibility = held ? Visibility.Visible : Visibility.Collapsed;
        ResumeAction.IsEnabled = canResume;
        ContinuousAction.Visibility = held || halted ? Visibility.Collapsed : Visibility.Visible;
        Halt.IsEnabled = canStop && !pausePending;
        Halt.Content = pausePending ? "정지 예약됨" : held ? "공급 중단" : "공급부 정지";
        var stopped = phase == "정지됨";
        RunStateRow.Visibility = stopped ? Visibility.Collapsed : Visibility.Visible;
        PhaseCaption.Visibility = stopped ? Visibility.Collapsed : Visibility.Visible;
        StopPhaseDot.Visibility = stopped ? Visibility.Visible : Visibility.Collapsed;
        RunState.Text = lineRunning ? "메인 자동 운전 중" : activeContinuous switch { true => "자동 운전 중", false => "1회 공급 중", null => "운전 대기" };
        RunDot.Fill = running ? Brushes.ForestGreen : Brushes.SlateGray;
        var noPickable = phase.Contains("집기 가능 0개", StringComparison.Ordinal);
        Phase.Text = noPickable ? "집기 가능한 기어 대기" : phase;
        Phase.ToolTip = phase;
        ActionHint.Text = phase switch
        {
            _ when pausePending => blocker ?? phase,
            _ when halted && canRecover => "작업대를 확인한 뒤 정지 해제를 누르세요.",
            _ when held && canResume => "다시 진행하려면 이어서 공급을 누르세요.",
            _ when held || halted => blocker ?? "장비의 정지 상태와 응답을 확인하세요.",
            "투입구 감지 대기" => "기어가 감지되면 실린더가 자동으로 작동합니다.",
            "투입구가 비기를 기다리는 중" => "투입구가 비고 실린더가 대기 상태가 되면 출발합니다.",
            "다음 공급 허가 대기" => "다음 공급 허가를 받으면 기어를 집습니다.",
            "기어 대기 중" => "작업대에 기어가 감지되면 집을 대상을 확인합니다.",
            Cam1Calibration.MarkersMissing => "기준점이 다시 보이면 다음 집기 대상을 확인합니다.",
            _ when blocker == Cam1Calibration.MarkersMissing => "기준점이 다시 보이면 공급을 시작할 수 있습니다.",
            _ when noPickable => "집을 수 있는 기어가 감지되면 공급을 계속합니다.",
            "공급 대상 확인 중" or "다음 기어 확인 중" => "카메라에서 다음에 집을 기어를 확인합니다.",
            "선택한 기어 확인 필요" => "영상에서 집을 기어를 다시 선택하세요.",
            _ when finishing => "이번 기어 공급 후 종료합니다.",
            _ when !string.IsNullOrWhiteSpace(blocker) => blocker,
            "집는 중" when running => "기어를 들어 올린 뒤 투입구로 이동합니다.",
            "이동 중" when running => "투입구에 도착하면 기어를 내려놓습니다.",
            "내려놓는 중" when running => "기어를 놓은 뒤 초기 자세로 돌아갑니다.",
            "복귀 중" when running => "팔을 올린 뒤 투입구에 기어가 감지되면 실린더가 작동합니다.",
            "실린더 왕복 중" => "왕복이 끝나면 이번 공급을 완료합니다.",
            "대기 중" or "공급 완료" when canStart => "1회 공급 또는 연속 공급 시작을 누르세요.",
            _ => ""
        };
        ActionHint.Visibility = ActionHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SensorStatus.Text = sensorStatus;
        CylinderStatus.Text = cylinderStatus;
        RenderHistory();
    }

    internal void ObserveReport(SupplyReport report)
    {
        if (report.IsSimulation) return;
        history.Hardware.Add(report);
    }

    private async void SaveHistory_Click(object sender, RoutedEventArgs e)
    {
        if (savingHistory || CurrentTimeline.Rows.Count == 0) return;
        var dialog = new SaveFileDialog
        {
            Title = "CAM1 공급 기록 저장",
            FileName = $"CAM1_공급기록_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            Filter = "CSV 파일 (*.csv)|*.csv",
            DefaultExt = ".csv",
            OverwritePrompt = true,
        };
        var owner = Window.GetWindow(this);
        if (owner is null || dialog.ShowDialog(owner) != true) return;
        var entries = CurrentTimeline.Rows.ToArray();
        savingHistory = true;
        SaveHistoryButton.IsEnabled = false;
        try
        {
            await Task.Run(() => SupplyHistory.WriteCsv(dialog.FileName, entries));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(owner, "CSV를 저장할 수 없습니다. 저장 위치와 파일이 열려 있는지 확인하세요.",
                "CAM1 공급 기록", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            savingHistory = false;
            SaveHistoryButton.IsEnabled = CurrentTimeline.Rows.Count > 0;
        }
    }

    private void History_Click(object sender, RoutedEventArgs e)
    {
        showAll = !showAll;
        rendered = null;
        RenderHistory();
    }

    private void RenderHistory()
    {
        var timeline = CurrentTimeline;
        if (ReferenceEquals(rendered, timeline) && renderedCount == timeline.Rows.Count) return;
        rendered = timeline;
        renderedCount = timeline.Rows.Count;
        HistoryDrawer.Visibility = showAll ? Visibility.Visible : Visibility.Collapsed;
        HistoryToggle.Content = showAll ? "기록 닫기 ×" : "전체 기록 ›";
        Completed.Text = $"{timeline.Completed}개";
        SaveHistoryButton.IsEnabled = !savingHistory && timeline.Rows.Count > 0;
        HistoryTable.ItemsSource = showAll ? timeline.Rows.ToList() : null;
        EmptyHistory.Text = "아직 공급 기록이 없습니다.";
        EmptyHistory.Visibility = timeline.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var last = timeline.Rows.FirstOrDefault(e => e.Step == 2);
        var summary = last is null ? (timeline.Rows.Count == 0 ? EmptyHistory.Text : "첫 공급 결과 대기")
            : $"{last.Time.ToLocalTime():HH:mm:ss} · {last.Result} · {last.DurationText}";
        RecentSupply.Text = summary;
        RecentSupply.ToolTip = RecentSupply.Text;
    }
}
