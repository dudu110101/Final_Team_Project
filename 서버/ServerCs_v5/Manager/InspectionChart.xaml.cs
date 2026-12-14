using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerManager;

public partial class InspectionChart : UserControl
{
    public InspectionChart() => InitializeComponent();

    public void UpdateCounts(long total, long ok, long ng, long pending, long failed)
    {
        TotalCountText.Text = $"{total:N0} 개";
        NormalCountText.Text = $"{ok:N0} 개";
        DefectCountText.Text = $"{ng:N0} 개";
        OtherCountText.Text = $"검사 중 {pending:N0} · 검사 실패 {failed:N0}";
        double completed = (double)ok + ng;
        Gauge.NormalCount = ok;
        Gauge.DefectCount = ng;
        NormalRateText.Text = completed > 0 ? $"{ok / completed:P1}" : "—";
        DefectRateText.Text = completed > 0 ? $"{ng / completed:P1}" : "—";
        GaugeLabel.Text = completed > 0 ? "판정 비율" : "집계 대기";
        ChartScopeText.Text = completed > 0 ? "비율은 정상 + 불량 완료 건 기준" : "정상·불량 판정이 저장되면 표시됩니다";
        Opacity = 1;
        ToolTip = $"전체 기간 검사 회차 기준\n정상 {ok:N0} / 불량 {ng:N0}\n검사 중·실패는 비율 계산에서 제외합니다.";
    }

    public void RefreshTheme() => Gauge.InvalidateVisual();

    public void ShowUnavailable()
    {
        TotalCountText.Text = NormalCountText.Text = DefectCountText.Text = "—";
        NormalRateText.Text = DefectRateText.Text = "—";
        OtherCountText.Text = "검사 중 — · 검사 실패 —";
        Gauge.NormalCount = Gauge.DefectCount = 0;
        GaugeLabel.Text = "확인 필요";
        ChartScopeText.Text = "DB 조회가 복구되면 자동 갱신됩니다";
        ToolTip = "DB 집계 조회 실패";
        Opacity = 0.6;
    }
}

public sealed class DonutGauge : FrameworkElement
{
    public static readonly DependencyProperty NormalCountProperty = DependencyProperty.Register(
        nameof(NormalCount), typeof(long), typeof(DonutGauge), new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty DefectCountProperty = DependencyProperty.Register(
        nameof(DefectCount), typeof(long), typeof(DonutGauge), new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));
    public long NormalCount { get => (long)GetValue(NormalCountProperty); set => SetValue(NormalCountProperty, value); }
    public long DefectCount { get => (long)GetValue(DefectCountProperty); set => SetValue(DefectCountProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        double radius = Math.Max(0, Math.Min(ActualWidth, ActualHeight) / 2 - 6);
        if (radius == 0) return;
        Color track = Application.Current.TryFindResource("TrackColor") is Color tc ? tc : Color.FromRgb(227, 232, 238);   // follows the light / dark mode
        dc.DrawEllipse(null, new Pen(new SolidColorBrush(track), 9), center, radius, radius);
        double ok = Math.Max(0, NormalCount), ng = Math.Max(0, DefectCount), total = ok + ng;
        if (total == 0) return;
        double normalFraction = ok / total;
        Arc(dc, center, radius, -90, normalFraction, Color.FromRgb(46, 125, 50));
        Arc(dc, center, radius, -90 + normalFraction * 360, ng / total, Color.FromRgb(211, 47, 63));
    }

    static void Arc(DrawingContext dc, Point center, double radius, double startDegrees, double fraction, Color color)
    {
        if (fraction <= 0) return;
        var pen = new Pen(new SolidColorBrush(color), 9);
        if (fraction >= 1) { dc.DrawEllipse(null, pen, center, radius, radius); return; }
        Point At(double degrees)
        {
            double radians = degrees * Math.PI / 180;
            return new Point(center.X + radius * Math.Cos(radians), center.Y + radius * Math.Sin(radians));
        }
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(At(startDegrees), false, false);
            path.ArcTo(At(startDegrees + fraction * 360), new Size(radius, radius), 0,
                fraction > 0.5, SweepDirection.Clockwise, true, false);
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }
}
