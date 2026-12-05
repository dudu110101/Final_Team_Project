using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace VisionCell.Wpf;

internal sealed class RejectPiConnection : IRejectServoPort
{
    internal const int PortNumber = 8772;
    private readonly TcpClient _client = new() { NoDelay = true, SendTimeout = 100, ReceiveTimeout = 100 };
    private readonly byte[] _buffer = new byte[256];
    private readonly StringBuilder _line = new();
    private int _offset, _count;

    internal RejectPiConnection(RejectServoSettings settings, CancellationToken token, int port = PortNumber)
    {
        try
        {
            var key = settings.SharedKey();
            if (key is null)
                throw new InvalidOperationException("CAM2 배출 설정에서 파이 공유 키를 다시 입력하세요.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try { _client.ConnectAsync(IPAddress.Parse(settings.Host), port, timeout.Token).AsTask().GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new TimeoutException("파이 Wi-Fi 연결 시간이 초과됐습니다."); }

            string challenge = ReadResponse(token);
            const string prefix = "CHALLENGE ";
            if (!challenge.StartsWith(prefix, StringComparison.Ordinal) || challenge.Length != prefix.Length + 48 ||
                !challenge[prefix.Length..].All(char.IsAsciiHexDigit))
                throw new IOException("CAM2 파이 인증 요청 형식이 올바르지 않습니다.");
            byte[] digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.ASCII.GetBytes(challenge[prefix.Length..]));
            token.ThrowIfCancellationRequested();
            Write("AUTH " + Convert.ToHexString(digest).ToLowerInvariant());
            try
            {
                if (ReadResponse(token) != "READY") throw new IOException("READY 응답 없음");
            }
            catch (Exception error) when (error is IOException or SocketException or TimeoutException)
            {
                throw new IOException("파이 인증 실패 · 파이에 입력한 공유 키와 Wi-Fi 연결을 확인하세요.", error);
            }
        }
        catch { _client.Dispose(); throw; }
    }

    internal static string Probe(RejectServoSettings settings, CancellationToken token, int port = PortNumber)
    {
        using var peer = new RejectPiConnection(settings, token, port);
        peer.Write("PING");
        if (peer.ReadResponse(token, reply => reply is not ("ESTOP" or "ESTOP_CLEAR")) != "PONG CAM2-REJECT")
            throw new IOException("CAM2 배출 파이의 식별 응답이 올바르지 않습니다.");
        peer.Write("CHECK");
        return peer.ReadResponse(token, reply => reply != "ESTOP_CLEAR") switch
        {
            "DISARMED" => "연결 확인 · 비상정지 해제 · 서보 출력 대기",
            "ESTOP" => "연결 확인 · 비상정지 입력 활성",
            _ => throw new IOException("배출 파이의 대기 상태를 확인할 수 없습니다.")
        };
    }

    private string ReadResponse(CancellationToken token, Func<string, bool>? accept = null)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(3))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string reply = Read();
                if (accept is null || accept(reply)) return reply;
            }
            catch (TimeoutException) { }
        }
        throw new TimeoutException("배출 파이 응답 시간이 초과됐습니다.");
    }

    public void Write(string command) => _client.GetStream().Write(Encoding.ASCII.GetBytes(command + "\n"));

    public string Read()
    {
        if (_offset == _count)
        {
            if (!_client.Client.Poll(50_000, SelectMode.SelectRead)) throw new TimeoutException();
            _offset = 0;
            _count = _client.GetStream().Read(_buffer);
            if (_count == 0) throw new EndOfStreamException("배출 파이의 Wi-Fi 연결이 종료되었습니다.");
        }
        while (_offset < _count)
        {
            byte ch = _buffer[_offset++];
            if (ch == '\n')
            {
                string reply = _line.ToString().TrimEnd('\r');
                _line.Clear();
                return reply;
            }
            if ((ch < 32 && ch != '\r') || ch > 126 || _line.Length >= 100)
                throw new IOException("배출 파이의 응답 형식이 올바르지 않습니다.");
            _line.Append((char)ch);
        }
        // Retain the prefix across timed reads when TCP splits one line.
        throw new TimeoutException();
    }

    public void Dispose() => _client.Dispose();
}
