using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace VisionCell.Wpf;

public partial class MainWindow
{
    public static readonly RoutedUICommand AdminSensorSettingsCommand =
        new("관리자 설정", nameof(AdminSensorSettingsCommand), typeof(MainWindow));
    private readonly FingerprintSensor _fingerprint = new();
    private readonly CancellationTokenSource _loginLifetime = new();
    private FingerprintSettings _fingerprintSettings = FingerprintSettings.Load();
    private string? _workerId;
    private Uri? _workerAddress;
    private DateTime _ignoreFingerUntil;
    private Task _workerAuthentication = Task.CompletedTask;

    private void InitializeWorkerLogin()
    {
        CommandBindings.Add(new CommandBinding(AdminSensorSettingsCommand, (_, _) => ShowAdminSensorSettings(),
            (_, e) => e.CanExecute = !_closing && Station.WorkspaceEnabled && !Station.WorkerLoginPending));
        _fingerprint.StateChanged += () => OnUi(ShowSensorState);
        _fingerprint.Matched += slot => OnUi(() => StartFingerLogin(slot));
        _fingerprint.NotMatched += () => OnUi(() =>
        {
            if (CanReadFinger && !Station.LoggedIn)
                Station.ShowFingerprintStatus("등록되지 않은 지문입니다. 손가락을 다시 올려주세요.");
        });
        Loaded += (_, _) =>
        {
            ShowSensorState();
            _fingerprint.Start(_fingerprintSettings.Port);
        };
        Station.DeviceSessionEnded += EndWorkerSession;
    }

    private bool CanAuthenticateWorker => !_closing && Station.WorkspaceEnabled
        && !Station.WorkerLoginPending
        && (!Station.LoggedIn || (_workerId is not null && _server?.SessionClient is null));

    private bool CanReadFinger => CanAuthenticateWorker && !ComponentDispatcher.IsThreadModal && IsActive
        && DateTime.UtcNow >= _ignoreFingerUntil;

    private void OnUi(Action action)
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => { if (!_closing) action(); });
    }

    private void EndWorkerSession()
    {
        _ignoreFingerUntil = DateTime.UtcNow.AddSeconds(3);
        _workerId = null;
        _workerAddress = null;
        Station.SetOperator("");
        Station.RequireWorkerReauthentication(false);
        if (!_closing) ShowSensorState();
        if (!_closing) _server?.EndMonitoring();
    }

    private const string BadSavedSecret = "관리자 설정에서 지문센서 인증 정보를 확인하세요.";

    private void ShowSensorState()
    {
        var state = _fingerprint.State;
        Station.SetFingerprintConnection(state);
        Station.ShowFingerprintStatus(state switch
        {
            SensorState.Ready when !FingerprintSettings.LooksLikeSecret(_fingerprintSettings.Secret()) => BadSavedSecret,
            SensorState.Ready => "센서에 손가락을 올려주세요.",
            SensorState.Fault => "센서 연결을 확인해주세요.",
            _ => string.Empty
        });
    }

    private void StartFingerLogin(int slot)
    {
        if (slot < 1 || !CanReadFinger) return;
        var settings = _fingerprintSettings;
        if (settings.Address is not { } address || settings.Secret() is not { } secret || !FingerprintSettings.LooksLikeSecret(secret))
        {
            Station.ShowFingerprintStatus(BadSavedSecret);
            return;
        }
        _workerAuthentication = FingerLoginAsync(address, settings.DeviceId, secret, slot);
    }

    private async Task FingerLoginAsync(Uri address, string device, string secret, int slot)
    {
        Station.ShowFingerprintStatus("중앙 서버에서 지문을 확인하고 있습니다.");
        var token = _loginLifetime.Token;
        string? previousWorker = _workerId;
        bool renewal = Station.LoggedIn;
        Station.SetWorkerLoginPending(true);
        try
        {
            var signIn = await WorkerAccount.FingerAsync(address, device, secret, slot, token);
            bool transferred = false;
            try
            {
                await _serverCleanup;
                if (_closing || token.IsCancellationRequested || !Station.WorkspaceEnabled || Station.LoggedIn != renewal ||
                    (renewal && (_workerAddress != signIn.Address || _workerId != previousWorker || !string.Equals(signIn.Session.UserId, previousWorker, StringComparison.Ordinal))))
                {
                    Station.ShowFingerprintStatus("현재 작업자와 같은 지문으로 다시 인증하세요.");
                    return;
                }

                var server = GetServerWindow();
                transferred = true;
                try { await server.AdoptWorkerSessionAsync(signIn.Client, signIn.Session); }
                catch
                {
                    if (!renewal && !_closing && ReferenceEquals(_server, server)) server.EndMonitoring();
                    throw;
                }
                if (_closing || token.IsCancellationRequested || !Station.WorkspaceEnabled || Station.LoggedIn != renewal ||
                    !ReferenceEquals(server.SessionClient, signIn.Client))
                {
                    if (ReferenceEquals(server.SessionClient, signIn.Client)) server.EndMonitoring();
                    Station.ShowFingerprintStatus("작업자 로그인이 중단되었습니다. 지문을 다시 올려주세요.");
                    return;
                }

                _workerId = signIn.Session.UserId;
                _workerAddress = signIn.Address;
                Station.SetOperator(signIn.Username);
                Station.RequireWorkerReauthentication(false);
                if (!renewal) Station.EnterFingerprintSession();
            }
            finally
            {
                if (!transferred) await WorkerAccount.CloseAsync(signIn.Client);
            }
        }
        catch (Exception error) when (WorkerAccount.IsExpected(error))
        {
            if (!_closing) Station.ShowFingerprintStatus(WorkerAccount.Explain(error, finger: true));
        }
        finally
        {
            _ignoreFingerUntil = DateTime.UtcNow.AddSeconds(2);
            Station.SetWorkerLoginPending(false);
        }
    }
}
