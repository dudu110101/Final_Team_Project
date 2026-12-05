using System.IO.Ports;
using System.Text;

namespace VisionCell.Wpf;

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
        catch (System.IO.IOException) { }
        _port?.Dispose();
    }

    internal string? Poll(int milliseconds) => _read(milliseconds);

    internal void Ping() => _write("PING");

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
}
