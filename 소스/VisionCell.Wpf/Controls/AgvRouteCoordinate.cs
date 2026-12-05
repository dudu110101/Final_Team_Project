using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace VisionCell.Wpf.Controls;

public sealed class AgvRouteCoordinate : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [PathGeometry geometry, double fraction])
            return DependencyProperty.UnsetValue;

        geometry.GetPointAtFractionLength(Math.Clamp(fraction, 0, 1), out Point point, out _);
        return parameter is "X" ? point.X - 24 : point.Y - 21;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
