using System.Globalization;
using System.Windows.Media;
using Microsoft.Data.Sqlite;

namespace ServerManager;

// 검사 현황 한 줄: 작업자 PC의 CAM2(외관·높이) 검사 기어 1개. 예전 검사 API(inspections 테이블) 기록이 있으면 함께 보여 줍니다.
public sealed class InspectionRow
{
    public string Key { get; init; } = "";
    public string DeviceId { get; init; } = "";
    public string ProductId { get; init; } = "";
    // 작업자 PC 화면과 같은 제품 ID. 없으면 내부 ID를 보여 줍니다.
    public string DisplayId { get => _displayId ?? ProductId; init => _displayId = value; }
    private readonly string? _displayId;
    public string SideEventId { get; init; } = "";
    public DateTime SortUtc { get; init; }
    public string Time { get; init; } = "";
    public string Qr { get; init; } = "—";
    public string Appearance { get; init; } = "—";
    public string Height { get; init; } = "—";
    public string State { get; init; } = "PENDING";     // OK / NG / PENDING(검사 중) / FAILED(판정 불가)
    public string Reason { get; init; } = "—";
    public string Measurements { get; init; } = "";
    public int TopPhotos { get; init; }
    public int SidePhotos { get; init; }

    public string Result => State switch { "OK" => "정상", "NG" => "불량", "PENDING" => "검사 중", "FAILED" => "검사 실패", _ => State };
    public Brush ResultBrush => Paint(State switch { "OK" => "#2E7D32", "NG" => "#D32F3F", "FAILED" => "#6D4AC2", _ => "#B7791F" });
    public Brush AppearanceBrush => ItemBrush(Appearance);
    public Brush HeightBrush => ItemBrush(Height);
    public string Photos => DeviceId.Length == 0 ? "—" : TopPhotos + SidePhotos == 0 ? "없음" : $"외관 {TopPhotos} · 높이 {SidePhotos}";
    public string Detail => $"{DisplayId} (내부 {ProductId})\n{Measurements}" + (Reason == "—" ? "" : $"\n사유: {Reason}") + "\n클릭하면 검사 사진이 열립니다.";
    // 표를 다시 그릴지 판단할 때 쓰는 값
    public string Signature => string.Join("|", Key, Time, Qr, Appearance, Height, State, Reason, TopPhotos, SidePhotos, SideEventId);

    private static Brush Paint(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private static Brush ItemBrush(string text) => text.StartsWith("정상", StringComparison.Ordinal) ? Paint("#2E7D32")
        : text.StartsWith("불량", StringComparison.Ordinal) ? Paint("#D32F3F") : Paint("#8896A6");
}

internal sealed record InspectionSnapshot(long Total, long Ok, long Ng, long Pending, long Failed, List<InspectionRow> Rows);

internal static class InspectionRecords
{
    internal const int ShownRows = 500;
    // 외관 결과만 오고 최종 결과가 이 시간 넘게 오지 않으면 '검사 실패'로 셉니다.
    private static readonly TimeSpan FinalWait = TimeSpan.FromMinutes(10);

    internal static InspectionSnapshot Read(string dbFile, DateTime nowUtc)
    {
        var text = new SqliteConnectionStringBuilder { DataSource = dbFile, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 1, Pooling = false }.ToString();
        using var con = new SqliteConnection(text);
        con.Open();
        Execute(con, "PRAGMA query_only=ON");
        var rows = new List<InspectionRow>();
        long ok = 0, ng = 0, pending = 0, failed = 0;
        void Count(string state, long n)
        {
            if (state == "OK") ok += n; else if (state == "NG") ng += n; else if (state == "FAILED") failed += n; else pending += n;
        }

        bool cam2 = Exists(con, "cam2_inspections");     // 서버를 새 버전으로 한 번 실행하면 생깁니다.
        string cutoff = nowUtc.Subtract(FinalWait).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        if (cam2)
        {
            using (var count = con.CreateCommand())
            {
                count.CommandText = @"SELECT CASE WHEN final_result IN ('OK','NG') THEN final_result
                        WHEN finished_at IS NOT NULL OR updated_at<$cut THEN 'FAILED' ELSE 'PENDING' END state, count(*)
                    FROM cam2_inspections GROUP BY state";
                count.Parameters.AddWithValue("$cut", cutoff);
                using var reader = count.ExecuteReader();
                while (reader.Read()) Count(reader.GetString(0), reader.GetInt64(1));
            }
            using var command = con.CreateCommand();
            string display = Exists(con, "cam2_inspections", "display_id") ? "c.display_id" : "NULL";
            command.CommandText = @"SELECT c.device_id,c.product_id,c.captured_at,c.updated_at,c.finished_at,c.final_result,c.appearance,
                    c.qr_status,c.qr_number,c.height_status,c.height_mm,c.height_note,c.side_event_id,c.reason,c.appearance_reason,
                    c.teeth_count,c.diameter_mm,c.diameter_status,c.contamination_status,
                    (SELECT count(*) FROM cam2_images i WHERE i.device_id=c.device_id AND i.product_id=c.product_id),
                    (SELECT count(*) FROM cam2_images i WHERE i.device_id=c.device_id AND i.side_event_id=c.side_event_id),
                    {DISPLAY}
                FROM cam2_inspections c ORDER BY c.captured_at DESC, c.rowid DESC LIMIT $limit";
            command.CommandText = command.CommandText.Replace("{DISPLAY}", display);
            command.Parameters.AddWithValue("$limit", ShownRows);
            using var r = command.ExecuteReader();
            while (r.Read())
            {
                string? Text(int i) => r.IsDBNull(i) ? null : r.GetString(i);
                long? Whole(int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
                double? Number(int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
                bool finished = !r.IsDBNull(4);
                string verdict = r.GetString(5);
                string state = verdict is "OK" or "NG" ? verdict
                    : finished || string.CompareOrdinal(r.GetString(3), cutoff) < 0 ? "FAILED" : "PENDING";
                string? qrStatus = Text(7);
                double? millimeters = Number(10);
                string reason = (Text(13) ?? Text(14) ?? "").Replace("\r", "").Replace("\n", " / ");
                if (reason.Length == 0 && state == "FAILED") reason = Text(11) ?? (finished ? "판정 보류" : "최종 결과가 오지 않았습니다");
                var measured = new List<string>();
                if (Whole(15) is { } teeth) measured.Add($"이 {teeth}개");
                if (Number(16) is { } diameter) measured.Add($"구멍 지름 {diameter.ToString("0.000", CultureInfo.InvariantCulture)} mm" + Suffix(Text(17)));
                else if (Text(17) is { } hole) measured.Add("구멍 " + Judged(hole));
                if (Text(18) is { } dirt) measured.Add("이물질 " + Contamination(dirt));
                if (millimeters is { } height) measured.Add($"높이 {height.ToString("0.000", CultureInfo.InvariantCulture)} mm" + Suffix(Text(9)));
                rows.Add(new InspectionRow
                {
                    Key = r.GetString(0) + "/" + r.GetString(1), DeviceId = r.GetString(0), ProductId = r.GetString(1),
                    SortUtc = Utc(r.GetString(2)), Time = Local(r.GetString(2)),
                    Qr = Whole(8) is { } qr ? qr.ToString(CultureInfo.InvariantCulture) : qrStatus is null ? "—" : "미인식",
                    Appearance = AppearanceText(Text(6), qrStatus),
                    Height = HeightText(finished, Text(9), millimeters, Text(11)),
                    State = state, Reason = reason.Length == 0 ? "—" : reason,
                    Measurements = measured.Count == 0 ? "측정값 대기" : string.Join(" · ", measured),
                    SideEventId = Text(12) ?? "", TopPhotos = (int)r.GetInt64(19), SidePhotos = (int)r.GetInt64(20),
                    DisplayId = Text(21) ?? r.GetString(1),
                });
            }
        }

        // 예전 방식(검사 API)의 기록
        using (var count = con.CreateCommand())
        {
            count.CommandText = "SELECT final_result,count(*) FROM inspections GROUP BY final_result";
            using var reader = count.ExecuteReader();
            while (reader.Read()) Count(reader.GetString(0), reader.GetInt64(1));
        }
        using (var command = con.CreateCommand())
        {
            command.CommandText = @"SELECT i.inspection_id,i.product_id,p.qr_number,coalesce(i.finished_at,i.started_at),i.final_result,i.failure_reason,
                    (SELECT group_concat(d.defect_code, ', ') FROM defects d WHERE d.inspection_id=i.inspection_id),
                    (SELECT group_concat(m.item_code || ': ' || coalesce(cast(m.measured_value as text), '—') || ' ' || coalesce(m.unit,'') || ' [' || m.result || ']', ' / ')
                       FROM inspection_results m WHERE m.inspection_id=i.inspection_id)
                FROM inspections i JOIN products p ON p.product_id=i.product_id ORDER BY 4 DESC LIMIT $limit";
            command.Parameters.AddWithValue("$limit", ShownRows);
            using var r = command.ExecuteReader();
            while (r.Read())
            {
                string Text(int i) => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)!;
                string reason = string.Join(" / ", new[] { Text(6), Text(5) }.Where(v => v.Length > 0));
                rows.Add(new InspectionRow
                {
                    Key = "legacy/" + Text(0), ProductId = Text(1), SortUtc = Utc(Text(3)), Time = Local(Text(3)), Qr = Text(2),
                    State = Text(4), Reason = reason.Length == 0 ? "—" : reason, Measurements = Text(7),
                });
            }
        }
        var shown = rows.OrderByDescending(row => row.SortUtc).Take(ShownRows).ToList();
        return new InspectionSnapshot(ok + ng + pending + failed, ok, ng, pending, failed, shown);
    }

    // 작업자 프로그램(Cam2Inspection)과 같은 기준으로 외관·높이를 표시합니다.
    private static string AppearanceText(string? status, string? qrStatus) =>
        status == "DEFECT" || qrStatus is "NO_QR" or "UNREADABLE" or "UNREGISTERED" or "MIXED" ? "불량" : status == "PASS" ? "정상" : "판정 보류";

    private static string HeightText(bool finished, string? status, double? millimeters, string? note)
    {
        if (!finished) return "대기";
        string value = millimeters is { } mm ? " · " + mm.ToString("0.00", CultureInfo.InvariantCulture) + " mm" : "";
        if (status == "FAIL" && millimeters is null) return "측정값 확인 불가";
        if (status is "DEFECT" or "FAIL" or "THIN" or "THICK" or "OUT" or "UNSURE") return "불량" + value;
        if (status is "PASS" or "NORMAL") return "정상" + value;
        return note ?? "미측정";
    }

    private static string Judged(string status) => status switch
    {
        "PASS" or "NORMAL" => "정상", "DEFECT" or "FAIL" => "불량", "MISSING" => "없음", "REVIEW" => "판정 보류",
        "CALIBRATION_MISMATCH" => "보정 불일치", _ => status
    };
    private static string Contamination(string status) => status switch { "CLEAR" or "PASS" => "없음", "DEFECT" or "CANDIDATE" => "검출", _ => status };
    private static string Suffix(string? status) => status is null ? "" : status switch
    { "THIN" => " (낮음)", "THICK" => " (높음)", "OUT" => " (범위 초과)", "UNSURE" => " (보류)", _ => " (" + Judged(status) + ")" };

    private static DateTime Utc(string utc) => DateTime.TryParse(utc, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : DateTime.MinValue;

    private static string Local(string utc) => Utc(utc) is var at && at == DateTime.MinValue ? utc : at.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static bool Exists(SqliteConnection con, string table)
    {
        using var command = con.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name=$n";
        command.Parameters.AddWithValue("$n", table);
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    private static bool Exists(SqliteConnection con, string table, string column)
    {
        using var command = con.CreateCommand();
        command.CommandText = "SELECT count(*) FROM pragma_table_info($t) WHERE name=$c";
        command.Parameters.AddWithValue("$t", table);
        command.Parameters.AddWithValue("$c", column);
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    private static void Execute(SqliteConnection con, string sql)
    {
        using var command = con.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
