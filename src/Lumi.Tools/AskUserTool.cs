using System.ComponentModel;
using Lumi.Core.Tools;

namespace Lumi.Tools;

public sealed record AskUserOptionArgs(
    [property: Description("選項的文字，2～50 字，例如「快速版」")] string? Label = null,
    [property: Description("選項的補充說明（可省略），150 字以內")] string? Description = null);

public sealed record AskUserQuestionArgs(
    [property: Description("要問使用者的問題，一句完整的話，300 字以內，結尾加問號")] string? Question = null,
    [property: Description("很短的標題（可省略），例如「版本」「語言」，顯示在問題前面")] string? Header = null,
    [property: Description("選項，2～4 個。不用寫「其他」，系統會自動加上讓使用者自己輸入")] IReadOnlyList<AskUserOptionArgs>? Options = null,
    [property: Description("是否可以複選（預設 false，單選）")] bool MultiSelect = false);

public sealed record AskUserAnswerArgs(
    [property: Description("由系統填入，不要自己填。第幾題（從 0 起算）")] int QuestionIndex = 0,
    [property: Description("由系統填入，不要自己填。選到的選項文字")] IReadOnlyList<string>? Selected = null,
    [property: Description("由系統填入，不要自己填。使用者在「其他」自己輸入的文字（沒有就是 null）")] string? OtherText = null);

public sealed record AskUserArgs(
    [property: Description("要問使用者的題目，1～4 題。只在真的需要使用者做選擇、或缺少關鍵資訊才能繼續時才問")] IReadOnlyList<AskUserQuestionArgs>? Questions = null,
    [property: Description("由系統填入，不要自己填。使用者在問題卡上的回答")] IReadOnlyList<AskUserAnswerArgs>? Answers = null);

/// <summary>
/// 問使用者問題（FT-09）：丟出 1～4 題選擇題，確認區換成問題卡，使用者的回答由確認卡以修改後參數帶回（fx-batch5 D7）。
/// 工具本身不等待：等待、略過、停止都由確認流程處理。排程執行時沒有人可以回答，<see cref="Describe"/> 直接拒絕。
/// </summary>
public sealed class AskUserTool : ToolBase<AskUserArgs>
{
    /// <summary>工具名稱。</summary>
    public const string AskUserToolName = "ask_user";

    private const int MaxTargetLength = 40;
    private const int MaxSummaryLength = 40;

    public override ToolDescriptor Descriptor { get; } = new(
        AskUserToolName, "問你問題",
        "需要使用者做選擇、或缺少關鍵資訊才能繼續時，丟出 1～4 題選擇題讓使用者點選（每題 2～4 個選項，可以複選；系統會自動加上「其他」讓使用者自己輸入）。"
        + "只在真的需要時用，能自己判斷的就不要問；問完等結果再繼續。",
        ToolPermission.ReadOnly, ToolModes.Workbench, TimeSpan.FromSeconds(5),
        Group: ToolGroups.General, Summary: "需要你做選擇時，丟出選擇題讓你點選。", CanAlwaysAllow: false, AlwaysAsk: true);

    /// <summary>參數格式不對：不跳問題卡（卡片沒有內容），直接把原因回給模型；排程執行時照樣回「使用者不在」。</summary>
    protected override ToolPreview DescribeInvalid(string error, ToolContext context) => context.Unattended
        ? new ToolPreview(null, null, Rejection: UnattendedMessage)
        : new ToolPreview(null, null, Rejection: $"參數格式不正確：{error}");

    private const string UnattendedMessage = "使用者現在不在（排程執行），沒辦法回答問題。請依目前的資訊自己判斷，並在結果裡寫出你的假設。";

    protected override ToolPreview Describe(AskUserArgs args, ToolContext context)
    {
        if (context.Unattended)
            return new ToolPreview(null, null, Rejection: UnattendedMessage);

        var error = Validate(args, out var proposal);
        if (error is not null)
            return new ToolPreview(null, null, Rejection: error);

        var first = proposal!.Questions[0].Question;
        var target = first.Length > MaxTargetLength ? first[..MaxTargetLength] + "…" : first;
        return new ToolPreview(target, null, Question: proposal);
    }

    protected override Task<ToolResult> InvokeAsync(AskUserArgs args, ToolContext context, CancellationToken ct)
    {
        if (Validate(args, out _) is { } error)
            return Task.FromResult(ToolResult.Error(error, "參數不正確"));

        var answers = args.Answers;
        if (answers is null || answers.Count == 0)
            return Task.FromResult(ToolResult.Error("沒有收到使用者的回答。", "沒有回答"));

        var questions = args.Questions!;
        var sections = new List<string>();
        var firstAnswer = "";
        for (var i = 0; i < questions.Count; i++)
        {
            var question = questions[i];
            var answer = answers.FirstOrDefault(a => a.QuestionIndex == i);
            var answerText = AnswerText(question, answer);
            if (i == 0)
                firstAnswer = answerText;
            sections.Add($"問題：{question.Question!.Trim()}\n回答：{answerText}");
        }

        var summary = questions.Count == 1
            ? "你選了：" + Truncate(firstAnswer, MaxSummaryLength)
            : $"你回答了 {questions.Count} 題";
        return Task.FromResult(ToolResult.Ok(string.Join("\n\n", sections), summary));
    }

    /// <summary>一題的回答文字。選項只認題目裡有的；單選只取第一個；「其他」超過上限截斷。</summary>
    private static string AnswerText(AskUserQuestionArgs question, AskUserAnswerArgs? answer)
    {
        var labels = question.Options!.Select(o => o.Label!.Trim()).ToList();
        var selected = (answer?.Selected ?? [])
            .Select(s => s?.Trim())
            .Where(s => s is not null && labels.Contains(s, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToList();
        if (!question.MultiSelect && selected.Count > 1)
            selected = selected.Take(1).ToList();

        var other = answer?.OtherText?.Trim();
        if (string.IsNullOrEmpty(other))
            other = null;
        else if (other.Length > UserQuestionFields.MaxOtherTextLength)
            other = other[..UserQuestionFields.MaxOtherTextLength];

        if (selected.Count == 0 && other is null)
            return "（沒有回答）";
        if (selected.Count == 0)
            return other!;
        var chosen = string.Join("、", selected);
        return other is null ? chosen : $"{chosen}（使用者自己輸入：{other}）";
    }

    /// <summary>驗證（D10）。通過時 <paramref name="proposal"/> 是轉好的問題卡內容；不通過回傳給模型看的說明。</summary>
    private static string? Validate(AskUserArgs args, out UserQuestionProposal? proposal)
    {
        proposal = null;
        var questions = args.Questions;
        if (questions is null || questions.Count < 1 || questions.Count > UserQuestionFields.MaxQuestions)
            return $"問題要有 1～{UserQuestionFields.MaxQuestions} 題。";

        var result = new List<UserQuestion>();
        for (var i = 0; i < questions.Count; i++)
        {
            var n = i + 1;
            var q = questions[i];
            var text = q?.Question?.Trim() ?? "";
            if (text.Length == 0)
                return $"第 {n} 題的問題不能是空的。";
            if (text.Length > UserQuestionFields.MaxQuestionLength)
                return $"第 {n} 題的問題太長（上限 {UserQuestionFields.MaxQuestionLength} 字），請縮短。";

            var options = q!.Options;
            if (options is null || options.Count < UserQuestionFields.MinOptions || options.Count > UserQuestionFields.MaxOptions)
                return $"第 {n} 題的選項要有 {UserQuestionFields.MinOptions}～{UserQuestionFields.MaxOptions} 個。";

            var converted = new List<UserQuestionOption>();
            for (var j = 0; j < options.Count; j++)
            {
                var option = options[j];
                var label = option?.Label?.Trim() ?? "";
                if (label.Length == 0)
                    return $"第 {n} 題的第 {j + 1} 個選項文字不能是空的。";
                if (label.Length > UserQuestionFields.MaxLabelLength)
                    return $"第 {n} 題的第 {j + 1} 個選項文字太長（上限 {UserQuestionFields.MaxLabelLength} 字），請縮短。";
                var description = option!.Description?.Trim();
                if (description is { Length: > UserQuestionFields.MaxDescriptionLength })
                    return $"第 {n} 題的第 {j + 1} 個選項說明太長（上限 {UserQuestionFields.MaxDescriptionLength} 字），請縮短。";
                converted.Add(new UserQuestionOption(label, string.IsNullOrEmpty(description) ? null : description));
            }

            if (converted.Select(o => o.Label).Distinct(StringComparer.Ordinal).Count() != converted.Count)
                return $"第 {n} 題的選項不能重複。";

            var header = q.Header?.Trim();
            result.Add(new UserQuestion(text, string.IsNullOrEmpty(header) ? null : header, converted, q.MultiSelect));
        }

        proposal = new UserQuestionProposal(result);
        return null;
    }

    private static string Truncate(string text, int max) => text.Length > max ? text[..max] + "…" : text;
}
