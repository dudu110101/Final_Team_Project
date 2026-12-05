using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VisionCell.Wpf.Assistant;

// Renders the assistant panel and report window from separated test data to PNG files for a visual check.
// Usage: ConnectionChecks --assistant-render <output folder>
internal static class AssistantRender
{
    internal static Task RunAsync(string[] args)
    {
        int index = Array.IndexOf(args, "--assistant-render");
        string folder = index + 1 < args.Length ? args[index + 1] : Path.Combine(Path.GetTempPath(), "vc-assistant-render");
        Directory.CreateDirectory(folder);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { Render(folder); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw failure;
        Console.WriteLine("RENDERED · " + folder);
        return Task.CompletedTask;
    }

    private static void Render(string folder)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string dictionary in new[] { "Theme", "Themes/ConsoleInputs", "Screens/Monitor" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"/VisionCell.Wpf;component/{dictionary}.xaml", UriKind.Relative) });
        foreach (string mode in new[] { "Light", "Dark" })
        {
            var theme = new ResourceDictionary { Source = new Uri($"/VisionCell.Wpf;component/Themes/{mode}.xaml", UriKind.Relative) };
            app.Resources.MergedDictionaries.Add(theme);
            RenderMode(folder, mode);
            app.Resources.MergedDictionaries.Remove(theme);
        }
        app.Shutdown();
    }

    private static void RenderMode(string folder, string mode)
    {
        var data = AssistantChecks.Sample();
        using var engine = new AssistantEngine(AssistantSettings.Default with { Enabled = false });
        (string Question, AssistantQuestion Parsed, AssistantNarration Narration)[] samples =
        [
            ("지금 상황?", AssistantQuestion.Preset(AssistantMode.Current),
                new("CAM2는 검사 중이고 CAM1은 시리얼 알람이 열려 있습니다. CAM3는 수신이 오래되어 현재 상태를 판단할 수 없습니다.",
                    "CAM1 라파 중계와 아두이노 응답 기록을 대조하세요.")),
            ("왜 멈췄어?", AssistantQuestion.Preset(AssistantMode.Stop),
                new("CAM1 라파 중계가 아두이노 시리얼 응답을 받지 못한 기록이 있습니다. 가능한 원인(추정)은 시리얼 통신 문제입니다.", "")),
            ("오늘 보고서", AssistantQuestion.Preset(AssistantMode.Report),
                new("CAM3 집기 실패 뒤 재시도로 적재가 확인됐고, CAM1 시리얼 알람이 열려 있습니다. 통신 기록을 먼저 확인할 필요가 있습니다.",
                    "CAM3 집기 실패 시각의 D22 기록을 대조하세요.")),
            ("오늘 집기 실패 몇 번이야?", AssistantQuestion.Parse("오늘 집기 실패 몇 번이야?"),
                new("CAM3에서 D22 감지 유지로 집기 실패가 기록됐고 재시도 뒤 집기 추정 기록이 있습니다.", "")),
        ];
        var state = new AssistantPanelState();
        state.SetPreparing(false);
        state.SetModel(AssistantLabels.ModelReady);
        AssistantTurn? report = null;
        foreach (var sample in samples)
        {
            var run = engine.RunAsync(data, sample.Parsed, null, null, null, default).GetAwaiter().GetResult();
            var turn = new AssistantTurn(sample.Question);
            // The app passes model text through the plain-term conversion; the sample text does the same here.
            var narration = new AssistantNarration(AssistantTerms.Plain(sample.Narration.Explanation), AssistantTerms.Plain(sample.Narration.Check));
            turn.Complete(run with { Narration = narration, Model = ModelUse.Succeeded });
            state.Show(turn);
            if (run.Answer.Report is not null) report = turn;
        }

        var panel = new AssistantPanel { DataContext = state, Width = 380, Height = 3200 };
        Save(panel, 380, 3200, Path.Combine(folder, $"panel-{mode}.png"));

        // Progress states: model still loading at start-up, and an answer being written.
        var progress = new AssistantPanelState();
        progress.SetPreparing(true);
        progress.SetModel(AssistantLabels.ModelPreparing);
        var working = new AssistantTurn("왜 멈췄어?");
        working.ShowFacts(engine.RunAsync(data, AssistantQuestion.Preset(AssistantMode.Stop), null, null, null, default)
            .GetAwaiter().GetResult().Answer);
        working.SetStage(AssistantTurn.Writing);
        working.ShowNarration(new("CAM1 라파 중계가 아두이노 시리얼 응답을"));
        working.Tick(TimeSpan.FromSeconds(6.4));
        progress.Show(working);
        var progressPanel = new AssistantPanel { DataContext = progress, Width = 380, Height = 760 };
        Save(progressPanel, 380, 760, Path.Combine(folder, $"progress-{mode}.png"));
        progress.SetPreparing(false);
        progress.TryBeginQuestion(working, serverLookup: false);
        Save(progressPanel, 380, 760, Path.Combine(folder, $"busy-{mode}.png"));

        if (report is not null) SaveReport(report, "report");
        var daily = new AssistantTurn("일일보고서");
        daily.Complete(new(AssistantOperations.Answer(AssistantTopic.Today, AssistantChecks.HandoverSample()), new(), ModelUse.Skipped));
        SaveReport(daily, "handover");

        void SaveReport(AssistantTurn turn, string name)
        {
            var window = new AssistantReportWindow(turn)
            {
                ShowActivated = false, ShowInTaskbar = false, Left = -6000, Top = -6000, Width = 820, Height = 900
            };
            window.Show();
            window.UpdateLayout();
            if (window.Content is FrameworkElement content) Save(content, (int)content.ActualWidth, (int)content.ActualHeight,
                Path.Combine(folder, $"{name}-{mode}.png"), (Brush)window.Background);
            window.Close();
        }
    }

    private static void Save(FrameworkElement element, int width, int height, string path, Brush? background = null)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(background ?? (Brush)Application.Current.FindResource("ConsoleCanvasBrush"), null, new Rect(0, 0, width, height));
            context.DrawRectangle(new VisualBrush(element), null, new Rect(0, 0, width, height));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
