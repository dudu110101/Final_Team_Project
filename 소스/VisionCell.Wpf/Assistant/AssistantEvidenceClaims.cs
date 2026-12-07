using System.Text.RegularExpressions;

namespace VisionCell.Wpf.Assistant;

internal static class AssistantEvidenceClaims
{
    private static readonly Regex PhysicalClaim = new(
        @"파지|도착|도달|정위치|안착|(?:실제|목표)\s*(?:위치|자세)|(?:위치|자세).{0,20}(?:확인됐|확인되었|복귀했|맞췄)|" +
        @"(?:집기|픽업).{0,20}(?:성공|완료|확인되|확인됐)|(?:집게|로봇팔|기어|물체).{0,20}(?:잡았|잡혔|잡고 있)|" +
        @"(?:적재|쌓).{0,28}(?:확인|성공|완료|검증|검출|감지|했습|되었|됐|이루어|이뤄)|(?:확인|검증).{0,20}(?:적재|쌓)|" +
        @"(?:카메라|영상|화면).{0,28}(?:적재|올려|놓였)|\b(?:grasp\w*|arriv\w*|loaded)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Paraphrased claims: a sentence about gripping, reaching a position, or placing a part that is stated
    // as done (past tense or completion) is hidden unless it is hedged as an estimate or a check.
    private static readonly Regex PhysicalTopic = new(
        @"파지|집기|집어|집었|집혔|쥐|잡았|잡혔|잡고|잡아|물었|물고|들어\s*올|픽업|도착|도달|이르|정위치|안착|" +
        @"목표\s*(?:위치|좌표|자세)|지정(?:한|된)\s*(?:위치|좌표|칸)|좌표|적재|쌓|놓였|놓았|놓여|내려놓|올려|배치|" +
        @"grasp|grip|pick|arriv|reach|load|place",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Asserted = new(@"완료|성공|확인되|이루어|이뤄|상태입니다", RegexOptions.CultureInvariant);

    // Korean past tense and "있다" carry a final ㅆ (jongseong index 20) in the syllable: 었, 렀, 렸, 놓였, 있습니다.
    private static bool PastOrState(string sentence) =>
        sentence.Any(c => c is >= '가' and <= '힣' && (c - 0xAC00) % 28 == 20);
    // A sentence about a record ("…이 기록되었습니다", "…기록이 있습니다") stays. "기록상 …했습니다" or
    // "기록에 따르면 …되었습니다" uses the record to state the physical result itself, so it is not a hedge.
    private static readonly Regex Hedged = new(
        @"추정|가능성|수\s*있|확인\s*필요|확인이\s*필요|확인되지\s*않|미확인|아닙|아님|않았|않습|못했|실패|불가|여부|대조|확인하세요|점검|" +
        @"기록(?!\s*상|에\s*따르|에\s*의하|으로\s*(?:보|볼))",
        RegexOptions.CultureInvariant);

    // Station names contain "적재" (적재부) but say nothing about placing a part, and "적재 확인 1개" is the count of
    // camera-confirmed records shown in the report. Both are neutralised; any other claim in the sentence is still checked.
    private static readonly Regex StationName = new(@"적재부", RegexOptions.CultureInvariant);
    private static readonly Regex RecordCount = new(
        @"적재\s*확인(?:\s*\(카메라\))?\s*(?:수량|수|기록)?\s*(?:은|는|이|가|도)?\s*[0-9]+\s*(?:개|건)", RegexOptions.CultureInvariant);

    internal static bool IsUnsupported(string sentence)
    {
        string text = RecordCount.Replace(StationName.Replace(sentence, "□"), "□");
        return !Hedged.IsMatch(text) && (PhysicalClaim.IsMatch(text) ||
            PhysicalTopic.IsMatch(text) && (Asserted.IsMatch(text) || PastOrState(text)));
    }

    internal static (string Text, bool Changed) Filter(string output)
    {
        var sentences = Regex.Split(output, @"(?<=[.!?。])(?=\s)|(?=\n)");
        var kept = sentences.Where(sentence => !IsUnsupported(sentence)).ToArray();
        return (string.Concat(kept).Trim(), kept.Length != sentences.Length);
    }
}
