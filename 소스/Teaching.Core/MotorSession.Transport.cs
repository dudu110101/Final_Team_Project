using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace Teaching.Core;

public sealed partial class MotorSession
{
    // A single stream writer preserves frame boundaries. At most one ordinary
    // command can be outstanding. STOP never waits for its acknowledgement.
    private Task SendLocked(Link link, string line, int id, string kind, string detail = "")
    {
        AddLog("송신", id, kind, detail);
        var bytes = Encoding.ASCII.GetBytes(line + "\n");
        link.WriteTail = WriteAfterAsync(link, link.WriteTail, bytes);
        return link.WriteTail;
    }

    private async Task WriteAfterAsync(Link link, Task predecessor, byte[] frame)
    {
        await predecessor.ConfigureAwait(false);
        if (link.Token.IsCancellationRequested) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(link.Token);
        timeout.CancelAfter(WriteMs);
        try
        {
            await link.Stream.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            lock (gate)
            {
                CloseLocked(link, new("LINK", "모터 명령을 전송할 수 없습니다. 실제 상태와 네트워크를 확인하세요.", ex));
            }
        }
    }

    private async Task ReadAsync(Link link)
    {
        var input = new byte[1024];
        var frame = new byte[MaxFrame];
        var size = 0;
        var discard = false;
        try
        {
            while (!link.Token.IsCancellationRequested)
            {
                var read = await link.Stream.ReadAsync(input, link.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    lock (gate)
                        CloseLocked(link, new("LINK", "Pi 모터 연결이 끊겼습니다. 전원과 네트워크를 확인한 뒤 다시 연결하세요."));
                    return;
                }
                for (var offset = 0; offset < read; offset++)
                {
                    var b = input[offset];
                    if (b == (byte)'\n')
                    {
                        if (!discard && size != 0)
                        {
                            var fields = Encoding.ASCII.GetString(frame, 0, size).Split(',');
                            if (Array.IndexOf(fields, "") < 0)
                            {
                                lock (gate)
                                {
                                    if (!ReferenceEquals(current, link)) return;
                                    ProcessFrameLocked(link, fields);
                                }
                            }
                        }
                        size = 0;
                        discard = false;
                    }
                    else if (b is < 32 or > 126 || size == frame.Length)
                        discard = true;
                    else if (!discard)
                        frame[size++] = b;
                }
            }
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            lock (gate)
                CloseLocked(link, new("LINK", "모터 상태를 받지 못했습니다. Pi 연결과 Mega의 USB를 확인하세요.", ex));
        }
    }

    private void ProcessFrameLocked(Link link, string[] fields)
    {
        var kind = fields[0];
        if (fields is ["BRIDGE", var bridgeVersion] && !link.Bridge.Task.IsCompleted)
        {
            if (!Match(bridgeVersion, ProtocolVersion))
            {
                CloseLocked(link, VersionMismatch());
                return;
            }
            AddLog("수신", 0, "BRIDGE", "중계 연결됨");
            link.Bridge.TrySetResult();
            return;
        }
        if (fields is ["BRIDGEERR", var bridgeError])
        {
            var error = bridgeError switch
            {
                "AUTH" => new TeachingException("AUTH", "인증에 실패했습니다. 앱과 Pi에 같은 연결 토큰을 설정하세요."),
                "BUSY" => new TeachingException("REMOTE_BUSY", "다른 앱이 모터를 제어하고 있습니다. 해당 앱에서 먼저 연결을 끊으세요."),
                "SERIAL" => new TeachingException("SERIAL", "Pi가 Mega의 USB 시리얼에 연결할 수 없습니다. 케이블과 장치 경로를 확인하세요."),
                "VERSION" => VersionMismatch(),
                _ => null,
            };
            if (error is not null) CloseLocked(link, error);
            return;
        }
        if (fields is ["BOOT", var bootVersion])
        {
            if (!Match(bootVersion, ProtocolVersion))
            {
                CloseLocked(link, VersionMismatch());
                return;
            }
            AddLog("수신", 0, "BOOT");
            if (link.Ready.Task.IsCompletedSuccessfully)
                CloseLocked(link, new("BOOT", "Mega가 재시작했습니다. 실제 자세와 출력을 확인한 뒤 다시 연결하세요."));
            return;
        }
        if (fields is ["READY", var version, var session]
            && Match(session, link.Id) && link.Bridge.Task.IsCompletedSuccessfully)
        {
            if (!Match(version, ProtocolVersion))
            {
                CloseLocked(link, VersionMismatch());
                return;
            }
            if (!link.Ready.Task.IsCompleted)
            {
                link.ReadyAt = Stopwatch.GetTimestamp();
                AddLog("수신", 0, "READY");
                link.Ready.TrySetResult();
            }
            return;
        }
        if (!link.Ready.Task.IsCompletedSuccessfully || fields.Length < 3 || !Match(fields[1], link.Id))
            return;
        if (fields is ["LOST", _, "WATCHDOG"])
        {
            CloseLocked(link, new("WATCHDOG", "Mega의 통신 감시가 이동을 멈췄습니다. 연결과 실제 자세를 확인하세요."));
            return;
        }
        if (!TryNumber(fields[2], int.MaxValue, out var id) || id == 0) return;
        if (fields is ["CSTATE", _, _, var detected, var phase, var cycle]
            && id > link.CylinderSequence && id <= link.LastPing && link.LastPing - id < link.PingTimes.Length
            && (detected is "0" or "1")
            && TryNumber(phase, 5, out var cylinderPhase) && TryNumber(cycle, int.MaxValue, out var cylinderCycle))
        {
            var pingAt = link.PingTimes[id % link.PingTimes.Length];
            if (Stopwatch.GetElapsedTime(pingAt).TotalMilliseconds >= StateMs) return;
            link.CylinderSequence = id;
            link.Cylinder = new(detected == "1", cylinderPhase, cylinderCycle, pingAt);
            if (cylinderCycle == link.CylinderMotionId && cylinderPhase is 4 or 5)
                link.CylinderMotionId = 0;
            return;
        }
        if (kind == "STATE")
        {
            ProcessStateLocked(link, fields, id);
            return;
        }

        if (fields.Length != 4) return;
        if (ProcessJogReplyLocked(link, kind, id, fields[3])) return;
        var pending = link.Stop?.Id == id ? link.Stop : link.Ordinary?.Id == id ? link.Ordinary : null;
        if (pending is null) return;
        switch (kind)
        {
            case "ACK": ProcessAckLocked(pending, fields[3]); break;
            case "DONE": ProcessDoneLocked(link, pending, fields[3]); break;
            case "ERR": ProcessErrorLocked(link, pending, fields[3]); break;
        }
    }

    private void ProcessAckLocked(Pending pending, string time)
    {
        if (pending.Phase != ReplyPhase.Ack || Expired(pending)
            || !ParseAppliedMs(time, out var appliedMs))
            return;
        if (appliedMs != pending.ExpectedMs && appliedMs != pending.LegacyExpectedMs) return;
        pending.AppliedMs = appliedMs;
        pending.Phase = ReplyPhase.Done;
        pending.PhaseStarted = Stopwatch.GetTimestamp();
        pending.PhaseTimeoutMs = appliedMs + EndMarginMs;
        AddLog("수신", pending.Id, "ACK", time);
    }

    private void ProcessDoneLocked(Link link, Pending pending, string result)
    {
        if (pending.Phase != ReplyPhase.Done || Expired(pending)) return;
        if (result == "STOPPED" && pending.Kind is "MOVE" or "INIT")
        {
            AddLog("수신", pending.Id, "DONE", "STOPPED");
            if (link.RecoveryError is not null) return;
            link.Ordinary = null;
            pending.Completion.TrySetException(Interrupted());
            return;
        }
        if (result != "OK") return;
        if (link.RecoveryError is not null && ReferenceEquals(link.Ordinary, pending)) return;
        AddLog("수신", pending.Id, "DONE", "OK");
        pending.Phase = ReplyPhase.State;
        pending.FirstUsableState = link.LastPing + 1;
        pending.PhaseStarted = Stopwatch.GetTimestamp();
        pending.PhaseTimeoutMs = StateMs;
    }

    private void ProcessErrorLocked(Link link, Pending pending, string code)
    {
        if (pending.Phase != ReplyPhase.Ack || Expired(pending)) return;
        var message = code switch
        {
            "INVALID" => "Mega가 명령 형식을 거절했습니다. 펄스 폭과 이동 시간을 확인하세요.",
            "LIMIT" => "Mega의 펄스 제한과 맞지 않습니다. 현재 출력과 관절 제한을 확인하세요.",
            "BUSY" => "Mega에서 다른 출력이 진행 중입니다. 상태가 갱신된 뒤 다시 시도하세요.",
            "OFF" => "Mega의 출력이 비활성입니다. 실제 자세를 확인하고 초기 자세를 눌러 활성화하세요.",
            "CONFIG" => "Mega의 관절 설정이 준비되지 않았습니다. 연결 설정을 확인하세요.",
            "DUP" => "Mega가 이미 지난 명령 번호를 받았습니다. 장비 상태를 확인하고 다시 연결하세요.",
            "SESSION" => "Mega의 연결 세션이 바뀌었습니다. 장비 상태를 확인하고 다시 연결하세요.",
            "HALTED" => "Mega가 정지 상태입니다. 출력과 작업대를 확인한 뒤 복구를 누르세요.",
            "JOG" => "조그 명령이 현재 조그와 일치하지 않습니다. 최신 상태를 확인하세요.",
            _ => null,
        };
        if (message is null) return;
        AddLog("수신", pending.Id, "ERR", code);
        var error = new TeachingException(code, message);
        if (ReferenceEquals(link.Stop, pending) || code is "DUP" or "SESSION")
        {
            CloseLocked(link, error);
            return;
        }
        if (code is "BUSY" or "OFF" or "CONFIG" or "HALTED")
            link.FirstReliableState = link.LastPing + 1;
        if (code == "HALTED") needsRecovery = true;
        if (pending.Id == link.CylinderMotionId)
            link.CylinderMotionId = 0;
        link.Ordinary = null;
        pending.Completion.TrySetException(error);
    }

    private void ProcessStateLocked(Link link, string[] fields, int sequence)
    {
        if (fields.Length != 6 || sequence < link.FirstReliableState || sequence <= link.LastState || sequence > link.LastPing
            || link.LastPing - sequence >= link.PingTimes.Length
            || !TryNumber(fields[4], int.MaxValue, out var activeId)
            || !fields[5].StartsWith("position_us=", StringComparison.Ordinal))
            return;
        var pingAt = link.PingTimes[sequence % link.PingTimes.Length];
        if (Stopwatch.GetElapsedTime(pingAt).TotalMilliseconds >= StateMs) return;
        if (link.RecoveryError is null && CanWaitForIdleState(link) && CloseExpiredIdleStateLocked(link))
            return;
        var mode = fields[3] switch
        {
            "OFF" when activeId == 0 && link.State?.PositionUs is null => MotorMode.Off,
            "IDLE" when activeId == 0 => MotorMode.Idle,
            "HALTED" when activeId == 0 => MotorMode.Halted,
            "JOGGING" when activeId != 0 && link.Jog?.Id == activeId => MotorMode.Jogging,
            "MOVING" when activeId != 0 && link.Ordinary is { Kind: "MOVE" or "INIT" } motion
                && motion.Id == activeId => MotorMode.Moving,
            _ => MotorMode.Fault,
        };
        if (mode == MotorMode.Fault) return;
        var values = fields[5]["position_us=".Length..].Split('/');
        if (values.Length != 6) return;
        int[]? positionUs = null;
        var liftOnly = values[0] == "-1" && values[1] != "-1";
        if (values.All(value => value == "-1"))
        {
            if (mode is not (MotorMode.Off or MotorMode.Halted) || link.State?.PositionUs is not null) return;
        }
        else
        {
            if (liftOnly)
            {
                if (link.State?.PositionUs is not null || mode is not (MotorMode.Off or MotorMode.Moving or MotorMode.Halted)
                    || mode == MotorMode.Moving && link.Ordinary?.Kind != "INIT") return;
            }
            else if (mode == MotorMode.Off) return;
            positionUs = new int[6];
            var limits = link.Ordinary is { Phase: ReplyPhase.State, NextSettings: { } newSettings } update
                && sequence >= update.FirstUsableState
                ? newSettings.Limits : link.Configured ? link.Settings.Limits : null;
            for (var i = liftOnly ? 1 : 0; i < positionUs.Length; i++)
            {
                if (!TryNumber(values[i], MotionSettings.MaxPulseUs, out positionUs[i]) || positionUs[i] < MotionSettings.MinPulseUs
                    || limits is not null && (positionUs[i] < limits[i].MinUs || positionUs[i] > limits[i].MaxUs))
                    return;
            }
            if (liftOnly) positionUs = null; // No complete six-axis pose can be captured yet.
        }

        if (link.Configured && link.Ordinary is null && link.Stop is null && link.Jog is null
            && link.State is { Mode: MotorMode.Idle or MotorMode.Halted, PositionUs: { } previous }
            && mode is MotorMode.Idle or MotorMode.Halted && (positionUs is null || !positionUs.SequenceEqual(previous)))
            return;
        if (link.Jog is { } jogging && positionUs is { } reported)
        {
            for (var axis = 0; axis < reported.Length; axis++)
            {
                var start = jogging.StartUs[axis];
                if (axis == jogging.Axis)
                {
                    if (jogging.KeepSequence == 0 && reported[axis] != start) return;
                    var last = link.State?.PositionUs?[axis] ?? start;
                    if (jogging.Direction > 0 ? reported[axis] < last : reported[axis] > last) return;
                }
                else if (reported[axis] != start) return;
            }
        }

        link.LastState = sequence;
        link.State = new DeviceState(mode, positionUs, pingAt, liftOnly);
        lastStateResponse = DateTimeOffset.UtcNow;
        if (mode == MotorMode.Halted) needsRecovery = true;
        AddLog("수신", sequence, "STATE", activeId == 0 ? fields[3] : $"{fields[3]} #{Number(activeId)}");
        if (mode is MotorMode.Moving or MotorMode.Jogging) return;

        if (link.Stop is { Phase: ReplyPhase.State } stop && sequence >= stop.FirstUsableState && mode == MotorMode.Halted)
        {
            if (link.RecoveryError is { } recovery)
            {
                CloseLocked(link, recovery);
                return;
            }
            link.Stop = null;
            if (link.Jog is { } interruptedJog) FinishJogLocked(link, interruptedJog, JogOutcome.Interrupted);
            if (link.Ordinary is { Kind: "MOVE" or "INIT" } interrupted
                && !ConfirmsCompletion(interrupted, sequence, positionUs))
            {
                link.Ordinary = null;
                interrupted.Completion.TrySetException(Interrupted());
            }
            if (link.Ordinary is { Kind: "RECOVER" } superseded)
            {
                link.Ordinary = null;
                superseded.Completion.TrySetException(Interrupted());
            }
            stop.Completion.TrySetResult();
        }

        ConfirmJogLocked(link, sequence, mode, positionUs);
        if (link.Stop is not null || link.Ordinary is not { } pending
            || !ConfirmsCompletion(pending, sequence, positionUs))
            return;
        if (pending.Kind == "RECOVER")
        {
            if (mode == MotorMode.Halted) return;
            needsRecovery = false;
            link.HaltMessage = null;
        }
        if (pending.NextSettings is { } settings)
        {
            link.Settings = settings;
            link.Configured = true;
        }
        if (pending.Kind == "CYLIO") link.CylinderReportsExpected = true;
        link.Ordinary = null;
        pending.Completion.TrySetResult();
    }

    private static bool ConfirmsCompletion(Pending pending, int sequence, int[]? positionUs) =>
        pending.Phase == ReplyPhase.State && sequence >= pending.FirstUsableState
        && (pending.Target is null || positionUs is not null && positionUs.SequenceEqual(pending.Target));

    private static TeachingException Interrupted() => new("STOPPED", "이동을 중단했습니다. 현재 명령 펄스를 확인하세요.");
    private static TeachingException VersionMismatch() => new("VERSION",
        "통신 버전이 다릅니다. Windows 앱, Pi 중계와 Mega 펌웨어를 모두 버전 2로 맞추세요.");
    private static bool Match(string input, int expected) => TryNumber(input, int.MaxValue, out var value) && value == expected;

    private static bool ParseAppliedMs(string input, out int appliedMs)
    {
        const string prefix = "applied_ms=";
        appliedMs = 0;
        return input.StartsWith(prefix, StringComparison.Ordinal)
            && TryNumber(input.AsSpan(prefix.Length), 2784000, out appliedMs);
    }

    private static bool TryNumber(ReadOnlySpan<char> input, int max, out int result)
    {
        result = 0;
        if (input.Length == 0) return false;
        foreach (var c in input)
        {
            var digit = c - '0';
            if (digit is < 0 or > 9 || result > max / 10 || result == max / 10 && digit > max % 10) return false;
            result = result * 10 + digit;
        }
        return true;
    }
}
