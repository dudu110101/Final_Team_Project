using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;

namespace ServerManager;

// Manager window for the C# central server (ServerCs). Same look as the Python server manager;
// it starts/stops GearServer.exe through start_server_cs.ps1 / stop_server_cs.ps1 and reads the database read-only.
public partial class MainWindow : Window
{
    readonly string root;
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(2) };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly DispatcherTimer clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    string lastInspectionRows = "";
    JsonObject config = new();
    bool initializing = true, dirty, busy, polling, managed, healthy, closed;
    int savedPort = 8004;
    bool jobsView;
    string lastJobRows = "";
    string savedDbPath = "";
    List<string> localIps = new();

    public MainWindow()
    {
        root = FindRoot();
        InitializeComponent();
        SetTab(false);
        ApplyTheme(File.Exists(At("manager_theme.txt")) && File.ReadAllText(At("manager_theme.txt")).Trim() == "dark");
        SetStationButtons();
        UpdateClock();
        clockTimer.Tick += (_, _) => UpdateClock();
        clockTimer.Start();
        ActionText.Margin = new Thickness(0, 0, 150, 0);
        LoadSettings();
        timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) => { await RefreshAsync(); timer.Start(); };
        Closed += (_, _) => { closed = true; timer.Stop(); clockTimer.Stop(); http.Dispose(); };
    }

    void UpdateClock()
    {
        var now = DateTime.Now;
        LogClockText.Text = "현재 " + now.ToString("yyyy-MM-dd HH:mm:ss");
        HeaderDate.Text = now.ToString("yyyy년 M월 d일");
        HeaderAmPm.Text = now.Hour < 12 ? "오전" : "오후";
        HeaderTime.Text = now.ToString("h:mm");   // 12-hour clock like the operator screen
    }

    // ---------- light / dark mode (the operator screen has the same two buttons) ----------
    bool darkTheme;

    static void SetBrush(string key, string hex) => Application.Current.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

    void ApplyTheme(bool dark)
    {
        darkTheme = dark;
        string[][] light = { new[] { "Bg", "#F2F4F7" }, new[] { "Card", "#FFFFFF" }, new[] { "Strip", "#EEF1F5" }, new[] { "AltRow", "#F7F9FB" }, new[] { "Line", "#C9D2DD" }, new[] { "Line2", "#E3E8EE" },
            new[] { "Text", "#1E2A3A" }, new[] { "Sub", "#5B6B7C" }, new[] { "Mute", "#8896A6" }, new[] { "Select", "#DCE8FB" }, new[] { "BtnBorder", "#B8C2CF" }, new[] { "DisabledText", "#9AA6B4" } };
        string[][] night = { new[] { "Bg", "#12161C" }, new[] { "Card", "#1B212A" }, new[] { "Strip", "#262E39" }, new[] { "AltRow", "#202731" }, new[] { "Line", "#364151" }, new[] { "Line2", "#2B3440" },
            new[] { "Text", "#E8EDF3" }, new[] { "Sub", "#9FABBA" }, new[] { "Mute", "#7C8898" }, new[] { "Select", "#2A4A7C" }, new[] { "BtnBorder", "#4A5668" }, new[] { "DisabledText", "#6B7787" } };
        foreach (var pair in dark ? night : light) SetBrush(pair[0], pair[1]);
        Application.Current.Resources["TrackColor"] = (Color)ColorConverter.ConvertFromString(dark ? "#2F3947" : "#E3E8EE");
        var plain = (Style)FindResource(typeof(Button));
        LightModeButton.Style = dark ? plain : (Style)FindResource("BtnBlue");
        DarkModeButton.Style = dark ? (Style)FindResource("BtnBlue") : plain;
        ResultChart?.RefreshTheme();
    }

    void SaveTheme() { try { File.WriteAllText(At("manager_theme.txt"), darkTheme ? "dark" : "light"); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    void LightMode_Click(object sender, RoutedEventArgs e) { ApplyTheme(false); SaveTheme(); }
    void DarkMode_Click(object sender, RoutedEventArgs e) { ApplyTheme(true); SaveTheme(); }

    // station filter of the work log (three buttons)
    int jobStation;
    void SetStationButtons()
    {
        var plain = (Style)FindResource(typeof(Button));
        var on = (Style)FindResource("BtnBlue");
        StationAllButton.Style = jobStation == 0 ? on : plain;
        StationSupplyButton.Style = jobStation == 1 ? on : plain;
        StationLoadButton.Style = jobStation == 2 ? on : plain;
        EmptyJobsText.Visibility = Visibility.Collapsed;
        JobEventsTitle.Text = "왼쪽에서 작업을 선택하세요"; JobEventsBox.Text = "";
    }

    async void Station_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out int index)) return;
        jobStation = index; SetStationButtons();
        lastJobRows = "";
        await LoadJobsAsync();
    }

    // ServerCs folder: the one with server_config.json and start_server_cs.ps1 (found by walking up from the exe).
    static string FindRoot()
    {
        for (var path = new DirectoryInfo(AppContext.BaseDirectory); path != null; path = path.Parent)
            if (File.Exists(Path.Combine(path.FullName, "server_config.json")) && File.Exists(Path.Combine(path.FullName, "start_server_cs.ps1")))
                return path.FullName;
        throw new DirectoryNotFoundException("ServerCs 폴더 안에서 관리자 프로그램을 실행하세요.");
    }

    string At(string file) => Path.Combine(root, file);

    // GEAR_DB_PATH (environment) wins over server_config.json, like in the server itself.
    string DbFile() => Path.GetFullPath(Path.IsPathRooted(savedDbPath) ? savedDbPath : Path.Combine(root, savedDbPath));
    string EffectiveDbFile() => Environment.GetEnvironmentVariable("GEAR_DB_PATH") is { Length: > 0 } env ? Path.GetFullPath(env) : DbFile();

    bool LanOn() => config["default_bind_host"]?.GetValue<string>() != "127.0.0.1";

    void LoadSettings()
    {
        initializing = true;
        try
        {
            config = JsonNode.Parse(File.ReadAllText(At("server_config.json")))!.AsObject();
            savedPort = config["default_port"]?.GetValue<int>() ?? 8004;
            savedDbPath = config["db_path"]?.GetValue<string>() ?? "../DB/v5_copy/gear_inspection_v5.db";
            UpdateAddressViews();
            PortBox.Text = savedPort.ToString();
            DbPathBox.Text = savedDbPath;
            LanCheck.IsChecked = LanOn();
            UrlText.Text = $"웹앱: http://127.0.0.1:{savedPort}/admin/   ·   실제 DB: {EffectiveDbFile()}";
            dirty = false;
            ActionText.Text = "설정을 불러왔습니다. 서버 실행 버튼으로 시작하세요.";
        }
        catch (Exception e) { MessageBox.Show(this, e.Message, "설정 불러오기 실패"); }
        finally { initializing = false; UpdateHint(); UpdateButtons(); }
    }

    // Dual network: the server listens on every address of this PC (0.0.0.0), so list them all.
    record AddressInfo(string Ip, int Prefix, string Adapter);

    static List<AddressInfo> ReadAddresses()
    {
        var list = new List<AddressInfo>();
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var a in n.GetIPProperties().UnicastAddresses)
            {
                if (a.Address.AddressFamily != AddressFamily.InterNetwork || a.Address.ToString().StartsWith("169.254.")) continue;
                list.Add(new AddressInfo(a.Address.ToString(), a.PrefixLength, n.Name));
            }
        }
        return list.DistinctBy(a => a.Ip).ToList();
    }

    static uint NetworkOf(AddressInfo a)
    {
        byte[] b = IPAddress.Parse(a.Ip).GetAddressBytes();
        uint value = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        uint mask = a.Prefix <= 0 ? 0u : uint.MaxValue << (32 - Math.Min(a.Prefix, 32));
        return value & mask;
    }

    void UpdateAddressViews()
    {
        var infos = ReadAddresses();
        localIps = infos.Select(a => a.Ip).ToList();
        string all = string.Join(" / ", infos.Select(a => $"{a.Ip}/{a.Prefix}"));
        NetworkText.Text = "실제 PC 주소: " + (all.Length == 0 ? "연결된 IPv4 주소 없음" : all);

        bool lanOn = LanOn();
        if (!lanOn) ReachableText.Text = "LAN 접속 허용이 꺼져 있어 이 PC에서만 접속됩니다.";
        else if (infos.Count == 0) ReachableText.Text = "연결된 IPv4 주소가 없습니다.";
        else ReachableText.Text = string.Join("\n", infos.Select(a => $"http://{a.Ip}:{savedPort}/admin/   ({a.Adapter})"));

        var notes = new List<string>();
        if (lanOn && infos.Count < 2)
            notes.Add("접속 가능한 주소가 하나뿐입니다. Wi-Fi가 연결되지 않았거나 IP를 받지 못한 상태일 수 있습니다.");
        if (lanOn && infos.GroupBy(NetworkOf).Any(g => g.Count() > 1))
            notes.Add("같은 네트워크에 주소가 둘 이상 있습니다. 이더넷과 Wi-Fi는 서로 다른 네트워크여야 합니다.");
        ReachableNote.Text = string.Join("\n", notes);
        ReachableNote.Visibility = notes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        bool warn = notes.Count > 0 || infos.Count == 0;
        NetworkChip.Text = infos.Count == 0 ? "● 연결된 네트워크 주소 없음"
            : (warn ? "▲ " : "● ") + $"접속 주소 {infos.Count}개 ({string.Join(" · ", infos.Select(a => a.Adapter))})"
              + (lanOn ? "" : " · 이 PC에서만");
        NetworkChip.Foreground = new SolidColorBrush(warn ? Color.FromRgb(183, 121, 31) : Color.FromRgb(46, 125, 50));
    }

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        bool open = SettingsPanel.Visibility != Visibility.Visible;
        SettingsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SettingsButton.Content = open ? "⚙  설정 닫기" : "⚙  설정";
        LogRow.Height = new GridLength(open ? 150 : 200);
    }

    void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (initializing) return;
        dirty = DbPathBox.Text.Trim() != savedDbPath || !int.TryParse(PortBox.Text, out int port) || port != savedPort ||
            (LanCheck.IsChecked == true) != LanOn();
        UpdateHint(); UpdateButtons();
    }

    void UpdateHint()
    {
        ConfigHint.Text = dirty ? "변경 사항이 있습니다. 서버를 종료한 뒤 ‘설정 저장’을 누르세요."
            : "설정은 서버가 정지한 상태에서 저장할 수 있습니다. 다른 PC·폰 접속에는 Windows 방화벽의 포트 허용도 필요합니다.";
    }

    void UpdateButtons()
    {
        if (StartButton == null) return;
        StartButton.IsEnabled = !busy && !managed && !healthy && !dirty;
        StopButton.IsEnabled = !busy && managed;
        RestartButton.IsEnabled = !busy && managed && !dirty;
        SaveButton.IsEnabled = !busy && !managed && !healthy && dirty;
        PortBox.IsEnabled = DbPathBox.IsEnabled = LanCheck.IsEnabled = !busy && !managed && !healthy;
    }

    async void Save_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
        if (busy || managed || healthy) { ActionText.Text = "먼저 서버를 종료하세요."; return; }
        if (!int.TryParse(PortBox.Text, out int port) || port < 1 || port > 65535)
        { MessageBox.Show(this, "포트는 1~65535 사이의 숫자를 입력하세요.", "포트 확인"); return; }
        string db = DbPathBox.Text.Trim();
        if (db.Length == 0) { MessageBox.Show(this, "DB 파일 경로를 입력하세요.", "DB 경로 확인"); return; }
        string full = Path.GetFullPath(Path.IsPathRooted(db) ? db : Path.Combine(root, db));
        if (!File.Exists(full) && MessageBox.Show(this, "이 경로에 DB 파일이 없습니다. 서버는 DB를 새로 만들지 않아 시작되지 않습니다.\n그래도 저장할까요?\n\n" + full,
            "DB 파일 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            config["default_port"] = port;
            // keep the advertised address in step with the port (the address itself is only changed by hand)
            if (config["advertised_url"]?.GetValue<string>() is { Length: > 0 } adv && Uri.TryCreate(adv, UriKind.Absolute, out var advUri))
                config["advertised_url"] = new UriBuilder(advUri) { Port = port }.Uri.GetLeftPart(UriPartial.Authority);
            config["default_bind_host"] = LanCheck.IsChecked == true ? "0.0.0.0" : "127.0.0.1";
            config["db_path"] = db.Replace('\\', '/');
            string temp = At("server_config.json.tmp");
            File.WriteAllText(temp, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), new UTF8Encoding(false));
            File.Move(temp, At("server_config.json"), true);
            LoadSettings();
            ActionText.Text = "저장했습니다. 다음 서버 실행부터 적용됩니다. Windows IP는 변경되지 않았습니다.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "저장 실패"); }
    }

    void Reload_Click(object sender, RoutedEventArgs e) { if (!busy) LoadSettings(); }

    async Task RefreshAsync()
    {
        if (polling || closed) return;
        polling = true;
        try
        {
            UpdateAddressViews();
            UpdateHint();
            managed = false;
            int processId = 0;
            if (File.Exists(At("server_cs.pid")) && int.TryParse(File.ReadAllText(At("server_cs.pid")).Trim(), out processId))
            {
                try
                {
                    using var process = Process.GetProcessById(processId);
                    managed = !process.HasExited && process.ProcessName.Equals("GearServer", StringComparison.OrdinalIgnoreCase);
                }
                catch { }
            }
            healthy = false;
            try
            {
                string body = await http.GetStringAsync($"http://127.0.0.1:{savedPort}/health");
                var data = JsonNode.Parse(body)!;
                healthy = data["status"]?.GetValue<string>() == "ok" && data["role"]?.GetValue<string>() == "central_server";
                DbText.Text = healthy ? $"DB 연결됨 · 스키마 v{data["schema_version"]}" : "중앙 서버 응답 확인 필요";
            }
            catch { DbText.Text = "DB 연결 확인 대기 · 서버 정지 또는 응답 없음"; }
            if (closed) return;
            StatusText.Text = healthy ? "● 서버 실행 중" : managed ? "● 시작 중 / 응답 확인 필요" : "● 서버 정지";
            StatusText.Foreground = new SolidColorBrush(healthy ? Color.FromRgb(46, 125, 50) : Color.FromRgb(183, 121, 31));
            PidText.Text = managed ? $"관리 대상 PID {processId} · 포트 {savedPort}" : healthy ? "기존 서버 응답 감지 · 종료는 원래 실행 경로에서 확인" : $"설정 포트 {savedPort}";
            if (FollowCheck.IsChecked == true) ReadLogs();
            await Task.Run(ReadInspections).ContinueWith(t => ShowInspections(t), TaskScheduler.FromCurrentSynchronizationContext());
            if (jobsView) await LoadJobsAsync();
            UpdateButtons();
        }
        catch (Exception e) { if (!closed) ActionText.Text = "상태 확인: " + e.Message; }
        finally { polling = false; }
    }

    // Read-only snapshot of the database: CAM2 inspection records of the worker PC (InspectionRecords.cs).
    InspectionSnapshot ReadInspections() => InspectionRecords.Read(EffectiveDbFile(), DateTime.UtcNow);

    // Photos are stored by the server in this folder (same rule as the server: GEAR_IMAGE_DIR wins).
    string ImageFolder() => Environment.GetEnvironmentVariable("GEAR_IMAGE_DIR") is { Length: > 0 } env ? Path.GetFullPath(env) : At(Path.Combine("data", "images"));

    InspectionPhotoWindow? photoWindow;

    void InspectionRow_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is DataGridRow { Item: InspectionRow row }) OpenPhotos(row);
    }

    void InspectionGrid_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter || InspectionGrid.SelectedItem is not InspectionRow row) return;
        e.Handled = true;
        OpenPhotos(row);
    }

    void OpenPhotos(InspectionRow row)
    {
        if (photoWindow is null)
        {
            photoWindow = new InspectionPhotoWindow(row, EffectiveDbFile(), ImageFolder()) { Owner = this };
            photoWindow.Closed += (_, _) => photoWindow = null;
            photoWindow.Show();
        }
        else
        {
            photoWindow.Show(row);
            photoWindow.Activate();
        }
    }

    void ShowInspections(Task<InspectionSnapshot> task)
    {
        if (closed) return;
        try
        {
            var data = task.GetAwaiter().GetResult();
            TotalText.Text = $"누적 검사  {data.Total}";
            OkText.Text = $"정상  {data.Ok}";
            NgText.Text = $"불량  {data.Ng}";
            PendingText.Text = $"검사 중  {data.Pending}";
            FailedText.Text = $"검사 실패  {data.Failed}";
            ResultChart.UpdateCounts(data.Total, data.Ok, data.Ng, data.Pending, data.Failed);
            string signature = string.Join("\n", data.Rows.Select(r => r.Signature));
            if (signature != lastInspectionRows)
            {
                string? selected = (InspectionGrid.SelectedItem as InspectionRow)?.Key;
                InspectionGrid.ItemsSource = data.Rows;
                if (selected != null) InspectionGrid.SelectedItem = data.Rows.Find(r => r.Key == selected);
                lastInspectionRows = signature;
                if (photoWindow != null && data.Rows.Find(r => r.Key == photoWindow.ShownKey) is { } open) photoWindow.Update(open);
            }
            EmptyInspectionText.Text = "아직 검사 기록이 없습니다. 검사 결과가 저장되면 여기에 표시됩니다.";
            EmptyInspectionText.Visibility = data.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            InspectionGrid.Opacity = 1;
            InspectionRefreshText.Text = $"{DateTime.Now:HH:mm:ss} 갱신 · " + (healthy ? "2초마다 자동 갱신" : "서버 정지 · DB 저장 기록");
        }
        catch (Exception ex)
        {
            var inner = ex is AggregateException a ? a.GetBaseException() : ex;
            InspectionRefreshText.Text = "갱신 실패 · 이전 표시값 유지";
            InspectionGrid.Opacity = 0.5;
            EmptyInspectionText.Text = inner is SqliteException ? "DB 경로 또는 읽기 상태를 확인하세요. (" + inner.Message + ")" : inner.Message;
            EmptyInspectionText.Visibility = Visibility.Visible;
            TotalText.Text = "누적 검사  —"; OkText.Text = "정상  —"; NgText.Text = "불량  —";
            PendingText.Text = "검사 중  —"; FailedText.Text = "검사 실패  —";
            ResultChart.ShowUnavailable();
        }
    }

    // ---------- v5: work log (CAM1 supply / CAM3 loading) ----------
    void SetTab(bool jobs)
    {
        jobsView = jobs;
        var plain = (Style)FindResource(typeof(Button));
        TabInspectButton.Style = jobs ? plain : (Style)FindResource("BtnBlue");
        TabJobsButton.Style = jobs ? (Style)FindResource("BtnBlue") : plain;
        InspectionPanel.Visibility = jobs ? Visibility.Collapsed : Visibility.Visible;
        JobsPanel.Visibility = jobs ? Visibility.Visible : Visibility.Collapsed;
    }

    void TabInspect_Click(object sender, RoutedEventArgs e) => SetTab(false);

    async void TabJobs_Click(object sender, RoutedEventArgs e) { SetTab(true); lastJobRows = ""; await LoadJobsAsync(); }

    async void JobFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || !jobsView) return;
        lastJobRows = "";
        await LoadJobsAsync();
    }

    string? JobStationFilter() => jobStation switch { 1 => "CAM1_SUPPLY", 2 => "CAM3_LOAD", _ => null };

    sealed record JobsSnapshot(bool HasTable, JsonArray Rows, string Supply, string Load);

    JobsSnapshot ReadJobs(string? station, bool problemsOnly)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = EffectiveDbFile(), Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 1, Pooling = false }.ToString();
        using var con = new SqliteConnection(cs);
        con.Open();
        using (var q = con.CreateCommand()) { q.CommandText = "PRAGMA query_only=ON"; q.ExecuteNonQuery(); }
        using (var t = con.CreateCommand())
        {
            t.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='work_jobs'";
            if (Convert.ToInt64(t.ExecuteScalar()) == 0) return new JobsSnapshot(false, new JsonArray(), "", "");
        }
        string since = DateTime.UtcNow.AddHours(9).Date.AddHours(-9).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        string Stat(string st, string label)
        {
            using var c = con.CreateCommand();
            c.CommandText = @"SELECT COUNT(*), COALESCE(SUM(status='COMPLETED'),0), COALESCE(SUM(status IN ('FAILED','STOPPED','ERROR')),0), COALESCE(SUM(status='RUNNING'),0),
                AVG(CASE WHEN status='COMPLETED' THEN duration_ms END), COALESCE(SUM(COALESCE(retry_count,0)>0),0)
                FROM work_jobs WHERE station=$s AND COALESCE(started_at,updated_at)>=$since AND COALESCE(mode,'')<>'MANUAL'";
            c.Parameters.AddWithValue("$s", st); c.Parameters.AddWithValue("$since", since);
            long manual;
            using (var m = con.CreateCommand())
            {
                m.CommandText = "SELECT COUNT(*) FROM work_jobs WHERE station=$s AND COALESCE(started_at,updated_at)>=$since AND mode='MANUAL'";
                m.Parameters.AddWithValue("$s", st); m.Parameters.AddWithValue("$since", since);
                manual = Convert.ToInt64(m.ExecuteScalar());
            }
            using var r = c.ExecuteReader(); r.Read();
            long total = r.GetInt64(0), ok = r.GetInt64(1), bad = r.GetInt64(2), run = r.GetInt64(3), retry = r.GetInt64(5);
            long done = ok + bad;
            string rate = done > 0 ? $"{ok * 100.0 / done:0}%" : "—";
            string avg = r.IsDBNull(4) ? "—" : JobRow.Dur((long)r.GetDouble(4));
            string extra = st == "CAM3_LOAD" ? $"  ·  재시도 {(total > 0 ? $"{retry * 100.0 / total:0}%" : "—")}" : "";
            return $"{label}  오늘 {total}건  ·  성공 {rate}  ·  문제 {bad}  ·  진행 중 {run}  ·  평균 {avg}{extra}" + (manual > 0 ? $"  ·  수동 {manual}건 별도" : "");
        }
        var rows = new JsonArray();
        using (var c = con.CreateCommand())
        {
            c.CommandText = @"SELECT job_id,station,device_id,status,seq_no,mode,slot_number,retry_count,final_result,abort_cause,failure_reason,
                started_at,finished_at,duration_ms,warning,source,pallet_id,last_phase,session_id,event_count,updated_at
                FROM work_jobs WHERE ($st IS NULL OR station=$st) AND ($prob=0 OR status IN ('FAILED','STOPPED','ERROR'))
                ORDER BY COALESCE(started_at,updated_at) DESC, job_id LIMIT 100";
            c.Parameters.AddWithValue("$st", (object?)station ?? DBNull.Value);
            c.Parameters.AddWithValue("$prob", problemsOnly ? 1 : 0);
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                var o = new JsonObject();
                for (int i = 0; i < r.FieldCount; i++) o[r.GetName(i)] = r.IsDBNull(i) ? null : JsonValue.Create(r.GetValue(i).ToString());
                rows.Add(o);
            }
        }
        return new JobsSnapshot(true, rows, Stat("CAM1_SUPPLY", "공급부"), Stat("CAM3_LOAD", "적재부"));
    }

    async Task LoadJobsAsync()
    {
        string? station = JobStationFilter();
        bool problems = JobProblemCheck.IsChecked == true;
        try
        {
            var data = await Task.Run(() => ReadJobs(station, problems));
            if (closed) return;
            if (!data.HasTable)
            {
                JobStatSupply.Text = "공급부  —"; JobStatLoad.Text = "적재부  —";
                JobGrid.ItemsSource = null; lastJobRows = "";
                EmptyJobsText.Text = "이 DB에는 작업 로그 표(work_jobs)가 없습니다. 스키마 v5 DB(DB\\v5_copy)를 사용하세요.";
                EmptyJobsText.Visibility = Visibility.Visible;
                JobsRefreshText.Text = "스키마 v5 필요";
                return;
            }
            JobStatSupply.Text = data.Supply; JobStatLoad.Text = data.Load;
            string signature = data.Rows.ToJsonString();
            if (signature != lastJobRows)
            {
                string? selected = (JobGrid.SelectedItem as JobRow)?.JobId;
                var records = data.Rows.Select(n => new JobRow(n!)).ToList();
                JobGrid.ItemsSource = records;
                if (selected != null) JobGrid.SelectedItem = records.Find(r => r.JobId == selected);
                lastJobRows = signature;
            }
            EmptyJobsText.Text = problems ? "문제가 있는 작업이 없습니다." : "아직 작업 기록이 없습니다. 작업자 PC가 기록을 보내면 여기에 표시됩니다.";
            EmptyJobsText.Visibility = data.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            JobGrid.Opacity = 1;
            JobsRefreshText.Text = $"{DateTime.Now:HH:mm:ss} 갱신 · " + (healthy ? "2초마다 자동 갱신" : "서버 정지 · DB 저장 기록");
            double keep = RetentionHours();
            JobsFootNote.Text = "최근 100건 · 작업자 PC가 보낸 기록만 표시 · ⚠ 표시는 순서·시각 확인이 필요한 작업" +
                (keep > 0 ? $"\n{keep}시간이 지난 기록은 서버가 파일(CSV)로 보관한 뒤 삭제합니다 · 보관 폴더: {ArchiveFolder()}" : "\n자동 삭제 꺼짐 (server_config.json의 worklog_retention_hours)");
        }
        catch (Exception ex)
        {
            JobsRefreshText.Text = "갱신 실패 · 이전 표시값 유지";
            JobGrid.Opacity = 0.5;
            EmptyJobsText.Text = ex is SqliteException ? "DB 경로 또는 읽기 상태를 확인하세요. (" + ex.Message + ")" : ex.Message;
            EmptyJobsText.Visibility = Visibility.Visible;
        }
    }

    void JobGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (JobGrid.SelectedItem is not JobRow row) { JobEventsTitle.Text = "왼쪽에서 작업을 선택하세요"; JobEventsBox.Text = ""; return; }
        JobEventsTitle.Text = row.Title + "  ·  " + row.Status + "\n" + row.JobId;
        try
        {
            var cs = new SqliteConnectionStringBuilder { DataSource = EffectiveDbFile(), Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 1, Pooling = false }.ToString();
            using var con = new SqliteConnection(cs);
            con.Open();
            using var c = con.CreateCommand();
            c.CommandText = "SELECT occurred_at,received_at,job_seq,event_type,result,message,detail_json FROM qr_events WHERE job_id=$j ORDER BY job_seq,sequence";
            c.Parameters.AddWithValue("$j", row.JobId);
            var sb = new StringBuilder();
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                string time = JobRow.Local(r.IsDBNull(0) ? r.GetString(1) : r.GetString(0), "HH:mm:ss");
                string type = r.IsDBNull(3) ? "" : r.GetString(3);
                string detail = r.IsDBNull(6) ? "" : r.GetString(6);
                JsonNode? node = null;
                try { node = detail.Length > 0 ? JsonNode.Parse(detail) : null; } catch (JsonException) { }
                string text = node?["message"] is JsonValue mv && mv.TryGetValue<string>(out var human) && human.Length > 0 ? human : r.GetString(5);   // PC format: the sentence is inside message
                string seq = $"#{(r.IsDBNull(2) ? "-" : r.GetInt64(2).ToString())}";
                text = text.Replace('\r', ' ').Replace('\n', ' ');   // one event = one line
                if (type == "STAGE_UPDATE") { sb.AppendLine($"{time}  {seq}  · {text}"); continue; }
                string extra = type == "PLACE_PHASE" && node?["phase"]?.ToString() is { } ph ? " · " + JobRow.Phase(ph) : "";
                string res = type == "PLACE_PHASE" ? "" : "  [" + JobRow.ResultText(r.GetString(4)) + "]";
                sb.AppendLine($"{time}  {seq}  {JobRow.EventText(type)}{extra}{res}  · {text}");
            }
            if (!string.IsNullOrEmpty(row.Warning)) { sb.AppendLine(); sb.AppendLine("⚠ 확인할 점: " + row.Warning); }
            JobEventsBox.Text = sb.ToString();
        }
        catch (Exception ex) { JobEventsBox.Text = "기록을 읽지 못했습니다: " + ex.Message; }
    }

    // retention from server_config.json (worklog_retention_hours); the server archives to CSV and then deletes
    double RetentionHours() => config["worklog_retention_hours"] is JsonValue v && v.TryGetValue<double>(out var h) ? h : 0;
    string ArchiveFolder() => Environment.GetEnvironmentVariable("GEAR_WORKLOG_ARCHIVE_DIR") is { Length: > 0 } env ? Path.GetFullPath(env) : At(Path.Combine("data", "worklog_archive"));

    void JobArchive_Click(object sender, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(ArchiveFolder()); Open(ArchiveFolder()); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "보관 폴더 열기 실패"); }
    }

    void JobCsv_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var snapshot = ReadJobs(null, false);
            if (!snapshot.HasTable) { MessageBox.Show(this, "이 DB에는 작업 로그 표가 없습니다.", "CSV 저장"); return; }
            var dialog = new Microsoft.Win32.SaveFileDialog { FileName = $"work_jobs_{DateTime.Now:yyyyMMdd_HHmm}.csv", Filter = "CSV (*.csv)|*.csv" };
            if (dialog.ShowDialog(this) != true) return;
            string Cell(string? v) { v ??= ""; return v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v; }
            var keys = new[] { "job_id", "station", "device_id", "session_id", "seq_no", "mode", "status", "final_result", "abort_cause", "failure_reason", "started_at", "finished_at", "duration_ms", "pallet_id", "slot_number", "retry_count", "last_phase", "event_count", "warning", "source" };
            var sb = new StringBuilder(string.Join(",", keys)).Append("\r\n");
            foreach (var n in snapshot.Rows) sb.Append(string.Join(",", keys.Select(k => Cell(n![k]?.ToString())))).Append("\r\n");
            File.WriteAllText(dialog.FileName, sb.ToString(), new UTF8Encoding(true));
            ActionText.Text = "작업 로그 CSV를 저장했습니다 (최근 100건, 시각은 UTC): " + dialog.FileName;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "CSV 저장 실패"); }
    }

    void ReadLogs()
    {
        var output = new StringBuilder();
        foreach (string name in new[] { "server_cs.log", "server_cs.log.err", $"pc_events-{DateTime.UtcNow:yyyyMMdd}.log" })
        {
            output.AppendLine($"── {name} ──");
            try
            {
                using var file = new FileStream(At("logs/" + name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (file.Length > 65536) file.Seek(-65536, SeekOrigin.End);
                using var reader = new StreamReader(file, Encoding.UTF8);
                output.AppendLine(reader.ReadToEnd());
            }
            catch (FileNotFoundException) { output.AppendLine("아직 로그가 없습니다."); }
            catch (DirectoryNotFoundException) { output.AppendLine("아직 로그가 없습니다."); }
            catch (IOException) { output.AppendLine("로그를 읽는 중입니다. 잠시 후 다시 확인합니다."); }
        }
        string text = output.ToString();
        if (LogBox.Text != text)
        {
            double verticalOffset = LogBox.VerticalOffset;
            double horizontalOffset = LogBox.HorizontalOffset;
            bool atBottom = LogBox.Text.Length == 0 ||
                LogBox.VerticalOffset + LogBox.ViewportHeight >= LogBox.ExtentHeight - 2;
            int selectionStart = LogBox.SelectionStart;
            int selectionLength = LogBox.SelectionLength;
            LogBox.Text = text;
            LogBox.Select(Math.Min(selectionStart, text.Length),
                Math.Min(selectionLength, text.Length - Math.Min(selectionStart, text.Length)));
            LogBox.UpdateLayout();
            if (atBottom) LogBox.ScrollToEnd();
            else LogBox.ScrollToVerticalOffset(verticalOffset);
            LogBox.ScrollToHorizontalOffset(horizontalOffset);
        }
    }

    async Task<string> RunScript(string name)
    {
        var info = new ProcessStartInfo("powershell.exe") { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", At(name) }) info.ArgumentList.Add(arg);
        // The server that the start script launches inherits the output pipe of this script, so the pipe never reaches
        // end-of-file while the server runs. Collect lines as they arrive and stop waiting when the script itself exits.
        var text = new StringBuilder();
        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (text) text.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (text) text.AppendLine(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        // WaitForExit(milliseconds) returns when the script exits; WaitForExitAsync()/WaitForExit() would also wait for
        // the output pipe to close, which the running server keeps open.
        bool exited = await Task.Run(() => process.WaitForExit(40000));
        if (!exited)
        {
            if (!process.HasExited) process.Kill();
            throw new IOException("작업 결과 확인 시간이 초과됐습니다. 상단 서버 상태와 로그를 확인하세요.");
        }
        await Task.Delay(200);   // let the last lines arrive
        string result;
        lock (text) result = text.ToString().Trim();
        if (process.ExitCode != 0) throw new InvalidOperationException(result);
        return result;
    }

    async Task ControlAsync(string action)
    {
        if (busy) return;
        if (dirty && action != "stop") { ActionText.Text = "변경한 설정을 먼저 저장하거나 저장된 값을 불러오세요."; return; }
        busy = true; UpdateButtons();
        ActionText.Text = action == "stop" ? "서버를 종료하고 있습니다…" : "서버 실행을 준비하고 있습니다…";
        try
        {
            if (action is "stop" or "restart") await RunScript("stop_server_cs.ps1");
            if (action is "start" or "restart") await RunScript("start_server_cs.ps1");
            ActionText.Text = action == "stop" ? "서버를 종료했습니다." : "서버를 실행했습니다. 다른 PC·폰에서는 위의 접속 가능한 주소를 사용하세요.";
        }
        catch (Exception e) { ActionText.Text = "작업 실패: 로그를 확인하세요."; MessageBox.Show(this, e.Message, "서버 작업 결과"); }
        finally { busy = false; await RefreshAsync(); UpdateButtons(); }
    }
    async void Start_Click(object sender, RoutedEventArgs e) => await ControlAsync("start");
    async void Stop_Click(object sender, RoutedEventArgs e) => await ControlAsync("stop");
    async void Restart_Click(object sender, RoutedEventArgs e) => await ControlAsync("restart");
    void Folder_Click(object sender, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(At("logs")); Open(At("logs")); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "로그 폴더 열기 실패"); }
    }
    void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "열기 실패"); }
    }
    void Admin_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AdminWindow(EffectiveDbFile(), new Uri($"http://127.0.0.1:{savedPort}/"), At("manager_fingerprint.json")) { Owner = this };
        dialog.ShowDialog();
    }
}

// v5: one row of the work log grid (CAM1 supply gear / CAM3 loading job)
public sealed class JobRow
{
    public string JobId { get; }
    public string Time { get; }
    public string Station { get; }
    public string Title { get; }
    public string Status { get; }
    public string Slot { get; }
    public string Retry { get; }
    public string Duration { get; }
    public string Note { get; }
    public string Warning { get; }
    public Brush StatusBrush { get; }
    public string Detail => $"{JobId}\n{Note}" + (Warning.Length > 0 ? "\n⚠ " + Warning : "");

    static readonly Dictionary<string, string> Cause = new()
    {
        ["CAMERA"] = "카메라", ["WATCHDOG"] = "아두이노 통신 끊김", ["TIMEOUT"] = "응답 시간 초과", ["CONNECTION_LOST"] = "통신 끊김",
        ["EMERGENCY_STOP"] = "긴급 정지", ["SENSOR_UNSTABLE"] = "센서 불안정", ["PALLET_FULL"] = "팔레트 가득 참", ["CANCELLED"] = "작업 취소",
    };
    static readonly Dictionary<string, string> Events = new()
    {
        // worker PC (CAM3) event names
        ["OPERATION_STARTED"] = "작업 시작", ["PALLET_INSPECTED"] = "팔레트 확인", ["PICKUP_STARTED"] = "집기 시작", ["PICKUP_RETRY"] = "재시도", ["PICKUP_VERIFIED"] = "집기 확인",
        ["PLACEMENT_STARTED"] = "적재 시작", ["STAGE_UPDATE"] = "진행", ["PLACEMENT_INSPECTED"] = "적재 칸 확인", ["PLACEMENT_VERIFIED"] = "적재 확인", ["OPERATION_COMPLETED"] = "작업 종료",
        ["AUTOMATION_STOPPED"] = "자동 운전 정지", ["PALLET_REPLACED"] = "팔레트 교체", ["CONNECTION_CHANGED"] = "연결 변경", ["MOTORS_ENABLED"] = "모터 활성화", ["BELT_STARTED"] = "벨트 시작", ["BELT_STOPPED"] = "벨트 정지",
        ["OBJECT_DETECTED"] = "물체 감지", ["PALLET_CHECKED"] = "팔레트 확인", ["PICK_STARTED"] = "집기 시작", ["PICK_VERIFIED"] = "집기 확인", ["PICK_RETRY"] = "재시도",
        ["PLACE_STARTED"] = "적재 시작", ["PLACE_PHASE"] = "단계 변경", ["PLACE_VERIFIED"] = "적재 확인", ["JOB_FINISHED"] = "작업 종료", ["JOB_STOPPED"] = "정지", ["JOB_ERROR"] = "오류",
        ["SUPPLY_GEAR_DONE"] = "기어 공급", ["SUPPLY_OPERATOR_ACTION"] = "운영자 조작", ["SUPPLY_SESSION_STARTED"] = "운전 시작",
    };
    static readonly Dictionary<string, string> Results = new()
    {
        ["SUCCESS"] = "성공", ["DETECTED"] = "감지", ["OK"] = "정상", ["FULL"] = "가득 참", ["STARTED"] = "시작", ["FAILED"] = "실패", ["UNVERIFIABLE"] = "확인 불가", ["RETRY"] = "재시도",
        ["PICK_FAILED"] = "집기 실패", ["PLACE_FAILED"] = "적재 실패", ["UNVERIFIED"] = "확인 불가", ["STOPPED"] = "정지", ["ERROR"] = "오류", ["COMPLETED"] = "완료", ["ABORTED"] = "중단",
        ["CONFIRMED"] = "확인", ["INFERRED_SUCCESS"] = "추정 성공(D22)", ["COMMAND_ACK"] = "명령 응답", ["INFO"] = "정보", ["CANCELLED"] = "취소", ["CONNECTED"] = "연결", ["DISCONNECTED"] = "해제", ["UNKNOWN"] = "확인 불가",
    };
    static readonly Dictionary<string, string> Phases = new()
    {
        ["VIA"] = "경유", ["ABOVE_SLOT"] = "칸 위", ["LOWERING"] = "내려놓기", ["GRIPPER_OPEN"] = "집게 열림", ["RETREAT"] = "후퇴",
    };
    static readonly Dictionary<string, string> LastPhase = new()
    {
        ["PICK"] = "집기", ["PICK_CHECK"] = "집기 확인", ["PICK_RETRY"] = "재시도", ["PLACE"] = "적재", ["PLACE_CHECK"] = "적재 확인", ["PALLET_CHECK"] = "팔레트 확인",
    };

    public static string EventText(string type) => Events.TryGetValue(type, out var v) ? v : type;
    public static string ResultText(string r) => Results.TryGetValue(r, out var v) ? v : r;
    public static string Phase(string p) => Phases.TryGetValue(p, out var v) ? v : p;
    public static string Dur(long ms) { long s = (long)Math.Round(ms / 1000.0); return s < 60 ? $"{s}초" : $"{s / 60}분 {s % 60}초"; }

    public static string Local(string utc, string format) =>
        DateTime.TryParse(utc, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var date)
            ? date.ToLocalTime().ToString(format) : utc;

    public JobRow(JsonNode n)
    {
        string V(string key) => n[key]?.ToString() ?? "";
        JobId = V("job_id");
        string st = V("station");
        Station = st == "CAM1_SUPPLY" ? "공급부" : "적재부";
        string seq = V("seq_no");
        Title = st == "CAM1_SUPPLY" ? (seq.Length > 0 ? $"{seq}번째 기어" : JobId) : (seq.Length > 0 ? $"작업 {seq}" : JobId);
        string status = V("status");
        bool stale = status == "RUNNING" && DateTime.TryParse(V("updated_at"), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var upd) && (DateTime.UtcNow - upd).TotalMinutes > 10;
        Status = stale ? "기록 끊김" : status switch { "RUNNING" => "진행 중", "COMPLETED" => "완료", "FAILED" => "실패", "STOPPED" => "중단", "ERROR" => "오류", _ => status };
        StatusBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(status switch
            { "COMPLETED" => "#2E7D32", "FAILED" => "#D32F3F", "STOPPED" => "#6D4AC2", "ERROR" => "#D9262C", _ => "#B7791F" }));
        Time = Local(V("started_at"), "MM-dd HH:mm:ss");
        Slot = V("slot_number").Length > 0 ? V("slot_number") : "—";
        Retry = st == "CAM3_LOAD" ? (V("retry_count").Length > 0 ? V("retry_count") : "0") : "—";
        Duration = long.TryParse(V("duration_ms"), out var ms) ? Dur(ms) : "—";
        string cause = V("abort_cause").Length > 0 ? (Cause.TryGetValue(V("abort_cause"), out var c) ? c : V("abort_cause")) : "";
        string why = status != "COMPLETED" ? V("failure_reason") : "";
        var parts = new List<string>();
        if (V("mode").Length > 0) parts.Add(V("mode") switch { "CONTINUOUS" => "연속", "SINGLE" => "1회", "AUTO" => "자동", "MANUAL" => "수동", var m => m });
        if (cause.Length > 0 && !why.Contains(cause)) parts.Add(cause);
        if (why.Length > 0) parts.Add(why);
        if (status == "RUNNING") parts.Add((LastPhase.TryGetValue(V("last_phase"), out var lp) ? lp : Phases.TryGetValue(V("last_phase"), out var ph) ? ph : "대기") + " 단계");
        if (V("source") == "TEST") parts.Add("(TEST)");
        Note = parts.Count == 0 ? "이상 없음" : string.Join(" · ", parts);
        Warning = V("warning");
        if (Warning.Length > 0) Title += " ⚠";
    }
}
