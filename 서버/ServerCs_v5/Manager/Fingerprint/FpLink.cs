using System.IO;
using System.IO.Ports;
using System.Text;

namespace ServerManager;

// 지문 보드(UNO + AS608, FingerprintAuth.ino)와의 문자 통신. 지문 데이터는 센서 밖으로 나오지 않고 번호만 오갑니다.
// 줄 읽기/쓰기를 함수로 받으므로 실물 없이도 시험할 수 있습니다.
internal sealed class FpLink : IDisposable
{
    private readonly Func<int, string?> _read;      // 지정한 시간 안의 다음 줄, 없으면 null
    private readonly Action<string> _write;
    private readonly Action? _discard;
    private readonly SerialPort? _port;

    internal FpLink(Func<int, string?> read, Action<string> write, Action? discard = null)
    {
        _read = read;
        _write = write;
        _discard = discard;
    }

    private FpLink(SerialPort port) : this(
        milliseconds =>
        {
            try { port.ReadTimeout = milliseconds; return port.ReadLine().Trim(); }
            catch (TimeoutException) { return null; }
        },
        text => port.Write(text + "\n"), port.DiscardInBuffer)
    { _port = port; }

    internal static string[] PortNames()
    {
        var names = SerialPort.GetPortNames();
        Array.Sort(names, StringComparer.OrdinalIgnoreCase);
        return names;
    }

    // 포트를 열면 UNO가 다시 시작하므로 첫 PING 응답까지 시간이 걸릴 수 있습니다(Handshake에서 처리).
    internal static FpLink Open(string portName)
    {
        var port = new SerialPort(portName, 9600)
        { NewLine = "\n", ReadTimeout = 500, WriteTimeout = 1500, Encoding = Encoding.ASCII, DtrEnable = true };
        try { port.Open(); }
        catch { port.Dispose(); throw; }
        return new FpLink(port);
    }

    public void Dispose()
    {
        try { _port?.Close(); }
        catch (IOException) { }
        _port?.Dispose();
    }

    internal (bool Ok, string Message) Handshake(CancellationToken cancellation)
    {
        bool otherText = false;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            _discard?.Invoke();
            _write("PING");
            var until = DateTime.UtcNow.AddMilliseconds(1000);
            while (DateTime.UtcNow < until)
            {
                var line = _read(300);
                if (line is null) continue;
                if (line.StartsWith("PONG FP", StringComparison.Ordinal)) return (true, "지문센서 연결됨");
                if (line.StartsWith("PONG NOSENSOR", StringComparison.Ordinal))
                    return (false, "보드는 응답하지만 지문센서가 응답하지 않습니다. 배선(D2/D3)과 전원을 확인하세요.");
                if (line.Length > 0) otherText = true;
            }
        }
        return (false, otherText
            ? "이 포트의 보드에는 지문 로그인 프로그램(FingerprintAuth)이 없습니다."
            : "지문 보드가 응답하지 않습니다. 포트와 연결을 확인하세요.");
    }

    // 지문을 slot 번호에 저장합니다. Reason은 보드의 실패 코드(SLOT_USED, ALREADY_ENROLLED 등), 성공하면 빈 문자열입니다.
    // 이미 저장된 손가락이면 Existing에 그 번호가 담깁니다.
    internal (bool Ok, string Message, string Reason, int? Existing) Enroll(int slot, Action<string> progress, CancellationToken cancellation)
    {
        _discard?.Invoke();
        _write("ENROLL " + slot);
        var deadline = DateTime.UtcNow.AddSeconds(90);
        bool cancelSent = false;
        while (DateTime.UtcNow < deadline)
        {
            if (cancellation.IsCancellationRequested && !cancelSent)
            {
                _write("CANCEL");
                cancelSent = true;
                deadline = DateTime.UtcNow.AddSeconds(3);
            }
            var line = _read(300);
            if (line is null) continue;
            if (line.StartsWith("ENROLL_PLACE 1", StringComparison.Ordinal)) progress("센서에 등록할 손가락을 올려 주세요. (1/2)");
            else if (line.StartsWith("ENROLL_REMOVE", StringComparison.Ordinal)) progress("손가락을 떼 주세요.");
            else if (line.StartsWith("ENROLL_PLACE 2", StringComparison.Ordinal)) progress("같은 손가락을 한 번 더 올려 주세요. (2/2)");
            else if (line.StartsWith("ENROLL_OK", StringComparison.Ordinal))
            {
                // 취소를 보냈지만 그 전에 저장이 끝난 경우: 서버에 연결하지 않으므로 센서에서도 지웁니다.
                if (cancelSent) { _write("DELETE " + slot); return (false, "취소됐습니다.", "CANCELLED", null); }
                return (true, $"센서 {slot}번에 지문을 저장했습니다.", "", null);
            }
            else if (line.StartsWith("ENROLL_FAIL", StringComparison.Ordinal))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int? existing = parts.Length > 2 && int.TryParse(parts[2], out int found) ? found : null;
                return (false, FailText(parts), parts.Length > 1 ? parts[1] : "FAIL", existing);
            }
        }
        if (!cancelSent) _write("CANCEL");
        return cancelSent ? (false, "취소됐습니다.", "CANCELLED", null) : (false, "지문 보드의 응답이 없습니다.", "NORESPONSE", null);
    }

    internal bool Delete(int slot)
    {
        _discard?.Invoke();
        _write("DELETE " + slot);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var line = _read(300);
            if (line is null) continue;
            if (line.StartsWith("DELETE_OK", StringComparison.Ordinal)) return true;
            if (line.StartsWith("DELETE_FAIL", StringComparison.Ordinal)) return false;
        }
        return false;
    }

    private static string FailText(string[] parts)
    {
        string reason = parts.Length > 1 ? parts[1] : "";
        return reason switch
        {
            "TIMEOUT" => "시간이 지났습니다. 다시 시도하세요.",
            "IMAGE" => "지문을 읽지 못했습니다. 손가락을 센서에 평평하게 대고 다시 시도하세요.",
            "PRINTS_MISMATCH" => "두 번 읽은 지문이 서로 다릅니다. 같은 손가락으로 다시 시도하세요.",
            "ALREADY_ENROLLED" => "이 손가락은 이미 센서에 저장돼 있습니다. 다른 손가락으로 등록하세요.",
            "SLOT_USED" => "센서의 이 번호에는 이미 다른 지문이 있습니다.",
            "SLOT_RANGE" => "센서에 더 저장할 번호가 없습니다.",
            "STORE" => "센서에 저장하지 못했습니다.",
            "CANCELLED" => "취소됐습니다.",
            "NOSENSOR" => "지문센서가 응답하지 않습니다.",
            _ => "등록 실패: " + string.Join(' ', parts),
        };
    }
}
