namespace VisionCell.Wpf.Archive;

// Only examine the known release containers. The worker looks up a capture by
// its exact folder in each installation, without walking the photo directories.
internal sealed class CaptureLocations(string inspectionDirectory)
{
    private string[] previous = [];
    private DateTime nextRefresh;

    internal IEnumerable<string> ForUpperCamera()
    {
        yield return inspectionDirectory;
        var inspection = new DirectoryInfo(inspectionDirectory);
        if (!inspection.Name.Equals("Inspection", StringComparison.OrdinalIgnoreCase) ||
            inspection.Parent?.Parent is not { } container) yield break;
        if (DateTime.UtcNow >= nextRefresh)
        {
            if (container.Name == "이전버전" && container.Parent?.Name == "VisionCell_보관" &&
                container.Parent.Parent is { } deployment) container = deployment;
            string archived = Path.Combine(container.FullName, "VisionCell_보관", "이전버전");
            previous = Releases(container.FullName).Concat(Releases(archived))
                .Where(directory => !directory.Equals(inspection.FullName, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            nextRefresh = DateTime.UtcNow.AddMinutes(1);
        }
        foreach (string directory in previous) yield return directory;
    }

    private static string[] Releases(string container)
    {
        try
        {
            return Directory.Exists(container) ? Directory.GetDirectories(container, "VisionCell_*")
                .OrderByDescending(directory => directory, StringComparer.OrdinalIgnoreCase)
                .Select(directory => Path.Combine(directory, "Inspection"))
                .Where(Directory.Exists).ToArray() : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }
}
