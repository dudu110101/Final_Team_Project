using System;

namespace VisionCell.Wpf.Archive;

internal sealed record ReportFile(string Path, DateTime Day, long Length, long Modified);
