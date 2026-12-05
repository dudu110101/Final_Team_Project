using System.IO;
using System.Windows;

namespace VisionCell.Wpf.Controls;

internal sealed class ConsoleTheme(ResourceDictionary app, ResourceDictionary inspection)
{
    private static readonly (string Existing, string Palette)[] Aliases =
    [
        ("PageBrush", "Canvas"), ("PanelBrush", "Panel"), ("BarBrush", "Band"),
        ("EdgeBrush", "Line"), ("InkBrush", "Ink"), ("MutedBrush", "Muted"),
        ("AccentBrush", "Focus"), ("SelectedBrush", "Highlight"), ("AmberBrush", "Clock"),
        ("GoodBrush", "Good"), ("BadBrush", "Bad"), ("GoodSurfaceBrush", "RunFill"),
        ("BadSurfaceBrush", "RejectRow"), ("WarningSurfaceBrush", "WarningSurface")
    ];

    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisionCell", "console-theme.txt");
    private ResourceDictionary? _palette;

    public bool Load()
    {
        bool dark = false;
        try { dark = File.Exists(_settingsPath) && File.ReadAllText(_settingsPath).Trim() == "dark"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Apply(dark);
        return dark;
    }

    public void Select(bool dark)
    {
        Apply(dark);
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, dark ? "dark" : "light");
    }

    private void Apply(bool dark)
    {
        var palette = new ResourceDictionary
        {
            Source = new Uri($"/VisionCell.Wpf;component/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative)
        };
        if (_palette is not null) app.MergedDictionaries.Remove(_palette);
        app.MergedDictionaries.Add(palette);
        _palette = palette;
        foreach (var (existing, key) in Aliases)
        {
            var brush = palette[$"Console{key}Brush"];
            app[existing] = brush;
            inspection[existing] = brush;
        }
    }
}
