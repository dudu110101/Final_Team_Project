namespace VisionCell.Wpf.Assistant;

internal sealed class AssistantJournalWatch(string cam1Folder, string cam3Folder) : IDisposable
{
    private readonly JournalFolder cam1 = new(cam1Folder, AssistantDevice.Cam1);
    private readonly JournalFolder cam3 = new(cam3Folder, AssistantDevice.Cam3);

    internal AssistantRecord[] ReadNewIncidents(DateTimeOffset loginAt, CancellationToken token) =>
        [.. cam1.Read(loginAt, token), .. cam3.Read(loginAt, token)];

    public void Dispose()
    {
        cam1.Dispose();
        cam3.Dispose();
    }

    private sealed class JournalFolder(string path, AssistantDevice device) : IDisposable
    {
        private const string Pattern = "*.event.json";
        private const int MaxChanges = 2048;
        private readonly string root = Path.GetFullPath(path);
        private readonly string sent = Path.Combine(Path.GetFullPath(path), "sent");
        private readonly object gate = new();
        private HashSet<string> changed = new(StringComparer.OrdinalIgnoreCase);
        private FileSystemWatcher? watcher;
        private bool rescan = true, restart, disposed;

        internal List<AssistantRecord> Read(DateTimeOffset loginAt, CancellationToken token)
        {
            HashSet<string> changes;
            bool scan;
            lock (gate)
            {
                if (disposed) return [];
                if (restart)
                {
                    watcher?.Dispose();
                    watcher = null;
                    restart = false;
                    rescan = true;
                }
                if (watcher is null && !Start()) return [];
                changes = changed;
                changed = new(StringComparer.OrdinalIgnoreCase);
                scan = rescan;
                rescan = false;
            }

            var rows = new List<AssistantRecord>();
            if (scan)
            {
                Scan(root);
                Scan(sent);
            }
            foreach (var file in changes) ReadFile(file);
            return rows;

            void Scan(string directory)
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(directory, Pattern))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!changes.Contains(file) && AssistantSources.MayContainRecentRecord(file, loginAt) &&
                            File.GetLastWriteTimeUtc(file) >= loginAt.UtcDateTime) ReadFile(file);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            void ReadFile(string file)
            {
                token.ThrowIfCancellationRequested();
                if (Path.GetFileName(file).StartsWith("latest-", StringComparison.OrdinalIgnoreCase)) return;
                var folder = Path.GetDirectoryName(file);
                if (!string.Equals(folder, root, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(folder, sent, StringComparison.OrdinalIgnoreCase)) return;
                var source = string.Equals(folder, sent, StringComparison.OrdinalIgnoreCase) ? RecordSource.PcSent : RecordSource.PcPending;
                try
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (AssistantRecords.ReadPc(device, stream, source) is { IsIncident: true, OccurredAt: not null } row)
                        rows.Add(row);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
            }
        }

        private bool Start()
        {
            if (!Directory.Exists(root)) return false;
            var next = new FileSystemWatcher(root, Pattern)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                InternalBufferSize = 32 * 1024
            };
            next.Created += FileChanged;
            next.Changed += FileChanged;
            next.Renamed += FileChanged;
            next.Error += (_, e) =>
            {
                lock (gate)
                {
                    if (disposed || !ReferenceEquals(watcher, next)) return;
                    rescan = true;
                    restart |= e.GetException() is not InternalBufferOverflowException;
                }
            };
            try
            {
                next.EnableRaisingEvents = true;
                watcher = next;
                rescan = true;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                next.Dispose();
                return false;
            }
        }

        private void FileChanged(object sender, FileSystemEventArgs e)
        {
            var folder = Path.GetDirectoryName(e.FullPath);
            if (!string.Equals(folder, root, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(folder, sent, StringComparison.OrdinalIgnoreCase)) return;
            if (e.Name is { } name && Path.GetFileName(name).StartsWith("latest-", StringComparison.OrdinalIgnoreCase)) return;
            lock (gate)
            {
                if (disposed || !ReferenceEquals(watcher, sender)) return;
                if (changed.Count < MaxChanges) changed.Add(e.FullPath);
                else rescan = true;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                watcher?.Dispose();
                watcher = null;
                changed.Clear();
            }
        }
    }
}
