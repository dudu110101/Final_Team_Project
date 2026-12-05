using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VisionCell.Wpf.Archive;

namespace VisionCell.Wpf.Assistant;

internal sealed record AssistantLive(DateTimeOffset Now, EquipmentObservation[] Equipment, AssistantRecord[] Records,
    (string Code, string Id)[] Cam1Alarms, bool LineRunning, bool Emergency, bool Agv2Connected, string? Agv2DeviceId,
    bool Agv2HistoryRead = false, long Agv2Revision = 0, long CameraRevision = 0, AssistantRecord[]? ActiveCameraAlarms = null);

internal sealed record AssistantServerSession(CentralServerClient Client, long Cursor, ProcessEvent[] Events,
    ServerError[] Errors, bool HasSnapshot = true);

internal sealed class AssistantSources(string archiveRoot, string cam1Folder, string cam2Folder, string cam3Folder)
{
    internal static DateTimeOffset Since(DateTimeOffset now)
    {
        var today = new DateTimeOffset(now.LocalDateTime.Date, TimeZoneInfo.Local.GetUtcOffset(now.LocalDateTime.Date));
        return today < now.AddHours(-2) ? today : now.AddHours(-2);
    }

    internal async Task<AssistantSnapshot> ReadAsync(AssistantLive live, AssistantServerSession? session,
        bool readArchive, CancellationToken token, bool readDetails = false, DateTimeOffset? incidentTime = null,
        AssistantDevice[]? devices = null)
    {
        var since = Since(live.Now);
        if (incidentTime is { } at && at.AddMinutes(-5) < since) since = at.AddMinutes(-5);
        var pcTask = Task.Run(() => ReadPc(since, live.Now, readArchive, devices, token), token);
        var serverTask = ReadServerAsync(session, live.Agv2DeviceId, live.Now,
            readDetails && AssistantFacts.Includes(devices, AssistantDevice.Server), token);
        await Task.WhenAll(pcTask, serverTask).ConfigureAwait(false);
        var pc = await pcTask.ConfigureAwait(false);
        var server = await serverTask.ConfigureAwait(false);
        var records = AssistantSnapshot.Merge(pc.Records.Concat(live.Records).Concat(server.Records)).ToList();
        var resolvedLocally = records.Where(row => row.Device == AssistantDevice.Cam1 && row.Kind == "ALARM_RESOLVED")
            .ToDictionary(row => row.Identity, row => row.OccurredAt);
        for (int i = 0; i < records.Count; i++)
        {
            var row = records[i];
            if (row is { Device: AssistantDevice.Cam1, Kind: "ALARM_OPENED", Incident: not null } &&
                resolvedLocally.TryGetValue((row with { Kind = "ALARM_RESOLVED" }).Identity, out var resolved))
                records[i] = row with { Active = false, ResolvedAt = row.ResolvedAt ?? resolved };
        }
        foreach (var alarm in live.Cam1Alarms)
        {
            int index = records.FindIndex(row => row.Kind == "ALARM_OPENED" && row.Incident == alarm.Id);
            if (index >= 0) records[index] = records[index] with { Active = true };
            else records.Add(new(AssistantDevice.Cam1, "ALARM_OPENED", "FAILED", RecordSource.PcState,
                null, alarm.Id, Error: alarm.Code, Incident: alarm.Id, Active: true));
        }
        var limits = pc.Limits.Concat(server.Limits).ToList();
        int undated = records.Count(row => AssistantFacts.Includes(devices, row.Device) &&
            row.OccurredAt is null && row.ReceivedAt >= since && row.ReceivedAt <= live.Now);
        if (undated > 0) limits.Add($"발생 시각 미확인 기록 {undated}건은 발생 시각 기준 집계에서 제외했습니다.");
        return new(live.Now, since, live.Equipment, records.ToArray(), pc.Archive,
            server.Inspections, limits.ToArray(), pc.JournalRead | AssistantPcRead.Line |
                (live.Agv2HistoryRead ? AssistantPcRead.Agv2 : AssistantPcRead.None), pc.ArchiveRead,
            server.Read, server.Received, server.DeviceNotes, server.Details, server.SupplyRead);
    }

    internal AssistantJournalWatch WatchJournals() => new(cam1Folder, cam3Folder);

    private sealed record PcData(AssistantRecord[] Records, ArchivedInspection[] Archive, string[] Limits,
        AssistantPcRead JournalRead, bool ArchiveRead);

    private PcData ReadPc(DateTimeOffset since, DateTimeOffset now, bool readArchive, AssistantDevice[]? devices, CancellationToken token)
    {
        var rows = new List<AssistantRecord>();
        var limits = new List<string>();
        var journalRead = AssistantPcRead.None;
        if (AssistantFacts.Includes(devices, AssistantDevice.Cam1) && ReadFolder(cam1Folder, AssistantDevice.Cam1))
            journalRead |= AssistantPcRead.Cam1;
        if (AssistantFacts.Includes(devices, AssistantDevice.Cam3) && ReadFolder(cam3Folder, AssistantDevice.Cam3))
            journalRead |= AssistantPcRead.Cam3;
        if (AssistantFacts.Includes(devices, AssistantDevice.Cam2) && ReadFolder(cam2Folder, AssistantDevice.Cam2))
            journalRead |= AssistantPcRead.Cam2;
        ArchivedInspection[] archive = [];
        bool archiveRead = false;
        if (readArchive)
        {
            try
            {
                var saved = new ArchiveStore(archiveRoot).ReadMetadata(since.LocalDateTime.Date, now.LocalDateTime.Date);
                archive = saved.Select(row => new ArchivedInspection(new DateTimeOffset(new DateTime(row.Ticks, DateTimeKind.Local)),
                    row.Key, AssistantRecordText.Verdict(row.Verdict), row.AppearanceFailed, row.HeightFailed))
                    .Where(row => row.Time >= since && row.Time <= now).ToArray();
                archiveRead = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or JsonException or ArgumentException)
            { limits.Add("PC 검사 SQLite 조회 불가"); }
        }
        return new(rows.ToArray(), archive, limits.ToArray(), journalRead, archiveRead);

        bool ReadFolder(string path, AssistantDevice device)
        {
            int skipped = 0;
            bool available = true;
            // Read the pending folder first so records that move to sent during the scan are still visible.
            Read(path, RecordSource.PcPending);
            Read(Path.Combine(path, "sent"), RecordSource.PcSent);
            if (!available) limits.Add($"{AssistantLabels.Device(device)} PC 작업 기록 일부 또는 전체 조회 불가");
            if (skipped > 0) limits.Add($"{AssistantLabels.Device(device)} PC 작업 기록 중 읽을 수 없는 항목 {skipped}건 제외");
            return available && skipped == 0;

            void Read(string directory, RecordSource source)
            {
                try
                {
                    foreach (string file in Directory.EnumerateFiles(directory, "*.event.json"))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!MayContainRecentRecord(file, since)) continue;
                        try
                        {
                            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            if (AssistantRecords.ReadPc(device, stream, source) is not { } row) continue;
                            if (row is { Kind: "CAM2_FINAL", OrderTime: null })
                                row = row with { ReceivedAt = File.GetLastWriteTimeUtc(file) };
                            if (row.OrderTime is { } time && time >= since && time <= now) rows.Add(row);
                        }
                        catch (FileNotFoundException) { }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { skipped++; }
                    }
                }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { available = false; }
            }
        }
    }

    internal static bool MayContainRecentRecord(string path, DateTimeOffset since)
    {
        var name = Path.GetFileName(path).AsSpan();
        // The first filename field is the PC write time. It is only an enumeration filter.
        return name.Length <= 19 || name[19] != '-' || !long.TryParse(name[..19], NumberStyles.None,
            CultureInfo.InvariantCulture, out long ticks) || ticks >= since.AddMinutes(-1).UtcTicks;
    }

    private sealed record ServerData(bool Read, DateTimeOffset? Received, AssistantRecord[] Records,
        AssistantInspection[] Inspections, string[] DeviceNotes, string[] Limits, AssistantInspectionDetail[]? Details = null,
        bool SupplyRead = false);

    private static async Task<ServerData> ReadServerAsync(AssistantServerSession? session, string? agv2,
        DateTimeOffset asOf, bool readDetails, CancellationToken token)
    {
        static ServerData Unavailable(string reason) => new(false, null, [], [], [], [reason]);
        if (session is null) return Unavailable("중앙 서버 조회 불가 · 인증 세션 없음");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var health = await session.Client.ReadHealthAsync(deadline.Token).ConfigureAwait(false);
            if (!health.IsConnected || health.SchemaVersion != 5)
                return Unavailable("중앙 서버 조회 불가 · V5 데이터베이스 연결 미확인");
            var devicesTask = session.Client.ReadDevicesAsync(deadline.Token);
            var snapshotTask = session.Client.ReadSnapshotAsync(session.Cursor, deadline.Token);
            await Task.WhenAll(devicesTask, snapshotTask).ConfigureAwait(false);
            // Malformed null rows in a server list are skipped so they cannot discard the PC evidence.
            var devices = (await devicesTask.ConfigureAwait(false) ?? []).Where(row => row is not null).ToArray();
            var current = await snapshotTask.ConfigureAwait(false);
            var received = DateTimeOffset.Now;
            string? cam2 = StationViewModel.ResolveCam2Device(devices)?.DeviceId;
            var events = session.Events.Concat(current.Events.Items ?? []).Where(row => row is not null).ToArray();
            var records = events.DistinctBy(row => row.Sequence)
                .Select(row => AssistantRecords.FromServer(row, cam2, agv2)).Concat(
                    (current.Errors ?? []).Where(error => error is not null)
                        .Select(error => AssistantRecords.FromServerError(error, cam2, agv2)))
                .OfType<AssistantRecord>().ToArray();
            var cam1Rows = events
                .Where(row => row.DeviceId == Cam1EventOutbox.SupplyDeviceId && row.Source == "LIVE")
                .DistinctBy(row => row.Sequence).ToArray();
            bool supplyRead = cam1Rows.Length > 0 && cam1Rows.All(AssistantRecords.Cam1SupplyReadable);
            var inspections = (current.Inspections ?? []).Where(row => row is not null && row.InspectionId is not null &&
                    !AssistantFacts.IsSample(row.InspectionId) && !AssistantFacts.IsSample(row.ProductId))
                .Select(row => (row, Time: AssistantParsing.Time(row.StartedAt)))
                .Where(item => item.Time.HasValue)
                .Select(item => new AssistantInspection(item.Time!.Value, AssistantParsing.WorkId(item.row.InspectionId),
                    AssistantRecordText.Verdict(item.row.FinalResult))).ToArray();
            string[] notes = devices.Select(item => (item, Device: AssistantRecords.Device(item.DeviceId, cam2, agv2)))
                .Where(pair => pair.Device.HasValue).Select(pair =>
                {
                    var last = AssistantParsing.Time(pair.item.LastSeenAt);
                    bool fresh = last is { } time && time <= received && received - time <= TimeSpan.FromSeconds(15);
                    string link = !fresh ? "최신 연결 확인 불가" : pair.item.ConnectionStatus == "ONLINE" ? "최근 응답 확인" : "연결 확인 불가";
                    return $"{AssistantLabels.Device(pair.Device!.Value)} · {link} · 마지막 기록 {AssistantLabels.Time(last)}";
                }).ToArray();
            var limits = new List<string>
            {
                "서버 범위 · 검사 목록 최대 50건, 오류 목록 최대 200건, 작업 기록은 모니터 보유분 및 추가 1페이지 (최대 200건)",
                "서버 전체 통계는 조회 기간이 없어 오늘 집계에 사용하지 않음"
            };
            AssistantInspectionDetail[]? details = null;
            if (readDetails)
            {
                var ids = inspections.Where(row => row.Work is not null && row.Result == "불량" && row.StartedAt <= asOf &&
                    row.StartedAt.LocalDateTime.Date == asOf.LocalDateTime.Date).OrderByDescending(row => row.StartedAt).Take(3).ToArray();
                var found = await Task.WhenAll(ids.Select(row => ReadDetailAsync(session.Client, row, deadline.Token, token))).ConfigureAwait(false);
                details = found.OfType<AssistantInspectionDetail>().ToArray();
                limits.Add("V5 검사 상세는 조회한 검사 목록에서 오늘 시작한 최신 불량 최대 3건의 측정 항목입니다.");
                if (details.Length != found.Length)
                {
                    limits.Add("일부 V5 검사 상세 조회 불가");
                    if (details.Length == 0) details = null;
                }
            }
            return new(true, received, records, inspections, notes, limits.ToArray(), details, supplyRead);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or InvalidOperationException or OperationCanceledException)
        { return Unavailable("중앙 서버 조회 불가 · 세션, 연결 또는 조회 응답 확인 필요"); }
    }

    private static async Task<AssistantInspectionDetail?> ReadDetailAsync(CentralServerClient client, AssistantInspection inspection,
        CancellationToken deadline, CancellationToken token)
    {
        try
        {
            var detail = await client.ReadInspectionAsync(inspection.Work!, deadline).ConfigureAwait(false);
            var failed = detail.Measurements.Where(row => row is not null && row.Result is "NG" or "DEFECT" or "FAIL" or "FAILED").ToArray();
            return new(inspection, failed.Length, failed.Select(row => AssistantParsing.WorkId(row.ItemCode))
                .OfType<string>().Distinct().Take(5).ToArray());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or InvalidOperationException or OperationCanceledException)
        { return null; }
    }
}
