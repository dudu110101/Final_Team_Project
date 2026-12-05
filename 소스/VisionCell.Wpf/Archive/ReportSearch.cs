using System.Collections.Generic;

namespace VisionCell.Wpf.Archive;

internal sealed record ReportSearch(List<HistoryRow> Rows, List<ReportFile> Files, List<string> Errors);
