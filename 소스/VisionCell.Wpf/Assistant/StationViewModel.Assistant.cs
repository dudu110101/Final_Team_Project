using VisionCell.Wpf.Assistant;
using VisionCell.Wpf.Models;

namespace VisionCell.Wpf;

public sealed partial class StationViewModel
{
    private readonly AssistantAgvHistory _assistantAgvHistory = new();
    public AssistantPanelState AssistantPanel { get; } = new();

    private Location? _assistantReturn;

    // Opening the assistant from another screen switches to the camera overview; closing it returns there.
    internal void ShowAssistantOverview()
    {
        var monitor = new Location(Screen.Monitor);
        _assistantReturn = _location == monitor ? null : _location;
        Navigate(monitor);
    }

    internal void RestoreAfterAssistant()
    {
        if (_assistantReturn is not { } back) return;
        _assistantReturn = null;
        if (_location == new Location(Screen.Monitor) && _navigation.TryPeek(out var previous) && previous == back) Back();
    }

    internal (bool Running, bool Emergency) AssistantLine()
    {
        bool physicalSupply = Supply.Engaged && !Supply.IsSimulation;
        return (DeviceCommunicationEnabled && physicalSupply && Running,
            DeviceCommunicationEnabled && EmergencyWarning &&
            (physicalSupply || LoadingArmConnection.IsOnline || Fleet[1].LiveReading is not null));
    }

    internal void ClearAssistantAgvHistory() => _assistantAgvHistory.Clear();

    private void ObserveAssistantAgv2(Agv2Snapshot snapshot)
    {
        try { _assistantAgvHistory.Append(snapshot, DateTimeOffset.Now); }
        catch (Exception) { }
    }

    internal AssistantLive ReadAssistantLive(DateTimeOffset now, long afterAgvRevision = 0, long afterCameraRevision = 0)
    {
        var alarms = _cam1Telemetry.ActiveAlarmIds();
        var cam1 = Supply.SessionOpen && !Supply.IsSimulation ? Supply.Status : null;
        var supplyFrame = cam1 is not null ? Supply.LastFrameReceived : null;
        var supplyControl = cam1 is not null ? Supply.LastControlResponse : null;
        bool supplyVideo = cam1?.CameraLive == true && IsFresh(supplyFrame, now, TimeSpan.FromSeconds(9));
        bool supplyRelay = cam1?.PiConnected == true && IsFresh(supplyControl, now, TimeSpan.FromSeconds(9));
        bool supplyArm = cam1 is { PiConnected: true, ArduinoResponding: true } && IsFresh(supplyControl, now, TimeSpan.FromSeconds(9));
        bool supplyFault = cam1 is not null && (SupplyVideoLost || Supply.CameraConnection.IsLost ||
            alarms.Any(alarm => alarm.Code != "ESTOP"));
        var supplyState = supplyFault ? ObservationState.Fault : !supplyVideo || !supplyArm ? ObservationState.Unavailable :
            cam1 is { WaitingForCameraStart: true } or { Phase: "정지됨" } ? ObservationState.Stopped :
            cam1 is { Running: true, OperatorPaused: false } ? ObservationState.Running : ObservationState.Waiting;
        string supplyDetail = cam1 is null ? "실제 공급부 세션의 현재 응답 미확인" :
            $"카메라 {AssistantRecordText.Video(supplyVideo)} · 라파 중계 {AssistantRecordText.Reply(supplyRelay)} · " +
            $"아두이노 {AssistantRecordText.Reply(supplyArm)}" + (supplyVideo && supplyArm ? $" · {SupplyPhase(cam1)}" : "");

        bool upper = Fresh(Cam2.Connection) && Cam2.CameraReady;
        bool side = Fresh(Cam2.Height.Connection);
        bool inspection = upper && side;
        var inspectionState = _cam2VideoLost || Cam2.Connection.IsLost || Cam2.Height.Connection.IsLost ? ObservationState.Fault :
            !inspection ? ObservationState.Unavailable : Cam2.ProcessPhase is "appearance" or "height" ? ObservationState.Running : ObservationState.Waiting;
        string inspectionDetail = $"상단 {AssistantRecordText.Video(upper)} · 측면 {AssistantRecordText.Video(side)}" +
            (inspection ? Cam2.ProcessPhase switch { "appearance" => " · 외관 검사", "height" => " · 높이 검사", "height_wait" => " · 높이 대기", _ => "" } : "");

        bool loadingVideo = LoadingCameraFeed.State == FeedState.Online &&
            IsFresh(LoadingCameraFeed.LastReceived, now, LiveFeed.LoadingFrameLifetime);
        bool loadingArm = Fresh(LoadingArmConnection);
        var loadingState = _cam3VideoLost || LoadingCameraFeed.Connection.IsLost || LoadingArmConnection.IsLost ? ObservationState.Fault :
            !loadingVideo || !loadingArm ? ObservationState.Unavailable :
            _loadingStopped ? ObservationState.Stopped : _loadingActive ? ObservationState.Running :
            _loadingArmed ? ObservationState.Waiting : ObservationState.Stopped;
        string loadingProcess = loadingState switch
        {
            ObservationState.Running => _loadingArmed ? "자동 적재 중" : "적재 중",
            ObservationState.Waiting => "자동 적재 대기",
            ObservationState.Stopped => "자동 적재 정지",
            ObservationState.Fault => "적재 장비 연결 끊김",
            _ => "적재 상태 확인 불가"
        };
        string loadingDetail = $"카메라 {AssistantRecordText.Video(loadingVideo)} · 장비 {AssistantRecordText.Reply(loadingArm)}" +
            (loadingVideo && loadingArm ? " · " + loadingProcess : "");

        var vehicle = Fleet[1];
        var agv = _agv2Link is not null && IsFresh(vehicle.LastLiveResponse, now, TimeSpan.FromSeconds(5)) ? vehicle.LiveReading : null;
        var agvState = agv?.State switch
        {
            "running" or "stopping" => ObservationState.Running,
            "fault" => ObservationState.Fault,
            "stopped" => ObservationState.Stopped,
            "idle" or "completed" => ObservationState.Waiting,
            _ => ObservationState.Unavailable
        };
        string agvDetail = agv is null ? "실차 라파 중계의 현재 응답 미확인" : agv.State == "stopping" ?
            "라파 응답 · 정지 요청 처리 중 · 실제 정지 미확인" : "실차 라파 중계 응답 확인";
        EquipmentObservation[] states =
        [
            new(AssistantDevice.Cam1, supplyState, supplyDetail,
                null, supplyVideo || supplyRelay || supplyFault, LastFrame: supplyFrame, LastControl: supplyControl,
                Process: supplyState != ObservationState.Unavailable ? AssistantLabels.State(supplyState) : null,
                Links: [Link("카메라", supplyVideo, cam1 is not null && (SupplyVideoLost || Supply.CameraConnection.IsLost), supplyFrame),
                    Link("제어보드", supplyArm, cam1 is not null && Supply.ArmConnection.IsLost, supplyControl)]),
            new(AssistantDevice.Cam2, inspectionState, inspectionDetail,
                Latest(Cam2.Connection.LastResponse, Cam2.Height.Connection.LastResponse), upper || side || inspectionState == ObservationState.Fault,
                Process: inspectionState switch
                {
                    ObservationState.Running => "검사 중", ObservationState.Waiting => "검사 대기",
                    ObservationState.Fault => "검사 장비 연결 끊김", _ => null
                },
                Links: [Link("상단 카메라", upper, _cam2VideoLost || Cam2.Connection.IsLost, Cam2.Connection.LastResponse),
                    Link("측면 카메라", side, Cam2.Height.Connection.IsLost, Cam2.Height.Connection.LastResponse)]),
            new(AssistantDevice.Cam3, loadingState, loadingDetail,
                Latest(LoadingCameraFeed.LastReceived, LoadingArmConnection.LastResponse), loadingVideo || loadingArm || loadingState == ObservationState.Fault,
                Process: loadingProcess, Links: [Link("카메라", loadingVideo, _cam3VideoLost || LoadingCameraFeed.Connection.IsLost,
                    LoadingCameraFeed.LastReceived), Link("로봇팔", loadingArm, LoadingArmConnection.IsLost, LoadingArmConnection.LastResponse)]),
            new(AssistantDevice.Agv2, agvState, agvDetail, vehicle.LastLiveResponse, agv is not null)
        ];
        var cameraAlarms = AlarmHistory.Where(alarm => alarm.Camera.Index != 0 || !Supply.IsSimulation)
            .ToArray();
        var observed = cameraAlarms.Where(alarm => alarm.Id > afterCameraRevision).Select(CameraRecord);
        var active = cameraAlarms.DistinctBy(alarm => alarm.Camera.Index)
            .Where(alarm => !alarm.Recovered && CameraVideoStatus(alarm.Camera.Index) == "연결 끊김")
            .Select(CameraRecord).ToArray();
        var agvRecords = _assistantAgvHistory.Read(now, afterAgvRevision);
        var line = AssistantLine();
        return new(now, states, observed.Concat(agvRecords).ToArray(), alarms, line.Running, line.Emergency,
            agv is not null, _agv2Link?.DeviceId, _assistantAgvHistory.HasResponse, _assistantAgvHistory.Revision, _nextAlarmId, active);

        bool Fresh(ConnectionDisplay display) => display.IsOnline && IsFresh(display.LastResponse, now, TimeSpan.FromSeconds(9));
        static EquipmentLink Link(string name, bool connected, bool lost, DateTimeOffset? lastReceived) => new(name,
            lost ? EquipmentLinkState.Disconnected : connected ? EquipmentLinkState.Connected : EquipmentLinkState.Unknown, lastReceived);
    }

    private static AssistantRecord CameraRecord(ConnectionAlarm alarm) => new((AssistantDevice)(alarm.Camera.Index + 1),
        alarm.Recovered ? "CAMERA_RECOVERED" : "CAMERA_LOST", alarm.Recovered ? "CONNECTED" : "UNKNOWN",
        RecordSource.PcState, new DateTimeOffset(alarm.OccurredAt), $"camera-alarm:{alarm.Id}");

    internal static bool IsFresh(DateTimeOffset? received, DateTimeOffset now, TimeSpan age) =>
        received is { } time && time <= now && now - time <= age;

    private static DateTimeOffset? Latest(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null || b is not null && b > a ? b : a;
}
