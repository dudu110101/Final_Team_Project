using VisionCell.Cam2Inspection;

namespace VisionCell.Wpf;

internal static class Bootstrap
{
    [STAThread]
    internal static int Main(string[] args)
    {
        if (InspectionWorkerProgram.IsWorker(args))
            return InspectionWorkerProgram.RunAsync(args).GetAwaiter().GetResult();

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
