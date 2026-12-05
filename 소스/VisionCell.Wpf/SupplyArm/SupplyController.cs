using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionCell.Supply;

namespace VisionCell.Wpf;

/// <summary>Owns the single CAM1 station on the application's UI dispatcher.</summary>
public sealed class SupplyController : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly SupplyHistory history = new();
    // The self-extracting WPF bundle sets BaseDirectory to its private extraction cache.
    private readonly string calibration = Path.Combine(
        Environment.ProcessPath is { } executable &&
        !string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(executable)! : AppContext.BaseDirectory, "calibration");
    private readonly string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VisionCell", "CAM1");
    private string EndpointFile => Path.Combine(data, "endpoint.json");
    private string TeachingPathFile => Path.Combine(data, "teaching-path-v1.txt");
    private Cam1Settings? defaults;
    private Endpoint? stationEndpoint;
    private Endpoint? rememberedEndpoint;
    private string rememberedToken = "";
    private static readonly Endpoint FixedEndpoint = new("192.168.1.40", 8775, 8776);
    private SupplyStation? station;
    private Task? preparation, stopping, disconnecting, disposal;
    private CancellationTokenSource? connectCancellation;
    private bool sessionOpen, initializing, waitingForPermit, permit, disposed;
    private bool automaticPermit;
    private string message = "CAM1 티칭 파일 대기";
    public string? Notice { get; private set; }
    public ICommand InitializeCommand { get; }

    public SupplyController()
    {
        ArmConnection.PropertyChanged += (_, _) => Changed(nameof(ConnectionLabel));
        CameraConnection.PropertyChanged += (_, _) => Changed(nameof(ConnectionLabel));
        InitializeCommand = new UiCommand(async _ =>
        {
            try { await InitializeAsync(); }
            catch (Exception ex) { Report(ex.Message, warning: true); }
        });
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    internal event Action<SupplyReport>? GearEnded;
    internal event Action<string>? DeviceFault;
    internal event Action? Recovered;
    public SupplyStatus? Status => station?.Status;
    public bool IsSimulation => Status?.IsSimulation == true;
    public BitmapSource? CurrentFrame => station?.CurrentFrame;
    internal DateTimeOffset? LastFrameReceived => station?.LastFrameReceived;
    internal DateTimeOffset? LastControlResponse => station?.LastControlResponse;
    public SupplyMonitor? View => station?.View;
    public string Host => FixedEndpoint.Host;
    public string ControlPort => FixedEndpoint.ControlPort.ToString(CultureInfo.InvariantCulture);
    public string CameraPort => FixedEndpoint.CameraPort.ToString(CultureInfo.InvariantCulture);
    internal string TokenForEndpoint => rememberedEndpoint == FixedEndpoint ? rememberedToken : "";
    public string TeachingFile { get; private set; } = "";
    public string TeachingName => TeachingFile.Length == 0 ? "티칭 파일 미선택" : Path.GetFileName(TeachingFile);

    public bool Engaged => sessionOpen || connectCancellation is not null || initializing ||
        stopping is not null || disconnecting is not null || Status?.Running == true;
    public bool CanConnect => !disposed && disposal is null && preparation is null && !Engaged && defaults is not null && View is not null;
    public bool CanReload => !disposed && disposal is null && preparation is null && !Engaged;
    public bool CanChooseTeaching => CanReload && defaults is not null;
    public bool CanDisconnect => !disposed && disposal is null && disconnecting is null &&
        (sessionOpen || connectCancellation is not null || initializing || Status?.Running == true);
    public bool CanInitialize => sessionOpen && preparation is null && stopping is null && disconnecting is null &&
        disposal is null && station?.CanInitialize == true;
    public bool CanResumeMainCamera => sessionOpen && stopping is null && disconnecting is null &&
        disposal is null && station?.CanResumeMainCamera == true;
    public Func<bool>? PrepareMainCameraResume() => CanResumeMainCamera ? station!.PrepareMainCameraResume() : null;
    public bool NeedsInitialPose => CanInitialize && station?.NeedsInitialPose == true;
    public bool CanPauseMainLine => sessionOpen && stopping is null && disconnecting is null &&
        disposal is null && station?.CanPauseMainLine == true;
    public bool PalletHoldConfirmed => CanPauseMainLine && station!.PalletHoldConfirmed;
    public bool CanReleaseMainHold => CanPauseMainLine && station!.CanReleaseMainHold;
    public bool CanHoldOnEmergency => CanPauseMainLine && station!.CanHoldOnEmergency;
    public Func<bool>? PrepareEmergencyReset() => CanHoldOnEmergency ? station!.PrepareEmergencyReset() : null;
    public Task EmergencyStopAsync() => CanHoldOnEmergency ? station!.PauseMainLineAsync(emergency: true) : AbortAsync();
    public Task PauseMainLineAsync() => CanPauseMainLine ? station!.PauseMainLineAsync() : AbortAsync();
    public Task<Func<bool>?> PrepareMainHoldResumeAsync() => CanPauseMainLine
        ? station!.PrepareMainHoldResumeAsync() : Task.FromResult<Func<bool>?>(null);

    public bool CanGrantPermit => !automaticPermit && waitingForPermit && !permit && stopping is null && disconnecting is null &&
        disposal is null && Status?.LineRunning == true;
    public string ConnectionLabel
    {
        get
        {
            return $"로봇팔 {ArmConnection.Status}  ·  CAM1 {CameraConnection.Status}";
        }
    }
    public ConnectionDisplay ArmConnection { get; } = new();
    public ConnectionDisplay CameraConnection { get; } = new();
    public bool SessionOpen => sessionOpen;
    internal bool ClosingSession => disconnecting is not null || disposal is not null;
    public string Summary
    {
        get
        {
            if (Status is not { } s) return "CAM1 장비 미연결";
            var phase = sessionOpen && !s.ReadyToSupply && !s.Running && !string.IsNullOrWhiteSpace(s.Detail)
                ? s.Detail : s.Phase;
            return $"Pi {(s.PiConnected ? "연결" : "대기")}  ·  Arduino {(s.ArduinoResponding ? "응답" : "대기")}  ·  CAM1 {(s.CameraLive ? "수신" : "대기")}  ·  {phase}";
        }
    }
    public string Message => message;
    public string PermitMessage => automaticPermit ? "메인 연속 공급 중 · 공급 허가 자동 처리" :
        permit ? "다음 1개 공급 허가됨" : CanGrantPermit ? "컨베이어 투입 가능 여부를 확인하세요." : "";

    public Task LoadAsync()
    {
        dispatcher.VerifyAccess();
        if (disposal is not null || disposed || View is not null) return Task.CompletedTask;
        return preparation ??= PrepareAsync(LoadStationAsync);
    }

    private async Task LoadStationAsync()
    {
        Report("CAM1 티칭 파일을 불러오는 중입니다.");
        var settingsFile = Path.Combine(calibration, "cam1.settings.json");
        var settings = await Task.Run(() => Cam1Settings.Load(settingsFile));
        var endpoint = FixedEndpoint;
        string? endpointWarning = null;
        try
        {
            if (File.Exists(EndpointFile))
            {
                var connection = JsonSerializer.Deserialize<SavedConnection>(await File.ReadAllTextAsync(EndpointFile))
                    ?? throw new InvalidDataException();
                var saved = new Endpoint(connection.Host, connection.ControlPort, connection.CameraPort).Validated();
                if (connection.SimulatedRelay || saved != endpoint)
                {
                    endpointWarning = "고정 CAM1 실장비의 토큰을 다시 등록하세요.";
                }
                else
                {
                    rememberedEndpoint = saved;
                    rememberedToken = connection.ReadToken(saved);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            endpointWarning = "저장된 접속 정보를 읽지 못해 배포 기본값을 표시합니다.";
        }
        defaults = settings;
        Changed(nameof(TokenForEndpoint));
        var defaultPath = Path.Combine(IntegrationPaths.Root, "teaching-arm-v1.json");
        string? path = null;
        try
        {
            var saved = File.Exists(TeachingPathFile) ? (await File.ReadAllTextAsync(TeachingPathFile)).Trim() : null;
            path = string.IsNullOrWhiteSpace(saved) ? defaultPath : saved;
            await OpenStationAsync(endpoint, path);
        }
        catch (Exception ex) when (ex is Teaching.Core.TeachingException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            await OpenStationAsync(endpoint, null);
            Report($"티칭 파일을 불러오지 못했습니다. {ex.Message} 연결 설정에서 파일을 다시 선택하세요.", warning: true);
            return;
        }
        Report(endpointWarning ?? (path is null ? "CAM1 모니터링 대기" : "CAM1 티칭 파일을 불러왔습니다. 장비에 연결하세요."), warning: endpointWarning is not null);
    }

    public Task SelectTeachingAsync(string path)
    {
        dispatcher.VerifyAccess();
        if (!CanChooseTeaching) throw new InvalidOperationException("장비 연결을 해제한 뒤 티칭 파일을 선택하세요.");
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var endpoint = FixedEndpoint;
        return preparation = PrepareAsync(async () =>
        {
            await OpenStationAsync(endpoint, path, remember: true);
            Report("선택한 티칭 파일과 카메라 프로필을 불러왔습니다.");
        });
    }

    private async Task OpenStationAsync(Endpoint endpoint, string? path, bool remember = false)
    {
        if (path is not null) path = Path.GetFullPath(path);
        var settings = defaults! with { Host = endpoint.Host, ControlPort = endpoint.ControlPort, CameraPort = endpoint.CameraPort };
        var next = path is null ? SupplyStation.OpenForMonitoring(settings, history) :
            await SupplyStation.OpenAsync(settings, path, history);
        try
        {
            if (remember && path is not null)
            {
                var packaged = Path.Combine(IntegrationPaths.Root, "teaching-arm-v1.json");
                string preference = string.Equals(path, packaged, StringComparison.OrdinalIgnoreCase) ? "" : path;
                await Task.Run(() => SaveSetting(TeachingPathFile, preference));
            }
            await ReleaseStationAsync();
        }
        catch { await next.DisposeAsync(); throw; }
        station = next;
        stationEndpoint = endpoint;
        TeachingFile = path ?? "";
        station.View.ShowHeader = false;
        station.StatusChanged += OnStatusChanged;
        station.FrameChanged += OnFrameChanged;
        station.GearStarted += OnGearStarted;
        station.GearEnded += OnGearEnded;
        station.DeviceFault += OnDeviceFault;
        station.Recovered += OnRecovered;
        Changed(nameof(View), nameof(Status), nameof(CurrentFrame), nameof(TeachingFile), nameof(TeachingName));
        NotifyState();
    }

    public Task ConnectAsync(string token, CancellationToken session = default)
    {
        dispatcher.VerifyAccess();
        session.ThrowIfCancellationRequested();
        if (!CanConnect) throw new InvalidOperationException("CAM1 연결 상태를 확인하세요.");
        var endpoint = FixedEndpoint;
        ArmConnection.Begin();
        CameraConnection.Begin();
        connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(session);
        var cancellation = connectCancellation.Token;
        preparation = PrepareAsync(async () =>
        {
            Report("CAM1 장비에 연결하는 중입니다.");
            if (endpoint != stationEndpoint) await OpenStationAsync(endpoint, TeachingFile.Length == 0 ? null : TeachingFile);
            cancellation.ThrowIfCancellationRequested();
            await station!.ConnectAsync(token, cancellation);
            sessionOpen = true;
            try
            {
                if (rememberedToken != token || rememberedEndpoint != endpoint)
                    SaveToken(token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                Report("장비에 연결했습니다. 연결 정보를 저장하지 못해 다음 실행 때 토큰을 다시 입력해야 할 수 있습니다.", warning: true);
                return;
            }
            Report(TeachingFile.Length == 0 ? "장비 연결 완료. 공급하려면 연결 해제 후 티칭 파일을 선택하세요." :
                "장비 연결 완료. 작업 영역을 확인한 후 초기 자세를 실행하세요.");
        });
        NotifyState();
        return preparation;
    }

    internal void SaveToken(string token)
    {
        if (token.Length is < 16 or > 64 || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new InvalidDataException("CAM1 토큰은 영문·숫자·밑줄·하이픈 16~64자로 입력하세요.");
        var connection = SavedConnection.Create(FixedEndpoint, token);
        SaveSetting(EndpointFile, JsonSerializer.Serialize(connection));
        rememberedEndpoint = FixedEndpoint;
        rememberedToken = token;
        Changed(nameof(TokenForEndpoint));
    }

    public Task InitializeAsync()
    {
        dispatcher.VerifyAccess();
        if (!CanInitialize) throw new InvalidOperationException("초기 자세 실행에 필요한 장비 상태를 확인하세요.");
        initializing = true;
        preparation = PrepareAsync(async () =>
        {
            if (stopping is not null || disconnecting is not null || disposal is not null)
                throw new OperationCanceledException("초기 자세 실행이 취소되었습니다.");
            Report("초기 자세로 이동하는 중입니다.");
            await station!.InitializeAsync();
            Report("초기 자세 이동 완료");
        });
        NotifyState();
        return preparation;
    }

    private async Task PrepareAsync(Func<Task> action)
    {
        // Publish the shared task before bindings or station events can reenter the host.
        await Task.Yield();
        NotifyState();
        try { await action(); }
        catch (Exception ex) { Report(ex.Message, warning: true); throw; }
        finally
        {
            connectCancellation?.Dispose();
            connectCancellation = null;
            initializing = false;
            preparation = null;
            NotifyState();
        }
    }

    public async Task<SupplyResult> RunLineAsync(bool continuousSupply = false)
    {
        dispatcher.VerifyAccess();
        if (!sessionOpen || preparation is not null || stopping is not null || disconnecting is not null ||
            disposal is not null || station?.Status.CanStartMainLine != true)
            throw new InvalidOperationException("CAM1 연결·초기 자세·실시간 영상 및 공급 준비 상태를 확인하세요.");
        automaticPermit = continuousSupply;
        ResetPermit();
        try
        {
            Report(automaticPermit ? "메인 연속 공급 중 · 공급 허가 자동 처리" :
                "메인 자동 운전 중 · 다음 기어의 공급 허가를 기다립니다.");
            var result = await station.RunLineAsync(CheckPermit);
            Report($"{result.Detail} · 공급 {result.Completed}개");
            return result with { Detail = SupplyOperatorText.Describe(result.Detail) };
        }
        finally { automaticPermit = false; ResetPermit(); NotifyState(); }
    }

    private bool CheckPermit()
    {
        if (stopping is not null || disconnecting is not null || disposal is not null) return false;
        if (automaticPermit) return true;
        if (!permit && !waitingForPermit)
        {
            waitingForPermit = true;
            Changed(nameof(CanGrantPermit), nameof(PermitMessage));
        }
        return permit;
    }

    public void GrantNextGear()
    {
        dispatcher.VerifyAccess();
        if (!CanGrantPermit) return;
        waitingForPermit = false;
        permit = true;
        Changed(nameof(CanGrantPermit), nameof(PermitMessage));
    }

    // The module checks twice before motion. Consume once when that gear actually starts.
    private void OnGearStarted(object? sender, EventArgs args) => ResetPermit();
    private void OnGearEnded(SupplyReport report) => GearEnded?.Invoke(report);
    private void OnDeviceFault(string code) => DeviceFault?.Invoke(code);
    private void OnRecovered() => Recovered?.Invoke();
    private void ResetPermit()
    {
        permit = waitingForPermit = false;
        Changed(nameof(CanGrantPermit), nameof(PermitMessage));
    }

    public Task AbortAsync()
    {
        dispatcher.VerifyAccess();
        if (disposed) return Task.CompletedTask;
        if (disconnecting is not null) return disconnecting;
        return stopping ??= StopAsync();
    }

    private async Task StopAsync()
    {
        await Task.Yield();
        ResetPermit();
        NotifyState();
        try
        {
            connectCancellation?.Cancel();
            if (station is not null && (sessionOpen || initializing || Status?.Running == true))
                await station.AbortAsync(requireStopReply: sessionOpen);
            await WaitForPreparationAsync();
        }
        finally { stopping = null; NotifyState(); }
    }

    public Task DisconnectAsync()
    {
        dispatcher.VerifyAccess();
        if (disposed) return Task.CompletedTask;
        ArmConnection.End();
        CameraConnection.End();
        return disconnecting ??= CloseSessionAsync();
    }

    private async Task CloseSessionAsync()
    {
        await Task.Yield();
        ResetPermit();
        NotifyState();
        try
        {
            connectCancellation?.Cancel();
            try
            {
                if (stopping is not null) await stopping;
                else if (initializing && station is not null) await station.AbortAsync();
            }
            finally
            {
                await WaitForPreparationAsync();
                try { if (station is not null && sessionOpen) await station.DisconnectAsync(); }
                finally { sessionOpen = false; }
            }
            Report("CAM1 장비 연결 해제");
        }
        catch (Exception ex) { Report(ex.Message, warning: true); throw; }
        finally { disconnecting = null; NotifyState(); }
    }

    private async Task WaitForPreparationAsync()
    {
        if (preparation is not { } pending) return;
        // The initiating action already reports its failure. Shutdown must still release the station.
        try { await pending; } catch (Exception) { }
    }

    public ValueTask DisposeAsync()
    {
        dispatcher.VerifyAccess();
        return new ValueTask(disposal ??= DisposeStationAsync());
    }

    private async Task DisposeStationAsync()
    {
        await Task.Yield();
        try { await DisconnectAsync(); }
        finally
        {
            try { await ReleaseStationAsync(); }
            finally { disposed = true; NotifyState(); }
        }
    }

    private async Task ReleaseStationAsync()
    {
        if (station is not { } old) return;
        old.StatusChanged -= OnStatusChanged;
        old.FrameChanged -= OnFrameChanged;
        old.GearStarted -= OnGearStarted;
        old.GearEnded -= OnGearEnded;
        old.DeviceFault -= OnDeviceFault;
        old.Recovered -= OnRecovered;
        station = null;
        stationEndpoint = null;
        Changed(nameof(View), nameof(Status), nameof(CurrentFrame));
        await old.DisposeAsync();
    }

    private void OnStatusChanged(object? sender, EventArgs args)
    {
        if (Status is { PiConnected: true, ArduinoResponding: true }) ArmConnection.Received();
        Changed(nameof(Status));
        NotifyState();
    }
    private void OnFrameChanged(object? sender, EventArgs args)
    {
        if (CurrentFrame is not null) CameraConnection.Received();
        Changed(nameof(CurrentFrame));
    }
    internal void Report(string text, bool warning = false)
    {
        message = SupplyOperatorText.Describe(text);
        Notice = warning ? message : null;
        Changed(nameof(Message), nameof(Notice), nameof(Summary));
    }
    private void NotifyState() => Changed(nameof(Engaged), nameof(Summary), nameof(ConnectionLabel), nameof(SessionOpen), nameof(CanConnect),
        nameof(CanReload), nameof(CanChooseTeaching), nameof(CanInitialize), nameof(NeedsInitialPose), nameof(CanDisconnect), nameof(CanGrantPermit), nameof(PermitMessage));
    private void Changed(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private void SaveSetting(string path, string content)
    {
        Directory.CreateDirectory(data);
        var temp = Path.Combine(data, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private sealed record SavedConnection(string Host, int ControlPort, int CameraPort, string? ProtectedToken = null, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool SimulatedRelay = false)
    {
        public static SavedConnection Create(Endpoint endpoint, string token)
        {
            var clear = Encoding.UTF8.GetBytes(token);
            try
            {
                var encrypted = ProtectedData.Protect(clear, endpoint.TokenContext(), DataProtectionScope.CurrentUser);
                return new(endpoint.Host, endpoint.ControlPort, endpoint.CameraPort, Convert.ToBase64String(encrypted));
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }

        public string ReadToken(Endpoint endpoint)
        {
            if (ProtectedToken is not { Length: > 0 and <= 4096 }) return "";
            try
            {
                var clear = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedToken), endpoint.TokenContext(),
                    DataProtectionScope.CurrentUser);
                try { return Encoding.UTF8.GetString(clear); }
                finally { CryptographicOperations.ZeroMemory(clear); }
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException) { return ""; }
        }
    }

    private sealed record Endpoint(string Host, int ControlPort, int CameraPort)
    {
        internal byte[] TokenContext() => Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"VisionCell.CAM1\n{Host.ToUpperInvariant()}\n{ControlPort}\n{CameraPort}"));
        public Endpoint Validated()
        {
            if (Uri.CheckHostName(Host) == UriHostNameType.Unknown || ControlPort is < 1 or > 65535 ||
                CameraPort is < 1 or > 65535 || ControlPort == CameraPort)
                throw new InvalidDataException("Pi 주소와 서로 다른 제어·영상 포트(1~65535)를 입력하세요.");
            return this;
        }
    }
}
