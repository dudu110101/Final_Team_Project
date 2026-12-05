using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VisionCell.Cam2Inspection;

[SupportedOSPlatform("windows")]
internal sealed class UpperHttpWorker(string directory)
{
    private static readonly string[] ImagePaths =
        ["/last-capture.png", "/last-capture-qr.png", "/last-capture-original.png", "/last-capture-color.png"];
    private static readonly HashSet<string> Commands = new(StringComparer.Ordinal)
    {
        "/save", "/mode", "/calibration", "/inspection/displayed", "/camera/devices", "/camera/select",
        "/roi/start", "/roi/save", "/roi/cancel", "/camera/start", "/camera/save", "/camera/cancel"
    };
    private readonly UpperLiveInspection _inspection = new(directory);

    internal async Task RunAsync()
    {
        using var stop = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var page = typeof(UpperHttpWorker).Assembly.GetManifestResourceStream("InspectionPage.html") ??
            throw new IOException("검사 화면을 찾을 수 없습니다.");
        using var content = new MemoryStream();
        await page.CopyToAsync(content);
        byte[] html = content.ToArray();
        var camera = _inspection.RunAsync(stop.Token);
        _ = Task.Run(async () =>
        {
            try
            {
                while (await Console.In.ReadLineAsync() is { } line)
                {
                    const string pause = "CAM2_PAUSE_FOR_SIDE=";
                    const string resume = "CAM2_RESUME_AFTER_SIDE=";
                    if (line.StartsWith(pause, StringComparison.Ordinal))
                    {
                        var request = line[pause.Length..].Split(',', 2);
                        if (request.Length == 2 && Guid.TryParseExact(request[0], "N", out _) &&
                            long.TryParse(request[1], out long deadline))
                        {
                            bool accepted = _inspection.PauseCameraForSide(request[0], deadline);
                            Console.WriteLine($"VISIONCELL_CAM2_SIDE_PRIORITY={request[0]},{(accepted ? 1 : 0)}");
                        }
                    }
                    else if (line.StartsWith(resume, StringComparison.Ordinal))
                        _inspection.ResumeCameraAfterSide(line[resume.Length..]);
                }
            }
            finally { stop.Cancel(); }
        });
        Console.WriteLine($"VISIONCELL_CAM2_PORT={port}");
        Console.Out.Flush();
        var clients = new List<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                clients.RemoveAll(task => task.IsCompleted);
                if (clients.Count >= 24)
                {
                    client.Dispose();
                    continue;
                }
                clients.Add(ServeAsync(client, port, html, stop.Token));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            stop.Cancel();
            listener.Stop();
            await Task.WhenAll(clients);
            await camera;
        }
    }

    private async Task ServeAsync(TcpClient client, int port, byte[] html, CancellationToken token)
    {
        using (client)
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var request = await Request.Read(stream, port, deadline.Token);
                if (request is null)
                    return;
                string path = request.Target.AbsolutePath;
                if (request.Method == "GET")
                {
                    if (path == "/")
                        await Write(stream, 200, html, "text/html; charset=utf-8", token);
                    else if (path == "/status")
                        await Json(stream, 200, _inspection.Status(), token);
                    else if (path == "/cam2-preview.jpg")
                    {
                        var preview = _inspection.Preview();
                        if (preview is not { } frame)
                            await Write(stream, 204, [], "image/jpeg", token);
                        else if (request.Headers.GetValueOrDefault("If-None-Match") == frame.Tag)
                            await Write(stream, 304, [], "image/jpeg", token, frame.Tag);
                        else
                            await Write(stream, 200, frame.Data, "image/jpeg", token, frame.Tag);
                    }
                    else if (path == "/snapshot.png")
                        await Write(stream, 200, _inspection.Snapshot(), "image/png", token);
                    else if (ImagePaths.Contains(path))
                    {
                        string? id = request.Target.Query.StartsWith("?id=", StringComparison.Ordinal)
                            ? Uri.UnescapeDataString(request.Target.Query[4..]) : null;
                        if (_inspection.Evidence(path, id) is { } evidence)
                            await Write(stream, 200, evidence, "image/png", token);
                        else
                            await Json(stream, 404, new { error = "저장된 자동촬영 사진이 없습니다." }, token);
                    }
                    else if (path == "/stream")
                        await StreamFrames(stream, token);
                    else
                        await Json(stream, 404, new { error = "없는 요청입니다." }, token);
                    return;
                }
                if (request.Method == "POST" && Commands.Contains(path))
                {
                    if (!string.Equals(request.Headers.GetValueOrDefault("Content-Type")?.Split(';')[0].Trim(),
                        "application/json", StringComparison.OrdinalIgnoreCase))
                    {
                        await Json(stream, 415, new { error = "JSON 요청이 필요합니다." }, token);
                        return;
                    }
                    if (request.Body.Length == 0 || JsonNode.Parse(request.Body) is not JsonObject body)
                        throw new ArgumentException("JSON 객체를 보내세요.");
                    var result = await Task.Run(() => _inspection.Command(path, body), token);
                    await Json(stream, 200, result, token);
                    return;
                }
                await Json(stream, 404, new { error = "없는 요청입니다." }, token);
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException or EndOfStreamException) { }
            catch (Exception error) when (UpperLiveInspection.IsInspectionError(error))
            {
                try
                {
                    int status = error is ArgumentException or JsonException ? 400 : 409;
                    await Json(stream, status, new { error = error.Message }, token);
                }
                catch (Exception disconnected) when (disconnected is SocketException or IOException or InvalidOperationException or OperationCanceledException) { }
            }
        }
    }

    private async Task StreamFrames(NetworkStream stream, CancellationToken token)
    {
        // A bounded idle period lets a closed thumbnail release its connection even when USB is down.
        await Headers(stream, 200, "multipart/x-mixed-replace; boundary=frame", null, null, token);
        string? previous = null;
        double lastFrame = SideCameraWorker.Monotonic();
        while (!token.IsCancellationRequested && SideCameraWorker.Monotonic() - lastFrame < 10)
        {
            if (_inspection.Preview() is { } frame && frame.Tag != previous)
            {
                byte[] header = Encoding.ASCII.GetBytes($"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Data.Length}\r\n\r\n");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                await stream.WriteAsync(header, deadline.Token);
                await stream.WriteAsync(frame.Data, deadline.Token);
                await stream.WriteAsync("\r\n"u8.ToArray(), deadline.Token);
                previous = frame.Tag;
                lastFrame = SideCameraWorker.Monotonic();
            }
            await Task.Delay(45, token);
        }
    }

    private static Task Json(NetworkStream stream, int status, object data, CancellationToken token) =>
        Write(stream, status, JsonSerializer.SerializeToUtf8Bytes(data, InspectionJson.Options), "application/json; charset=utf-8", token);

    private static async Task Write(NetworkStream stream, int status, byte[] data, string contentType, CancellationToken token, string? tag = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await Headers(stream, status, contentType, status is 204 or 304 ? null : data.Length, tag, deadline.Token);
        if (data.Length > 0)
            await stream.WriteAsync(data, deadline.Token);
    }

    private static ValueTask Headers(NetworkStream stream, int status, string contentType, int? length, string? tag, CancellationToken token)
    {
        string reason = status switch
        {
            200 => "OK", 204 => "No Content", 304 => "Not Modified", 400 => "Bad Request", 404 => "Not Found",
            415 => "Unsupported Media Type", _ => "Conflict"
        };
        string size = length is null ? "" : $"Content-Length: {length}\r\n";
        string etag = tag is null ? "" : $"ETag: {tag}\r\n";
        return stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\n{size}{etag}Cache-Control: no-store\r\nConnection: close\r\n\r\n"), token);
    }

    private sealed record Request(string Method, Uri Target, Dictionary<string, string> Headers, byte[] Body)
    {
        internal static async Task<Request?> Read(NetworkStream stream, int port, CancellationToken token)
        {
            const int maxHeader = 16 * 1024;
            const int maxBody = 4096;
            byte[] bytes = new byte[maxHeader + maxBody];
            int received = 0;
            int end = -1;
            while (received < maxHeader)
            {
                int count = await stream.ReadAsync(bytes.AsMemory(received, maxHeader - received), token);
                if (count == 0)
                    return null;
                int previous = received;
                received += count;
                end = bytes.AsSpan(Math.Max(0, previous - 3), received - Math.Max(0, previous - 3)).IndexOf("\r\n\r\n"u8);
                if (end >= 0)
                {
                    end += Math.Max(0, previous - 3);
                    break;
                }
            }
            if (end < 0)
                throw new ArgumentException("HTTP 헤더 크기를 확인하세요.");
            var lines = Encoding.ASCII.GetString(bytes, 0, end).Split("\r\n");
            var start = lines[0].Split(' ');
            string origin = $"http://127.0.0.1:{port}";
            if (start is not [var method, var path, "HTTP/1.1" or "HTTP/1.0"] || !path.StartsWith('/') ||
                path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\') ||
                !Uri.TryCreate(origin + path, UriKind.Absolute, out var target))
                throw new ArgumentException("요청 주소를 확인하세요.");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in lines.Skip(1))
            {
                int index = line.IndexOf(':');
                if (index <= 0)
                    throw new ArgumentException("HTTP 헤더를 확인하세요.");
                string key = line[..index].Trim();
                string value = line[(index + 1)..].Trim();
                if (!headers.TryAdd(key, value) && key is "Host" or "Content-Length" or "Origin")
                    throw new ArgumentException("중복 HTTP 헤더가 있습니다.");
            }
            if (headers.GetValueOrDefault("Host") != $"127.0.0.1:{port}" ||
                headers.TryGetValue("Origin", out var requester) && requester != origin ||
                headers.ContainsKey("Transfer-Encoding"))
                throw new ArgumentException("로컬 검사 화면 요청만 사용할 수 있습니다.");
            int length = 0;
            if (headers.TryGetValue("Content-Length", out var size) &&
                (!int.TryParse(size, out length) || length is < 0 or > maxBody))
                throw new ArgumentException("요청 크기를 확인하세요.");
            int offset = end + 4;
            while (received < offset + length)
            {
                int count = await stream.ReadAsync(bytes.AsMemory(received, offset + length - received), token);
                if (count == 0)
                    throw new EndOfStreamException();
                received += count;
            }
            return new Request(method, target, headers, bytes.AsSpan(offset, length).ToArray());
        }
    }
}
