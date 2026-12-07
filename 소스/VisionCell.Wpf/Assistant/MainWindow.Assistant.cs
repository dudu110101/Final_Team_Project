using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using VisionCell.Wpf.Assistant;

namespace VisionCell.Wpf;

public partial class MainWindow
{
    private const int AssistantObservationCapacity = 256;
    private const int AssistantCardCapacity = 64;
    public static readonly RoutedUICommand AssistantIncidentCommand = new("AI 분석 보기", nameof(AssistantIncidentCommand), typeof(MainWindow));
    private readonly CancellationTokenSource _assistantLifetime = new();
    private readonly AssistantIncidentQueue _assistantIncidents = new();
    private readonly Dictionary<string, AssistantTurn> _assistantPrepared = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, DateTimeOffset Time)> _assistantCardOrder = new();
    private readonly Queue<AssistantRecord> _assistantObserved = new();
    private readonly List<AssistantRecord> _assistantNewObservations = [];
    // Recent CAM3 failures are kept briefly so a stop read in the next watch pass still links to its work.
    private readonly List<AssistantRecord> _assistantRecentCam3Failures = [];
    private AssistantSources? _assistantSources;
    private AssistantJournalWatch? _assistantJournals;
    private AssistantServerIncidents? _assistantServerIncidents;
    private AssistantEngine? _assistantEngine;
    private DispatcherTimer? _assistantTimer;
    private CancellationTokenSource? _assistantSession;
    private DateTimeOffset _assistantLoginAt;
    private long _assistantObservationId, _assistantAgvRevision, _assistantCameraRevision;
    private AssistantIncident? _assistantFocus, _assistantLineStop;
    private AssistantRecord[] _assistantActiveServer = [];
    private bool _assistantRunning, _assistantEmergency, _assistantAgvOnline, _assistantStopped;
    private bool _assistantWatching, _assistantWarming, _assistantReady;
    private AssistantPanelState AssistantUi => Station.AssistantPanel;

    private void InitializeAssistant()
    {
        try
        {
            var settings = AssistantSettings.Load(Path.Combine(IntegrationPaths.Root, "AI도우미설정.json"));
            _assistantEngine = new(settings);
            _assistantSources = new(ArchiveRoot, Station.Cam1Events.Folder, Station.Cam2Events.Folder, Station.Cam3Events.Folder);
            AssistantUi.Request = StartAssistantQuestion;
            AssistantUi.Closed = Station.RestoreAfterAssistant;
            CommandBindings.Add(new CommandBinding(AssistantIncidentCommand, (_, _) => OpenAssistantIncident(),
                (_, args) => args.CanExecute = Station.LoggedIn && _assistantFocus is not null));
            _assistantTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
            _assistantTimer.Tick += (_, _) => _ = WatchAssistantAsync();
            Station.OperatorLoggedIn += StartAssistantSession;
            Station.DeviceSessionEnded += EndAssistantSession;
            Station.PropertyChanged += ObserveAssistantLine;
            Station.CameraConnectionDisplayChanged += ObserveAssistantCameraConnection;
            _assistantWarming = settings.Enabled;
            UpdateAssistantStatus();
            Loaded += (_, _) => _ = WarmAssistantAsync();
        }
        catch (Exception) { AssistantUi.SetPreparing(false); AssistantUi.SetModel(AssistantLabels.ModelOff); }
    }

    private async Task WarmAssistantAsync()
    {
        if (!_assistantWarming || _assistantEngine is not { } engine) return;
        try { _assistantReady = await Task.Run(() => engine.WarmAsync(_assistantLifetime.Token)); }
        catch (Exception) { _assistantReady = false; }
        finally
        {
            _assistantWarming = false;
            if (!_closing) UpdateAssistantStatus();
        }
    }

    private void StartAssistantSession()
    {
        try
        {
            EndAssistantSession();
            if (_closing || _assistantSources is null) return;
            _assistantSession = CancellationTokenSource.CreateLinkedTokenSource(_assistantLifetime.Token);
            _assistantLoginAt = DateTimeOffset.Now;
            _assistantJournals = _assistantSources.WatchJournals();
            _assistantServerIncidents = new(_assistantLoginAt);
            _assistantServerIncidents.Read(_server?.GetAssistantSession(), null, baseline: true);
            (_assistantRunning, _assistantEmergency) = Station.AssistantLine();
            _assistantTimer?.Start();
        }
        catch (Exception) { AssistantUi.SetModel(AssistantLabels.ModelOff); }
    }

    private void EndAssistantSession()
    {
        try
        {
            _assistantTimer?.Stop();
            _assistantSession?.Cancel();
            _assistantSession?.Dispose();
            _assistantSession = null;
            _assistantJournals?.Dispose();
            _assistantJournals = null;
            _assistantServerIncidents = null;
            _assistantAgvRevision = _assistantCameraRevision = 0;
            Station.ClearAssistantAgvHistory();
            _assistantFocus = _assistantLineStop = null;
            _assistantActiveServer = [];
            _assistantIncidents.Clear();
            _assistantPrepared.Clear();
            _assistantCardOrder.Clear();
            _assistantObserved.Clear();
            _assistantNewObservations.Clear();
            _assistantRecentCam3Failures.Clear();
            _assistantAgvOnline = _assistantStopped = false;
            AssistantUi.Reset();
        }
        catch (Exception) { AssistantUi.SetModel(AssistantLabels.ModelOff); }
    }

    private void StopAssistant()
    {
        try
        {
            EndAssistantSession();
            Station.OperatorLoggedIn -= StartAssistantSession;
            Station.DeviceSessionEnded -= EndAssistantSession;
            Station.PropertyChanged -= ObserveAssistantLine;
            Station.CameraConnectionDisplayChanged -= ObserveAssistantCameraConnection;
            _assistantLifetime.Cancel();
            _assistantEngine?.Dispose();
            _assistantLifetime.Dispose();
        }
        catch (Exception) { }
    }

    private void ObserveAssistantLine(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or nameof(StationViewModel.Running) or nameof(StationViewModel.EmergencyWarning)) ||
            _assistantSession is null || !Station.DeviceCommunicationEnabled) return;
        try
        {
            var (running, emergency) = Station.AssistantLine();
            if (emergency && !_assistantEmergency) AddObservation(AssistantDevice.Line, "EMERGENCY_REQUESTED", "STOPPED");
            if (_assistantRunning && !running && !emergency && !_assistantEmergency)
                AddObservation(AssistantDevice.Line, "LINE_STOPPED", "STOPPED");
            if (running) _assistantStopped = false;
            else if (_assistantRunning || emergency) _assistantStopped = true;
            (_assistantRunning, _assistantEmergency) = (running, emergency);
        }
        catch (Exception) { }
    }

    private void AddObservation(AssistantDevice device, string kind, string result)
    {
        var row = new AssistantRecord(device, kind, result, RecordSource.PcState, DateTimeOffset.Now,
            $"pc-observed:{++_assistantObservationId}");
        _assistantObserved.Enqueue(row);
        if (_assistantNewObservations.Count == AssistantObservationCapacity) _assistantNewObservations.RemoveAt(0);
        _assistantNewObservations.Add(row);
        if (device == AssistantDevice.Line) _assistantLineStop = AssistantIncident.From(row);
        TrimAssistantHistory(row.OccurredAt!.Value);
    }

    private void ObserveAssistantCameraConnection()
    {
        if (_assistantSession is null || !Station.DeviceCommunicationEnabled) return;
        try { UpdateAssistantStrip(Station.ReadAssistantLive(DateTimeOffset.Now)); }
        catch (Exception) { }
    }

    private async Task WatchAssistantAsync()
    {
        if (_assistantWatching || _assistantJournals is not { } journals || _assistantSession is not { } session ||
            _assistantServerIncidents is not { } serverIncidents ||
            !Station.DeviceCommunicationEnabled) return;
        _assistantWatching = true;
        var token = session.Token;
        try
        {
            var loginAt = _assistantLoginAt;
            var journal = await Task.Run(() => journals.ReadNewIncidents(loginAt, token), token);
            if (token.IsCancellationRequested || !Station.DeviceCommunicationEnabled) return;
            var live = Station.ReadAssistantLive(DateTimeOffset.Now, _assistantAgvRevision, _assistantCameraRevision);
            _assistantAgvRevision = live.Agv2Revision;
            _assistantCameraRevision = live.CameraRevision;
            if (_assistantAgvOnline && !live.Agv2Connected) AddObservation(AssistantDevice.Agv2, "AGV_LINK_LOST", "UNKNOWN");
            else if (!_assistantAgvOnline && live.Agv2Connected) AddObservation(AssistantDevice.Agv2, "AGV_LINK_RECOVERED", "CONNECTED");
            _assistantAgvOnline = live.Agv2Connected;

            var monitor = Station.ServerConnectionLabel == "연결 정상" ? _server?.GetAssistantSession() : null;
            var (arrivals, activeServer) = serverIncidents.Read(monitor, live.Agv2DeviceId);
            _assistantActiveServer = activeServer;
            var batch = journal.Concat(_assistantNewObservations).Concat(arrivals)
                .Concat(live.Records.Where(row => row.OccurredAt >= loginAt)).ToArray();
            var failureCutoff = live.Now - TimeSpan.FromSeconds(30);
            _assistantRecentCam3Failures.AddRange(batch.Where(row =>
                row is { Device: AssistantDevice.Cam3, Kind: "OPERATION_COMPLETED", Result: "FAILED", Work: not null }));
            _assistantRecentCam3Failures.RemoveAll(row => row.OccurredAt is not { } at || at < failureCutoff);
            if (_assistantRecentCam3Failures.Count > 8) _assistantRecentCam3Failures.RemoveRange(0, _assistantRecentCam3Failures.Count - 8);
            var groups = AssistantSnapshot.Merge(batch.Concat(_assistantRecentCam3Failures))
                .Where(row => !Cam1CameraDuplicate(row, live)).Select(AssistantIncident.From).OfType<AssistantIncident>()
                .GroupBy(item => item.Key, StringComparer.Ordinal);
            foreach (var incident in groups.Select(group => group.OrderBy(item => AssistantIncident.DetailPriority(item.Record))
                .ThenByDescending(item => item.Record.OccurredAt).First()).OrderBy(item => item.Record.OccurredAt))
            {
                if (_assistantIncidents.Offer(incident, live.Now)) _assistantFocus = _assistantIncidents.Find(incident.Key);
            }
            _assistantNewObservations.Clear();
            TrimAssistantHistory(live.Now);
            UpdateAssistantStrip(live);
            RunNextAssistantIncident();
        }
        catch (Exception) { }
        finally { _assistantWatching = false; }
    }

    private static bool Cam1CameraDuplicate(AssistantRecord row, AssistantLive live) =>
        row is { Device: AssistantDevice.Cam1, Kind: "CAMERA_LOST" } && live.Cam1Alarms.Any(alarm => alarm.Code == "CAMERA");

    private void TrimAssistantHistory(DateTimeOffset now)
    {
        var cutoff = now - AssistantIncidentQueue.Retention;
        _assistantIncidents.Trim(now);
        while (_assistantObserved.TryPeek(out var row) && (_assistantObserved.Count > AssistantObservationCapacity || row.OccurredAt < cutoff))
            _assistantObserved.Dequeue();
        while (_assistantCardOrder.TryPeek(out var oldest) && (_assistantCardOrder.Count > AssistantCardCapacity || oldest.Time < cutoff))
        {
            _assistantCardOrder.Dequeue();
            _assistantPrepared.Remove(oldest.Key);
        }
    }

    private void UpdateAssistantStrip(AssistantLive live)
    {
        var active = live.Cam1Alarms.Select(alarm => new AssistantRecord(AssistantDevice.Cam1, "ALARM_OPENED", "FAILED",
                RecordSource.PcState, null, alarm.Id, Error: alarm.Code, Incident: alarm.Id, Active: true))
            .Concat(_assistantActiveServer)
            .Concat(live.ActiveCameraAlarms ?? [])
            .Select(AssistantIncident.From).OfType<AssistantIncident>().Select(Preferred).ToList();
        if (_assistantStopped && _assistantLineStop is { } stopped) active.Add(Preferred(stopped));
        _assistantFocus = AssistantIncident.SelectFocus(_assistantFocus is { } focus ? Preferred(focus) : null, active, live.Now);
        AssistantUi.SetStrip(_assistantFocus is { Record: var row }
            ? AssistantTerms.Plain($"{AssistantLabels.Device(row.Device)} · {(row.IsCameraLoss ? "카메라 화면 끊김" : AssistantRecordText.Describe(row))}")
            : "");

        AssistantIncident Preferred(AssistantIncident item) => _assistantIncidents.Find(item.Key) ?? item;
    }

    private void RunNextAssistantIncident()
    {
        if (!AssistantUi.CanPrepareIncident || !_assistantIncidents.TryNext(out var incident) || incident is null) return;
        _ = RunAssistantAsync(GetIncidentTurn(incident), AssistantQuestion.Preset(AssistantMode.Stop), incident.Record);
    }

    private AssistantTurn GetIncidentTurn(AssistantIncident incident)
    {
        if (_assistantPrepared.TryGetValue(incident.Key, out var turn)) return turn;
        turn = new("정지·오류 분석 · " + AssistantTerms.Plain(AssistantLabels.Device(incident.Record.Device)));
        _assistantPrepared.Add(incident.Key, turn);
        var now = DateTimeOffset.Now;
        _assistantCardOrder.Enqueue((incident.Key, now));
        TrimAssistantHistory(now);
        return turn;
    }

    private void ToggleAssistant(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Station.LoggedIn) return;
            if (AssistantUi.IsOpen && Station.CameraOverview && !ProductHistoryHost.IsVisible) AssistantUi.SetOpen(false);
            else OpenAssistant();
        }
        catch (Exception) { }
    }

    private void OpenAssistantIncident()
    {
        try
        {
            if (!Station.LoggedIn || _assistantFocus is not { } incident) return;
            OpenAssistant();
            if (!_assistantPrepared.ContainsKey(incident.Key)) _assistantIncidents.EnsurePending(incident);
            AssistantUi.Show(GetIncidentTurn(incident));
            RunNextAssistantIncident();
        }
        catch (Exception) { }
    }

    private void OpenAssistant()
    {
        if (ProductHistoryHost.IsVisible) CloseProductHistory();
        Station.ShowAssistantOverview();
        AssistantUi.SetOpen(true);
    }

    private void StartAssistantQuestion(AssistantMode mode, string text)
    {
        try
        {
            if (AssistantUi.IsBusy || _assistantSession is null || !Station.DeviceCommunicationEnabled) return;
            var previous = AssistantUi.LastContext;
            var question = mode == AssistantMode.Free ? AssistantQuestion.Parse(text, previous?.Question, previous?.Answer) : AssistantQuestion.Preset(mode);
            var turn = new AssistantTurn(text, question);
            _ = RunAssistantAsync(turn, question, null);
        }
        catch (Exception) { }
    }

    private async Task RunAssistantAsync(AssistantTurn turn, AssistantQuestion question, AssistantRecord? focus)
    {
        if (_assistantSources is not { } sources || _assistantEngine is not { } engine || _assistantSession is not { } session) return;
        var token = session.Token;
        if (focus is null)
        {
            if (!AssistantUi.TryBeginQuestion(turn, question.Shortcut.HasValue)) return;
        }
        else if (!AssistantUi.TryBeginIncident(turn)) return;
        // The card shows the current stage and elapsed seconds until the answer completes.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var ticker = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(500) };
        ticker.Tick += (_, _) => turn.Tick(watch.Elapsed);
        int factCalls = 0;
        AssistantLive? shortcutLive = null;
        try
        {
            if (focus is null) AssistantUi.Show(turn);
            ticker.Start();
            turn.SetStage(AssistantTurn.Reading);
            var now = DateTimeOffset.Now;
            if (question.BasisOf is { } previous)
            {
                turn.Complete(new(new("조회 기준", previous.Scope, previous.AsOf, previous.Source, [], [], [], [], false,
                    previous.Basis, IsServerSummary: true), new(), ModelUse.Skipped));
                return;
            }
            if (question.Shortcut is { } topic)
            {
                var client = _server?.SessionClient;
                var live = shortcutLive = Station.ReadAssistantLive(now);
                var answer = await Task.Run(() => AssistantOperations.ReadAsync(topic, client, live.Agv2DeviceId, token, live.Equipment,
                    question.Devices, question.Detailed, live.Now), token);
                if (token.IsCancellationRequested) return;
                if (topic == AssistantTopic.Today)
                {
                    await CompleteDailyReportAsync(turn, answer, sources, engine, watch, token);
                    return;
                }
                turn.Tick(watch.Elapsed);
                turn.Complete(new(answer, new(), ModelUse.Skipped));
                return;
            }
            AssistantSnapshot snapshot;
            if (question.Unsupported is not null)
                snapshot = new(now, AssistantSources.Since(now), [], [], [], [], [], AssistantPcRead.None, false, false);
            else
            {
                var live = Station.ReadAssistantLive(now);
                TrimAssistantHistory(now);
                live = live with { Records = live.Records.Concat(_assistantObserved).ToArray() };
                var server = _server?.GetAssistantSession();
                snapshot = await Task.Run(() => sources.ReadAsync(live, server, question.ReadArchive, token,
                    readDetails: question.Topics.Contains("defect_types"), incidentTime: focus?.OccurredAt, devices: question.Devices), token);
            }

            var run = await Task.Run(() => engine.RunAsync(snapshot, question, focus,
                answer => Dispatch(() =>
                {
                    turn.ShowFacts(answer);
                    bool choosing = ++factCalls == 1 && question.Mode == AssistantMode.Free && question.Unsupported is null && !question.ReadsWorkRecords;
                    turn.SetStage(choosing ? AssistantTurn.Choosing : AssistantTurn.Writing);
                }), narration => Dispatch(() => turn.ShowNarration(narration)), token), token);
            if (token.IsCancellationRequested) return;
            turn.Tick(watch.Elapsed);
            turn.Complete(run);
            if (run.Model != ModelUse.Skipped) _assistantReady = run.Model == ModelUse.Succeeded;
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested)
            {
                turn.Tick(watch.Elapsed);
                if (question.Shortcut is { } topic)
                    turn.Complete(new(AssistantOperations.Answer(topic, new(shortcutLive?.Now ?? DateTimeOffset.Now, false,
                        Equipment: shortcutLive?.Equipment), question.Detailed, question.Devices), new(), ModelUse.Skipped));
                else turn.Complete(new(AssistantEngine.FromFailure(DateTimeOffset.Now, question.Mode == AssistantMode.Report),
                    new(Notice: "기록 조회 실패"), ModelUse.Failed));
            }
        }
        finally
        {
            ticker.Stop();
            AssistantUi.Finish(turn);
            if (!_closing && ReferenceEquals(_assistantSession, session)) UpdateAssistantStatus();
        }

        void Dispatch(Action update)
        {
            if (token.IsCancellationRequested) return;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                if (token.IsCancellationRequested || !turn.IsWorking) return;
                try { update(); }
                catch (Exception) { }
            }));
        }
    }

    // The single daily report: central server records first, PC records when the server cannot be reached,
    // and a short AI summary only when the local model is ready. The numbers are shown before the summary is written.
    private async Task CompleteDailyReportAsync(AssistantTurn turn, AssistantAnswer answer, AssistantSources sources,
        AssistantEngine engine, System.Diagnostics.Stopwatch watch, CancellationToken token)
    {
        if (answer.ServerOffline)
        {
            var now = DateTimeOffset.Now;
            var live = Station.ReadAssistantLive(now);
            TrimAssistantHistory(now);
            live = live with { Records = live.Records.Concat(_assistantObserved).ToArray() };
            var server = _server?.GetAssistantSession();
            var snapshot = await Task.Run(() => sources.ReadAsync(live, server, true, token), token);
            if (token.IsCancellationRequested) return;
            answer = AssistantEngine.PcReport(snapshot) with { Title = answer.Title };
        }
        if (!_assistantReady || answer.Report is null)
        {
            turn.Tick(watch.Elapsed);
            turn.Complete(new(answer, new(), ModelUse.Skipped));
            return;
        }
        turn.ShowFacts(answer);
        turn.SetStage(AssistantTurn.Writing);
        var run = await Task.Run(() => engine.SummarizeAsync(answer, narration => _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal,
            new Action(() =>
            {
                if (token.IsCancellationRequested || !turn.IsWorking) return;
                try { turn.ShowNarration(narration); }
                catch (Exception) { }
            })), token), token);
        if (token.IsCancellationRequested) return;
        turn.Tick(watch.Elapsed);
        turn.Complete(run);
        if (run.Model != ModelUse.Skipped) _assistantReady = run.Model == ModelUse.Succeeded;
    }

    // Start-up load shows "AI 준비 중" and holds questions; an answer in progress shows "AI 분석 중".
    private void UpdateAssistantStatus()
    {
        AssistantUi.SetPreparing(_assistantWarming);
        AssistantUi.SetModel(_assistantWarming ? AssistantLabels.ModelPreparing :
            _assistantReady ? AssistantLabels.ModelReady : AssistantLabels.ModelOff);
    }
}
