using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

public static class InspectionWorkerProgram
{
    public static bool IsWorker(string[] args) => args.Length > 0 && args[0] is "--side-worker" or "--upper-worker";

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var mode, var inspectionDirectory] || !IsWorker(args) || !OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Usage on Windows: VisionCell --upper-worker|--side-worker <Inspection folder>");
            return 2;
        }
        var encoding = new UTF8Encoding(false);
        Console.SetIn(new StreamReader(Console.OpenStandardInput(), encoding));
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError(), encoding) { AutoFlush = true });
        try
        {
            if (mode == "--upper-worker")
                await new UpperHttpWorker(Path.GetFullPath(inspectionDirectory)).RunAsync();
            else
                await new SideCameraWorker(Path.GetFullPath(inspectionDirectory)).RunAsync();
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                                      InvalidOperationException or JsonException or ArgumentException or COMException or
                                      OpenCVException or SocketException)
        {
            if (mode == "--side-worker")
                SideCameraWorker.Send(new { type = "status", ready = false, message = error.Message });
            else
                Console.Error.WriteLine(error);
            return 1;
        }
    }
}
