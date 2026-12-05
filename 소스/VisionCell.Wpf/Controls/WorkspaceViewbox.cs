using System.Windows;
using System.Windows.Controls;

namespace VisionCell.Wpf.Controls;

/// <summary>1280×720 단말의 배율을 기준으로 남는 폭 또는 높이는 내부 Grid에 배분합니다.</summary>
public sealed class WorkspaceViewbox : Viewbox
{
    protected override Size MeasureOverride(Size available)
    {
        if (Child is FrameworkElement workspace && available.Width > 0 && available.Height > 0
            && double.IsFinite(available.Width) && double.IsFinite(available.Height))
        {
            double scale = Math.Min(available.Width / 1280, available.Height / 720);
            workspace.Width = available.Width / scale;
            workspace.Height = available.Height / scale;
        }
        return base.MeasureOverride(available);
    }
}
