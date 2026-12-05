namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    public bool FingerprintConnected { get; private set; }
    public string FingerprintConnectionLabel { get; private set; } = "외장 지문센서 미연결";
    public string FingerprintNotice { get; private set; } = "";
    public string OperatorLabel { get; private set; } = "";
    public bool WorkerReauthenticationRequired { get; private set; }
    internal bool WorkerLoginPending { get; private set; }

    internal void SetWorkerLoginPending(bool pending)
    {
        WorkerLoginPending = pending;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    internal void RequireWorkerReauthentication(bool required)
    {
        WorkerReauthenticationRequired = required;
        Changed(nameof(WorkerReauthenticationRequired));
    }

    internal void SetOperator(string name)
    {
        OperatorLabel = name;
        Changed(nameof(OperatorLabel));
    }

    internal void SetFingerprintConnection(SensorState state)
    {
        FingerprintConnected = state == SensorState.Ready;
        FingerprintConnectionLabel = state switch
        {
            SensorState.Ready => "외장 지문센서 연결됨",
            SensorState.Connecting => "외장 지문센서 연결 중",
            _ => "외장 지문센서 미연결"
        };
        Changed(nameof(FingerprintConnected));
        Changed(nameof(FingerprintConnectionLabel));
    }

    internal void ShowFingerprintStatus(string message)
    {
        FingerprintNotice = message;
        Changed(nameof(FingerprintNotice));
    }
}
