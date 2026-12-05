namespace VisionCell.Wpf.Archive;

internal sealed record PendingDay(string Day, long Last, long Excel, long Pdf, long Revision = 0);
