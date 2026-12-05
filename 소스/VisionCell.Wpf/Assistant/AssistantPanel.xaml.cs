using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace VisionCell.Wpf.Assistant;

public partial class AssistantPanel : UserControl
{
    public AssistantPanel() => InitializeComponent();

    private void ClosePanel(object sender, RoutedEventArgs e) => (DataContext as AssistantPanelState)?.SetOpen(false);

    private void Suggested(object sender, RoutedEventArgs e)
    {
        if (DataContext is AssistantPanelState { CanSendShortcut: true } state && sender is Button { DataContext: AssistantShortcut shortcut })
            state.Request?.Invoke(AssistantMode.Free, shortcut.Question);
    }

    private void SendQuestion(object sender, RoutedEventArgs e) => Submit();

    private void SubmitOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Submit();
    }

    private void Submit()
    {
        string question = QuestionInput.Text.Trim();
        if (question.Length == 0 || DataContext is not AssistantPanelState { CanSend: true, Request: { } request }) return;
        QuestionInput.Clear();
        request(AssistantMode.Free, question);
    }

    private void ConversationChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange > 0 && e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - e.ExtentHeightChange - 16)
            Conversation.ScrollToBottom();
    }

    private void CopyReport(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AssistantTurn { CanCopy: true } turn }) Copy(turn);
    }

    internal static void Copy(AssistantTurn turn)
    {
        try { Clipboard.SetText(turn.ReportText); turn.CopyNotice("보고서 텍스트 복사됨"); }
        catch (ExternalException) { turn.CopyNotice("클립보드 사용 중 · 다시 복사하세요."); }
    }

    // The one-page report opens in its own window; the panel keeps only the summary numbers.
    private void OpenReport(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AssistantTurn { Answer.Report: not null } turn }) return;
        try { new AssistantReportWindow(turn) { Owner = Window.GetWindow(this) }.Show(); }
        catch (InvalidOperationException) { }
    }
}
