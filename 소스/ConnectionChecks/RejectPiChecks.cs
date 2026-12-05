using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using VisionCell.Wpf;

internal static class RejectPiChecks
{
    // GPIO is simulated. Use the shipped Python server and the production C# transport.
    internal static async Task RunAsync(string script)
    {
        const string fixture = """
            import os, runpy, socket, sys, threading
            serve = runpy.run_path(sys.argv[1])["serve_wifi"]
            class Listener(socket.socket):
                def listen(self, backlog):
                    super().listen(backlog)
                    print(self.getsockname()[1], flush=True)
            socket.socket = Listener
            serve.__globals__["WIFI_PORT"] = 0
            button = threading.Event()
            def contacts():
                for line in sys.stdin:
                    if line.strip() == "OPEN": button.set()
                    else: button.clear()
            threading.Thread(target=contacts, daemon=True).start()
            serve("127.0.0.1", os.environ["CAM2_TEST_KEY"].encode(), lambda angle: None, button.is_set)
            """;
        string key = "검증-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var start = new ProcessStartInfo("python") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (string arg in new[] { "-B", "-X", "utf8", "-u", "-c", fixture, Path.GetFullPath(script) })
            start.ArgumentList.Add(arg);
        start.Environment["CAM2_TEST_KEY"] = key;
        using var server = Process.Start(start)!;
        var timeout = TimeSpan.FromSeconds(6);
        try
        {
            int port = int.Parse(await server.StandardOutput.ReadLineAsync().WaitAsync(timeout)
                ?? throw new IOException("Python CAM2 test listener did not start."));
            _ = server.StandardOutput.ReadToEndAsync();
            var settings = new RejectServoSettings("127.0.0.1", 0).WithKey(key);
            try
            {
                RejectPiConnection.Probe(settings.WithKey(key + "x"), default, port);
                throw new InvalidOperationException("Wrong key accepted.");
            }
            catch (IOException ex) when (ex.Message.Contains("인증 실패")) { }
            if (!RejectPiConnection.Probe(settings, default, port).Contains("비상정지 해제"))
                throw new InvalidOperationException("Unexpected idle probe response.");
            RejectServoRun StartRun(bool paused = false) => new(settings, () => new RejectPiConnection(settings, default, port), startPaused: paused);
            var run = StartRun();
            try
            {
                await run.Ready.WaitAsync(timeout);
                foreach (string command in new[] { "OK", "NG" })
                {
                    var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    run.Schedule(command, receipt);
                    await receipt.Task.WaitAsync(timeout);
                }
                await Task.Delay(1000); // Armed beyond the Python 750 ms watchdog.
                await server.StandardInput.WriteLineAsync("OPEN");
                await server.StandardInput.FlushAsync();
                try { await run.Completion.WaitAsync(timeout); throw new InvalidOperationException("Missing ESTOP."); }
                catch (RejectServoEstopException) { }
            }
            finally { try { await run.CloseAsync(); } catch (RejectServoEstopException) { } }
            if (!RejectPiConnection.Probe(settings, default, port).Contains("비상정지 입력 활성"))
                throw new InvalidOperationException("Probe missed the open contact.");
            var locked = StartRun(paused: true);
            try { await locked.Ready.WaitAsync(timeout); throw new InvalidOperationException("Reset accepted an open contact."); }
            catch (RejectServoEstopException) { }
            finally { try { await locked.CloseAsync(); } catch (RejectServoEstopException) { } }
            await server.StandardInput.WriteLineAsync("CLOSE");
            await server.StandardInput.FlushAsync();
            var next = StartRun(paused: true);
            try
            {
                await next.Ready.WaitAsync(timeout);
                await Task.Delay(450);
                await next.SetPausedAsync(false).WaitAsync(timeout);
                server.Kill();
                try { await next.Completion.WaitAsync(timeout); throw new Exception("Missing link-loss fault."); }
                catch (Exception ex) when (ex is not TimeoutException && RejectServoRun.IsLinkLost(ex)) { }
            }
            finally { try { await next.CloseAsync(); } catch (Exception ex) when (RejectServoRun.IsLinkLost(ex)) { } }
            Console.WriteLine("PASS: Python/C# Wi-Fi authentication, non-motion probe, ACK OK/NG, heartbeat, ESTOP and link loss.");
        }
        finally { if (!server.HasExited) server.Kill(); await server.WaitForExitAsync(); }
    }
}
