using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VisionCell.Wpf;
using VisionCell.Wpf.Models;

if (args is ["--supply-resume-sim" or "--supply-resume-fault-sim" or "--pallet-exchange-sim", var package, var firmware])
{
    try { await SupplyResumeChecks.RunAsync(package, firmware, changeInlet: args[0] == "--supply-resume-fault-sim", pallet: args[0] == "--pallet-exchange-sim"); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args.Contains("--pallet-agvs"))
{
    try { await PalletAgvChecks.RunAsync(); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args.Contains("--cam2-archive"))
{
    try { Cam2ArchiveChecks.Run(); ProductHistorySelectionChecks.Run(); PlacementArchiveChecks.Run(); QrHistoryPhotoChecks.Run(); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args.Contains("--placement-trace"))
{
    try { NormalPlacementTraceChecks.Run(); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args.Contains("--agv-transport"))
{
    try { await AgvTransportChecks.RunAsync(); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args.Contains("--agv1"))
{
    try { Agv1Checks.Run(); }
    catch (Exception error) { Console.Error.WriteLine(error.Message); Environment.ExitCode = 1; }
    return;
}

if (args is ["--reject-pi", var piScript])
{
    try { await RejectPiChecks.RunAsync(piScript); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args.Contains("--reject-servo"))
{
    try { await RejectServoChecks.RunAsync(); }
    catch (Exception error) { Console.Error.WriteLine(error.Message); Environment.ExitCode = 1; }
    return;
}

if (args.Contains("--assistant") || args.Contains("--assistant-ollama") || args.Contains("--assistant-ui") || args.Contains("--assistant-render"))
{
    try { await AssistantChecks.RunAsync(args); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

var display = new ConnectionDisplay();

void Expect(string expected)
{
    string actual = display.Status;
    if (actual != expected) throw new Exception($"expected {expected}, got {actual}");
}

display.Begin();
for (int i = 1; i <= 8; i++)
{
    display.Check();
    Expect("재확인 중");
}
display.Received();
display.Check();
Expect("연결 정상");
for (int i = 1; i <= 8; i++)
{
    display.Check();
    Expect("재확인 중");
}
display.Check();
Expect("연결 끊김");
display.Check();
Expect("연결 끊김");
display.Received();
Expect("연결 정상");
display.End();
display.Received();
display.Check();
Expect("미연결");
display.Begin();
display.Check();
Expect("재확인 중");
var side = new ConnectionDisplay();
side.Begin();
side.Received();
display.Received();
for (int i = 0; i < 10; i++)
{
    display.Received();
    display.Check();
    side.Check();
}
if (!display.IsOnline || ConnectionDisplay.Combined(display, side) != "연결 끊김")
    throw new Exception("One healthy camera masked the other camera's loss.");
side.Received();
if (ConnectionDisplay.Combined(display, side) != "연결 정상")
    throw new Exception("CAM2 did not recover.");
// Exercise the actual CAM3 feed and equipment card. An invalid frame must stop
// being available for inspection even while the connection badge is still retrying.
var feed = new LiveFeed(InspectionLine.Cameras[2], new Uri("http://127.0.0.1/"));
var board = new EquipmentBoard();
board.BindConnections(new(), new(), new(), display, side, feed.Connection);
feed.Connection.Begin();
var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Gray8, null, new byte[] { 0 }, 1);
image.Freeze();
feed.Update(image, "ok", Stopwatch.GetTimestamp());
feed.Connection.Check();
var card = board.Cards.Single(c => c.Name.StartsWith("CAM3"));
if (card.Status != "연결 정상" || feed.LoadingInspectionImage is null) throw new Exception("CAM3 online");
feed.Update(null, "timeout", 0);
if (feed.LoadingInspectionImage != null) throw new Exception("Stale image remained available for inspection.");
for (int i = 1; i <= 8; i++)
{
    feed.Connection.Check();
    if (card.Status != "재확인 중") throw new Exception($"CAM3 dashboard disconnected at {i}.");
}
feed.Connection.Check();
if (!card.ConfirmedLost) throw new Exception("CAM3 loss missing on equipment board.");
feed.Update(image, "ok", Stopwatch.GetTimestamp());
if (!card.ConfirmedOnline) throw new Exception("CAM3 recovery missing on equipment board.");
feed.Reset();
if (card.Status != "미연결") throw new Exception("Old display leaked across sessions.");
Console.WriteLine("PASS: 9 checks, recovery, independent CAM2 cameras, CAM3 equipment card, immediate inspection interlock, session reset.");
Cam2DeliveryChecks.Run();
Cam2CaptureChecks.Run();
await ShutdownDeliveryChecks.RunAsync();
