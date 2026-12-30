using System.Text.Json.Nodes;
using Lumi.App.Resources;
using Lumi.App.Tests.TestSupport;
using Lumi.App.ViewModels;
using Lumi.Core.Chat;
using Lumi.Core.Tools;

namespace Lumi.App.Tests;

/// <summary>FT-09：問題卡（<c>ask_user</c>）的確認區。單選／複選規則、送出與略過、直接打字略過（<see cref="ToolCardViewModel.MarkSkipped"/>）。</summary>
public class ToolCardQuestionTests
{
    private const string Args = """{"questions":[{"question":"選哪個？"},{"question":"多選？"}]}""";

    private sealed class Responder : IToolApprovalResponder
    {
        public List<(string CallId, ApprovalAnswer Answer)> Answers { get; } = [];

        public void Resolve(string callId, ApprovalDecision decision) => Answers.Add((callId, new ApprovalAnswer(decision)));

        public void Resolve(string callId, ApprovalAnswer answer) => Answers.Add((callId, answer));
    }

    /// <summary>題一：單選（A、B 兩個選項，B 有說明）；題二：複選（C、D）。</summary>
    private static UserQuestionProposal Proposal() => new(
    [
        new UserQuestion("選哪個？", "標籤", [new UserQuestionOption("A", null), new UserQuestionOption("B", "說明")], false),
        new UserQuestion("多選？", null, [new UserQuestionOption("C", null), new UserQuestionOption("D", null)], true),
    ]);

    private static ToolApprovalRequest CreateRequest() =>
        new("c1", "ask_user", "問使用者", ToolPermission.ReadOnly,
            new ToolPreview(null, null, Question: Proposal()), Args);

    private static ToolCardViewModel CreateCard(Responder responder) =>
        new("c1", "ask_user", "問使用者", ToolPermission.ReadOnly, null, Args,
            responder, new FakeClipboardService(), new FakeTimeProvider());

    [Fact]
    public void QuestionRequest_ShowsQuestionConfirm_NotGeneric()
    {
        var card = CreateCard(new Responder());
        card.SetAwaiting(CreateRequest());

        Assert.True(card.ShowQuestionConfirm);
        Assert.False(card.ShowGenericConfirm);
        Assert.False(card.ShowCommandConfirm);
        Assert.False(card.ShowSkillConfirm);
        Assert.False(card.ShowScheduleConfirm);
        Assert.Equal(2, card.Questions.Count);
        Assert.Equal("選哪個？", card.Questions[0].Question);
        Assert.True(card.Questions[1].MultiSelect);
    }

    [Fact]
    public void SingleChoice_SelectingOne_ClearsOthers()
    {
        var card = CreateCard(new Responder());
        card.SetAwaiting(CreateRequest());
        var single = card.Questions[0];
        var a = single.Options[0];
        var b = single.Options[1];

        a.IsSelected = true;
        Assert.True(a.IsSelected);

        b.IsSelected = true;
        Assert.False(a.IsSelected);
        Assert.True(b.IsSelected);

        single.OtherSelected = true;
        Assert.False(b.IsSelected);
        Assert.True(single.OtherSelected);

        a.IsSelected = true;
        Assert.False(single.OtherSelected);
        Assert.False(b.IsSelected);
    }

    [Fact]
    public void Other_RequiresText_ToCountAsAnswered()
    {
        var card = CreateCard(new Responder());
        card.SetAwaiting(CreateRequest());
        var single = card.Questions[0];

        single.OtherSelected = true;
        Assert.False(single.IsAnswered);   // 選了「其他」但沒有文字

        single.OtherText = "   ";
        Assert.False(single.IsAnswered);   // 只有空白也不算

        single.OtherText = "自己寫的答案";
        Assert.True(single.IsAnswered);
        Assert.Equal("自己寫的答案", single.ToAnswer().OtherText);
    }

    [Fact]
    public void Submit_Disabled_UntilAllAnswered()
    {
        var card = CreateCard(new Responder());
        card.SetAwaiting(CreateRequest());

        Assert.False(card.CanSubmitAnswers);
        Assert.False(card.SubmitAnswersCommand.CanExecute(null));

        card.Questions[0].Options[0].IsSelected = true;
        Assert.False(card.CanSubmitAnswers);   // 第二題還沒答

        card.Questions[1].Options[1].IsSelected = true;
        Assert.True(card.CanSubmitAnswers);
        Assert.True(card.SubmitAnswersCommand.CanExecute(null));
    }

    [Fact]
    public void Submit_ResolvesWithAmendedAnswers()
    {
        var responder = new Responder();
        var card = CreateCard(responder);
        card.SetAwaiting(CreateRequest());
        card.Questions[0].Options[1].IsSelected = true;   // B
        card.Questions[1].Options[0].IsSelected = true;   // C
        card.Questions[1].Options[1].IsSelected = true;   // D（複選）

        card.SubmitAnswersCommand.Execute(null);

        var (callId, answer) = Assert.Single(responder.Answers);
        Assert.Equal("c1", callId);
        Assert.Equal(ApprovalDecision.AllowOnce, answer.Decision);
        Assert.NotNull(answer.AmendedArgumentsJson);

        var root = JsonNode.Parse(answer.AmendedArgumentsJson!)!.AsObject();
        Assert.Equal("選哪個？", root["questions"]![0]!["question"]!.GetValue<string>());   // 原本的題目保留
        var answers = root[UserQuestionFields.Answers]!.AsArray();
        Assert.Equal(2, answers.Count);
        Assert.Equal(0, answers[0]!["question_index"]!.GetValue<int>());
        Assert.Equal("B", answers[0]!["selected"]!.AsArray()[0]!.GetValue<string>());
        Assert.Equal(new[] { "C", "D" }, answers[1]!["selected"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Null(answers[0]!["other_text"]?.GetValue<string?>());   // JSON null 在 JsonNode 裡是 null

        Assert.False(card.IsAwaiting);
    }

    [Fact]
    public void Skip_ResolvesDeny()
    {
        var responder = new Responder();
        var card = CreateCard(responder);
        card.SetAwaiting(CreateRequest());

        card.DenyCommand.Execute(null);

        var (callId, answer) = Assert.Single(responder.Answers);
        Assert.Equal("c1", callId);
        Assert.Equal(ApprovalDecision.Deny, answer.Decision);
        Assert.True(card.IsDenied);
        Assert.False(card.ShowQuestionConfirm);
    }

    [Fact]
    public void MarkSkipped_DoesNotCallResponder_AndShowsSkipped()
    {
        var responder = new Responder();
        var card = CreateCard(responder);
        card.SetAwaiting(CreateRequest());

        card.MarkSkipped();

        Assert.Empty(responder.Answers);
        Assert.True(card.IsDenied);
        Assert.False(card.ShowQuestionConfirm);
        Assert.Equal(Strings.Question_Skipped, card.Summary);
    }
}
