namespace VisionCell.Wpf.Assistant;

internal static class AssistantPallet
{
    internal static bool Verified(AssistantRecord row) =>
        row.Kind is "PLACEMENT_INSPECTED" or "PLACEMENT_VERIFIED" && row.Result == "SUCCESS" &&
        row.Method == "CAMERA" && AssistantRecordText.ValidSlot(row.Slot) && row.Work != null;

    internal static string Summary(AssistantRecord[] records, DateTimeOffset now)
    {
        // Process events carry the configured server pallet ID and a distinct local replacement-cycle ID.
        // The local GUID and the order in which pallets appeared cannot supply a missing pallet number.
        var cam3 = records.Where(r => r.Device == AssistantDevice.Cam3).OrderBy(r => r.OccurredAt).ToArray();
        var latest = cam3.LastOrDefault();
        if (latest is null || !Fresh(latest, now))
            return "현재 정상 팔레트 번호·완료 칸·진행 작업 확인 불가";
        string pallet = latest.Pallet is { } id ? $"팔레트 설정 ID {id}" : "팔레트 번호 미확인";
        var cycle = cam3.Reverse().TakeWhile(r => r.Cycle == latest.Cycle && r.Pallet == latest.Pallet)
            .Reverse().ToArray();
        int replaced = Array.FindLastIndex(cycle, r => r.Kind == "PALLET_REPLACED");
        if (replaced >= 0) cycle = cycle[replaced..];
        // Legacy rows without a cycle cannot establish that two events describe the same physical pallet.
        if (latest.Cycle is null) cycle = [latest];
        var slots = new SortedSet<int>();
        var occupied = new SortedSet<int>();
        bool emptyChecked = false;
        bool full = false;
        AssistantRecord? slotEvidence = null;
        AssistantRecord? occupancyEvidence = null;
        foreach (var row in cycle)
        {
            if (row.Kind == "PALLET_REPLACED" && row.Result == "CONFIRMED" && row.Method == "CAMERA")
            {
                emptyChecked = true;
                slotEvidence = row;
            }
            if (row.Kind is "PALLET_INSPECTED" or "PLACEMENT_INSPECTED" && row.Method == "CAMERA" &&
                row.Occupancy is { Length: 6 } cells)
            {
                slots.RemoveWhere(s => cells[s - 1] != "Occupied");
                occupied = new(Enumerable.Range(1, 6).Where(s => cells[s - 1] == "Occupied"));
                emptyChecked = cells.All(c => c == "Empty");
                full = cells.All(c => c == "Occupied");
                slotEvidence = row;
                occupancyEvidence = row;
            }
            if (Verified(row))
            {
                slots.Add(row.Slot!.Value);
                emptyChecked = false;
                slotEvidence = row;
            }
        }
        string completed = "완료 칸 확인 불가";
        if (slotEvidence is not null && Fresh(slotEvidence, now))
        {
            occupied.ExceptWith(slots);
            var parts = new List<string>();
            if (slots.Count > 0) parts.Add(FormatSlots(slots) + " 적재 완료");
            if (occupied.Count > 0 && occupancyEvidence is not null && Fresh(occupancyEvidence, now))
                parts.Add(FormatSlots(occupied) + " 물체 감지");
            if (parts.Count > 0) completed = string.Join(", ", parts);
            else if (emptyChecked) completed = "빈 팔레트 확인";
        }
        var milestone = cycle.LastOrDefault(r => r.Kind is "OPERATION_STARTED" or "OPERATION_COMPLETED" or "AUTOMATION_STOPPED"
            or "PALLET_REPLACED" or "PICKUP_STARTED" or "PICKUP_RETRY" or "PICKUP_VERIFIED" or "PLACEMENT_STARTED"
            or "PLACEMENT_INSPECTED" or "PLACEMENT_VERIFIED");
        string progress = milestone is null || !Fresh(milestone, now) ? "진행 작업 확인 불가" : milestone.Kind switch
        {
            "PLACEMENT_STARTED" when milestone.Result == "STARTED" && milestone.Work != null && AssistantRecordText.ValidSlot(milestone.Slot)
                => $"{milestone.Slot}번 칸 적재 중",
            "PICKUP_STARTED" or "PICKUP_RETRY" when milestone.Result == "STARTED" && milestone.Work != null => "집기 작업 중",
            "OPERATION_STARTED" when milestone.Result == "STARTED" && milestone.Work != null => "분류 작업 시작",
            "AUTOMATION_STOPPED" => "자동 운전 중단",
            "PALLET_REPLACED" when emptyChecked && milestone.Method == "CAMERA" => "교체 완료",
            "OPERATION_COMPLETED" when milestone.Result == "FAILED" => "작업 실패",
            "OPERATION_COMPLETED" when milestone.Result == "CANCELLED" => "작업 취소",
            "OPERATION_COMPLETED" when milestone.Result == "COMPLETED" => "직전 작업 종료",
            _ => "진행 작업 확인 불가"
        };
        if (full && occupancyEvidence is not null && Fresh(occupancyEvidence, now))
        {
            bool awaitingExchange = cycle.Any(r => r.Kind == "STAGE_UPDATE" && r.Result == "INFO" &&
                r.Work != null && r.Work == occupancyEvidence.Work && r.OccurredAt >= occupancyEvidence.OccurredAt && Fresh(r, now) &&
                r.RecordedMessage == "팔레트 가득 참 · 자동 집기 종료") &&
                (milestone?.Kind == "OPERATION_COMPLETED" && milestone.Work == occupancyEvidence.Work ||
                 milestone?.OccurredAt <= occupancyEvidence.OccurredAt);
            progress = awaitingExchange ? "팔레트 교체 대기" : "팔레트 가득 참 · " + progress;
        }
        return $"{completed} · {progress} · {pallet}";
    }

    private static bool Fresh(AssistantRecord row, DateTimeOffset now) =>
        StationViewModel.IsFresh(row.OccurredAt, now, TimeSpan.FromSeconds(15));

    private static string FormatSlots(SortedSet<int> slots)
    {
        var ranges = new List<string>();
        int start = slots.Min, end = start;
        foreach (int slot in slots.Skip(1))
        {
            if (slot == end + 1) { end = slot; continue; }
            ranges.Add(Range(start, end));
            start = end = slot;
        }
        ranges.Add(Range(start, end));
        return string.Join("·", ranges) + "번 칸";
        static string Range(int start, int end) => start == end ? start.ToString() : $"{start}~{end}";
    }
}
