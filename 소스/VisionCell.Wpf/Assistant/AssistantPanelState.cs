using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;

namespace VisionCell.Wpf.Assistant;

public sealed class AssistantPanelState : INotifyPropertyChanged
{
    private readonly ObservableCollection<AssistantTurn> turns = [];
    public IEnumerable Turns => turns;
    public IEnumerable Shortcuts => AssistantShortcuts.All;
    public bool IsOpen { get; private set; }
    public GridLength ColumnWidth => IsOpen ? new(380) : new(1, GridUnitType.Star);
    private AssistantTurn? _question, _incident;
    private bool _serverLookup;
    private string _modelStatus = AssistantLabels.ModelPreparing;
    public bool IsBusy => _question is not null;
    internal bool CanPrepareIncident => _incident is null && !IsBusy;
    // While the model loads at start-up, questions wait so the first answer does not run into the time limit.
    public bool IsPreparing { get; private set; }
    public bool CanSend => !IsBusy && !IsPreparing;
    public bool CanSendShortcut => !IsBusy;
    public string ModelStatus => IsBusy ? (_serverLookup ? "서버 조회 중" : AssistantLabels.ModelBusy) : _modelStatus;
    public bool IsModelReady => ModelStatus == AssistantLabels.ModelReady;
    public bool IsModelPreparing => ModelStatus == AssistantLabels.ModelPreparing;
    public bool IsModelBusy => IsBusy;
    public bool LastServerQueryFailed { get; private set; }
    public string LastServerQuery { get; private set; } = "";
    public bool ShowServerQuery => LastServerQueryFailed;
    public string InputHint => IsBusy ? (_serverLookup ? "질문에 필요한 서버 기록을 조회하고 있습니다." : "답변을 작성하고 있습니다.")
        : IsPreparing ? "AI 모델 준비 중입니다. 위 버튼으로 서버 현황을 바로 조회할 수 있습니다." : "";
    public bool ShowInputHint => InputHint.Length > 0;
    public string SendLabel => IsBusy ? (_serverLookup ? "조회 중" : "답변 중") : IsPreparing ? "준비 중" : "보내기";
    public string StripText { get; private set; } = "";
    public bool ShowStrip => StripText.Length > 0;
    internal Action<AssistantMode, string>? Request { get; set; }
    internal Action? Closed { get; set; }
    internal (AssistantQuestion Question, AssistantAnswer Answer)? LastContext { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetOpen(bool open)
    {
        bool wasOpen = IsOpen;
        IsOpen = open;
        Changed();
        if (wasOpen && !open) Closed?.Invoke();
    }
    internal bool TryBeginQuestion(AssistantTurn turn, bool serverLookup)
    {
        if (IsBusy) return false;
        _question = turn;
        _serverLookup = serverLookup;
        Changed();
        return true;
    }

    internal bool TryBeginIncident(AssistantTurn turn)
    {
        if (!CanPrepareIncident) return false;
        _incident = turn;
        return true;
    }

    internal void Finish(AssistantTurn turn)
    {
        if (ReferenceEquals(_incident, turn)) _incident = null;
        if (!ReferenceEquals(_question, turn)) return;
        if (turn.Answer is { } answer)
        {
            if (turn.ParsedQuestion is { Unsupported: null, BasisOf: null } question)
                LastContext = (question, answer);
            if (_serverLookup)
            {
                LastServerQueryFailed = answer.QueryFailed;
                LastServerQuery = answer.QueryFailed ? answer.Source : "조회 완료";
            }
        }
        _question = null;
        _serverLookup = false;
        Changed();
    }

    internal void SetPreparing(bool preparing) { IsPreparing = preparing; Changed(); }
    internal void SetModel(string state) { _modelStatus = state; Changed(); }
    internal void SetStrip(string text)
    {
        if (StripText == text) return;
        StripText = text;
        Changed();
    }

    internal void Show(AssistantTurn turn)
    {
        turns.Remove(turn);
        turns.Add(turn);
        if (turns.Count > 20) turns.RemoveAt(0);
    }

    internal void Reset()
    {
        turns.Clear();
        StripText = "";
        IsOpen = false;
        _question = _incident = null;
        _serverLookup = false;
        LastServerQueryFailed = false;
        LastServerQuery = "";
        LastContext = null;
        Changed();
    }

    private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}

// One sentence of the answer. Only sentences that guess at a cause carry the "추정" tag.
public sealed record AnswerSentence(string Text, bool IsEstimate)
{
    private static readonly System.Text.RegularExpressions.Regex Estimate = new(
        // "집기 추정" is the name of the D22 sensor judgement, not a guess, so it does not count.
        @"(?<!집기\s?)(?<!센서로\s?)추정|가능성|수\s*있|일\s*수|것으로\s*보|듯|확인\s*필요|확인이\s*필요|가능한\s*원인|보입니다");

    internal static AnswerSentence[] Split(string text) => System.Text.RegularExpressions.Regex
        .Split(text.Trim(), @"(?<=[.!?。])\s+|\n+")
        .Where(part => part.Trim().Length > 0)
        .Select(part => new AnswerSentence(part.Trim(), Estimate.IsMatch(part)))
        .ToArray();
}

internal sealed class AssistantTurn(string question, AssistantQuestion? parsedQuestion = null) : INotifyPropertyChanged
{
    internal const string Reading = "기록 조회 중";
    internal const string Choosing = "질문에 맞는 기록 고르는 중";
    internal const string Writing = "AI 설명 작성 중";

    public string Question { get; } = question;
    internal AssistantQuestion? ParsedQuestion { get; } = parsedQuestion;
    public AssistantAnswer? Answer { get; private set; }
    public string Status { get; private set; } = "분석 중";
    // Progress shown at the top of the card until the answer is complete.
    public bool IsWorking { get; private set; } = true;
    public bool IsDone => !IsWorking;
    public string Stage { get; private set; } = Reading;
    public double Seconds { get; private set; }
    public string ElapsedText => $"{Math.Floor(Seconds):0}초";
    public string StatusLine => Status == "완료" ? $"완료 · {Seconds:0.#}초" : Status;
    public string ExplanationTitle => IsWorking ? "설명·추정 · 작성 중…" : "설명·추정 (확인 필요)";
    // The answer to the question comes first: the AI sentences, or the code summary when the AI gave none.
    public string AnswerText => HasExplanation ? Explanation : IsDone ? Answer?.Lead ?? "" : "";
    public bool ShowAnswer => AnswerText.Length > 0;
    public string AnswerTitle => Answer is { IsServerSummary: true } or { HasReport: true } ? Answer.Title :
        IsWorking ? "AI 답변 · 작성 중…" : HasExplanation ? "AI 답변" : "기록 요약";
    public AnswerSentence[] AnswerSentences => AnswerSentence.Split(AnswerText);
    public string FactsHeader => $"확인된 사실 {Answer?.Facts.Length ?? 0}개";
    // Bottom line: completion time and the query basis (server connection, time range).
    // The daily report shows the same five numbers in the panel and in its window.
    public bool ShowReportTiles => Answer is { HasReport: true };
    // The report window shows the AI summary only when the model actually wrote one.
    public bool ShowReportSummary => HasExplanation || HasAiCheck;
    public bool ShowReportStatus => !IsWorking && Status != "완료";
    public string FooterText => Status != "완료" || Answer is null ? StatusLine :
        Answer.IsServerSummary && Answer.BadgeList.Length > 1 ? Answer.BadgeList[1] : $"조회 {Answer.AsOf.ToLocalTime():HH:mm:ss}";
    public string Explanation { get; private set; } = "";
    public string AiCheck { get; private set; } = "";
    public string Notice { get; private set; } = "";
    public bool HasExplanation => Explanation.Length != 0;
    public bool HasAiCheck => AiCheck.Length != 0;
    public bool HasNotice => Notice.Length != 0;
    public bool HasAnswer => Answer is not null;
    public bool ShowStatus => !IsWorking;
    public bool ShowPanelStatus => IsDone && (Status != "완료" || Answer?.ShowPanelBasis == true);
    public bool HasChecks => Answer?.Checks.Length > 0 || HasAiCheck;
    public bool ShowPanelChecks => HasChecks && Answer is not { IsServerSummary: true, IsReport: true };
    public bool HasEvidence => Answer?.Evidence.Length > 0;
    public bool CanCopy => Answer?.IsReport == true && !IsWorking;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetStage(string stage)
    {
        if (!IsWorking || Stage == stage) return;
        Stage = stage;
        Changed();
    }

    internal void Tick(TimeSpan elapsed)
    {
        Seconds = elapsed.TotalSeconds;
        Changed();
    }

    internal void ShowFacts(AssistantAnswer answer) { Answer = answer; Changed(); }
    internal void ShowNarration(AssistantNarration narration)
    {
        Explanation = narration.Explanation;
        AiCheck = narration.Check;
        Notice = narration.Notice;
        if (IsWorking && Explanation.Length > 0) Stage = Writing;
        Changed();
    }

    internal void Complete(AssistantRun run)
    {
        Answer = run.Answer;
        IsWorking = false;
        Status = run.Answer.QueryFailed ? "조회 실패" : run.Model == ModelUse.Failed ? "AI 분석 실패 · 조회 결과만 표시" : "완료";
        ShowNarration(run.Narration);
    }

    internal void CopyNotice(string message) { Status = message; Changed(); }
    internal string ReportText => Answer?.ToReportText(Explanation, AiCheck, Notice) ?? "";
    private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
