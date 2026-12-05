using System.Windows;
using System.Windows.Media;

namespace VisionCell.Wpf.Controls;

/// <summary>지정한 비율과 나머지를 두 가지 색으로 그리는 원형 차트입니다.</summary>
public sealed class RingGauge : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(RingGauge),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ArcBrushProperty = DependencyProperty.Register(
        nameof(ArcBrush), typeof(Brush), typeof(RingGauge),
        new FrameworkPropertyMetadata(Brushes.LightGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public static readonly DependencyProperty RemainderBrushProperty = DependencyProperty.Register(
        nameof(RemainderBrush), typeof(Brush), typeof(RingGauge),
        new FrameworkPropertyMetadata(Brushes.DimGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush RemainderBrush { get => (Brush)GetValue(RemainderBrushProperty); set => SetValue(RemainderBrushProperty, value); }
    public Brush ArcBrush { get => (Brush)GetValue(ArcBrushProperty); set => SetValue(ArcBrushProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        double width = size * 0.1, radius = (size - width) / 2;
        Point center = new(ActualWidth / 2, ActualHeight / 2);
        dc.DrawEllipse(null, new Pen(RemainderBrush, width), center, radius, radius);
        double fraction = Math.Clamp(Value / 100, 0, 1);
        if (fraction <= 0) return;
        Pen pen = new(ArcBrush, width);
        if (fraction >= 1) { dc.DrawEllipse(null, pen, center, radius, radius); return; }
        double angle = fraction * Math.Tau - Math.PI / 2;
        Point end = new(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));
        StreamGeometry arc = new();
        using (StreamGeometryContext ctx = arc.Open())
        {
            ctx.BeginFigure(new Point(center.X, center.Y - radius), false, false);
            ctx.ArcTo(end, new Size(radius, radius), 0, fraction > 0.5, SweepDirection.Clockwise, true, false);
        }
        dc.DrawGeometry(null, pen, arc);
    }
}
