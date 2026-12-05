using System.Diagnostics;
using System.IO;
using System.Text;

namespace VisionCell.Wpf;

internal static class IntegrationPaths
{
    internal static string Root { get; } = FindRoot();
    internal static string InspectionDirectory => Path.Combine(Root, "Inspection");

    private static string FindRoot()
    {
        string? executableDirectory = Environment.ProcessPath is { } executable
            ? Path.GetDirectoryName(executable) : null;
        return FindInspectionRoot(executableDirectory) ?? FindInspectionRoot(AppContext.BaseDirectory)
            ?? executableDirectory ?? AppContext.BaseDirectory;
    }

    private static string? FindInspectionRoot(string? start)
    {
        if (start is null) return null;
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Inspection", "pc_camera.json")))
                return directory.FullName;
        }
        return null;
    }

    internal static ProcessStartInfo InspectionWorker(string mode)
    {
        string worker = Environment.ProcessPath is { } executable &&
            string.Equals(Path.GetFileName(executable), "VisionCell.Wpf.exe", StringComparison.OrdinalIgnoreCase)
            ? executable : Path.Combine(Root, "Windows-x64_CAM3_ServerEvents", "VisionCell.Wpf.exe");
        if (!File.Exists(worker))
            throw new FileNotFoundException("통합 폴더의 CAM 2 검사 프로그램을 찾을 수 없습니다.", worker);
        var start = new ProcessStartInfo(worker)
        {
            WorkingDirectory = InspectionDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(InspectionDirectory);
        return start;
    }
}
