using System;
using System.Globalization;
using System.Windows.Data;

namespace VisionCell.Wpf.Archive;

public sealed class ConsoleFormat : IValueConverter
{
    public static ConsoleFormat Channel { get; } = new ConsoleFormat();

    public static ConsoleFormat Clock { get; } = new ConsoleFormat();

    public object Convert(object value, Type type, object parameter, CultureInfo culture)
    {
        if (this == Channel)
        {
            return value?.ToString()?.Replace(" ", "") ?? "";
        }
        if (!DateTime.TryParse(value as string, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var result))
        {
            return "";
        }
        return (parameter as string) switch
        {
            "date" => (object)result.ToString("yyyy년 M월 d일", CultureInfo.InvariantCulture),
            "period" => (result.Hour < 12) ? "오전" : "오후",
            _ => result.ToString("hh:mm", CultureInfo.InvariantCulture),
        };
    }

    public object ConvertBack(object value, Type type, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}
