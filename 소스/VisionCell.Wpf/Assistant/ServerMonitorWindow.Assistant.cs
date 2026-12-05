using VisionCell.Wpf.Assistant;

namespace VisionCell.Wpf;

public partial class ServerMonitorWindow
{
    // Null rows from a malformed server list are dropped here so the assistant never dereferences them.
    internal AssistantServerSession? GetAssistantSession() => SessionClient is { } client
        ? new(client, _cursor, _events.Where(row => row is not null).ToArray(),
            (Errors.ItemsSource as ServerError[] ?? []).Where(row => row is not null).ToArray(), Errors.ItemsSource is ServerError[]) : null;
}
