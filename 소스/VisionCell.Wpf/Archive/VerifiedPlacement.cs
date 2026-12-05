namespace VisionCell.Wpf.Archive;

internal sealed record VerifiedPlacement(string Key, string? Pallet, int Slot)
{
    internal string Label => Pallet is null
        ? $"현재 팔레트 · {Slot}번 칸 영상 확인"
        : $"현재 팔레트 · {Slot}번 칸 영상 확인 (설정 ID {Pallet})";
}
