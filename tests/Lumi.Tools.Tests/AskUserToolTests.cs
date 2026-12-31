using System.Text.Json;
using Lumi.Core.Chat;
using Lumi.Core.Tools;

namespace Lumi.Tools.Tests;

/// <summary>FT-09：<c>ask_user</c> 的參數驗證（D10）、排程拒絕（D7）、執行結果格式與描述符。</summary>
public sealed class AskUserToolTests
{
    private static readonly AskUserTool Tool = new();

    private static ToolContext Context(bool unattended = false) =>
        new("c1", ChatMode.Workbench, TimeProvider.System, EmptyFileScope.Instance, Unattended: unattended);

    private static string Q(string question, string options, bool multi = false) =>
        $$"""{"question":"{{question}}","options":{{options}},"multi_select":{{(multi ? "true" : "false")}}}""";

    private const string TwoOptions = """[{"label":"快速版"},{"label":"完整版","description":"含測試"}]""";

    private static string Questions(params string[] questions) => $$"""{"questions":[{{string.Join(",", questions)}}]}""";

    // ---- Preview（驗證與確認內容） ----

    [Fact]
    public void Preview_Valid_ReturnsProposal()
    {
        var json = Questions(Q("要哪個版本？", TwoOptions), Q("用哪種語言？", """[{"label":"繁中"},{"label":"英文"}]""", multi: true));

        var preview = Tool.Preview(json, Context());

        Assert.Null(preview.Rejection);
        Assert.Equal("要哪個版本？", preview.Target);
        var proposal = Assert.IsType<UserQuestionProposal>(preview.Question);
        Assert.Equal(2, proposal.Questions.Count);
        Assert.Equal("要哪個版本？", proposal.Questions[0].Question);
        Assert.Equal(["快速版", "完整版"], proposal.Questions[0].Options.Select(o => o.Label));
        Assert.Equal("含測試", proposal.Questions[0].Options[1].Description);
        Assert.Null(proposal.Questions[0].Options[0].Description);
        Assert.True(proposal.Questions[1].MultiSelect);
    }

    [Fact]
    public void Preview_InvalidJson_Rejects_WithoutQuestionCard()
    {
        var preview = Tool.Preview("""{"questions":"不是陣列"}""", Context());

        Assert.StartsWith("參數格式不正確", preview.Rejection);
        Assert.Null(preview.Question);
    }

    [Fact]
    public void Preview_InvalidJson_Unattended_SaysUserAbsent()
    {
        var preview = Tool.Preview("""{"questions":"不是陣列"}""", Context(unattended: true));

        Assert.Equal("使用者現在不在（排程執行），沒辦法回答問題。請依目前的資訊自己判斷，並在結果裡寫出你的假設。", preview.Rejection);
    }

    [Fact]
    public void Preview_Unattended_Rejects()
    {
        var preview = Tool.Preview(Questions(Q("要哪個版本？", TwoOptions)), Context(unattended: true));

        Assert.Equal("使用者現在不在（排程執行），沒辦法回答問題。請依目前的資訊自己判斷，並在結果裡寫出你的假設。", preview.Rejection);
        Assert.Null(preview.Question);
    }

    [Fact]
    public void Preview_TooManyQuestions_Rejects()
    {
        var one = Q("問題", TwoOptions);
        var json = Questions(one, one, one, one, one);

        var preview = Tool.Preview(json, Context());

        Assert.NotNull(preview.Rejection);
        Assert.Contains("1～4 題", preview.Rejection);
        Assert.Null(preview.Question);
    }

    [Fact]
    public void Preview_TooFewOptions_Rejects()
    {
        var preview = Tool.Preview(Questions(Q("要哪個版本？", """[{"label":"只有一個"}]""")), Context());

        Assert.Equal("第 1 題的選項要有 2～4 個。", preview.Rejection);
    }

    [Fact]
    public void Preview_TooLongLabel_Rejects()
    {
        var longLabel = new string('字', UserQuestionFields.MaxLabelLength + 1);
        var preview = Tool.Preview(Questions(Q("要哪個版本？", $$"""[{"label":"{{longLabel}}"},{"label":"短"}]""")), Context());

        Assert.NotNull(preview.Rejection);
        Assert.Contains("第 1 題", preview.Rejection);
        Assert.Contains("選項文字太長", preview.Rejection);
    }

    [Fact]
    public void Preview_DuplicateOptions_Rejects()
    {
        var preview = Tool.Preview(Questions(Q("要哪個版本？", """[{"label":"快速版"},{"label":" 快速版 "}]""")), Context());

        Assert.Equal("第 1 題的選項不能重複。", preview.Rejection);
    }

    // ---- Execute（回答整理成結果） ----

    [Fact]
    public async Task Execute_NoAnswers_ReturnsError()
    {
        var result = await Tool.ExecuteAsync(Questions(Q("要哪個版本？", TwoOptions)), Context(), default);

        Assert.True(result.IsError);
        Assert.Equal("沒有收到使用者的回答。", result.Content);
        Assert.Equal("沒有回答", result.Summary);
    }

    [Fact]
    public async Task Execute_SingleChoice_FormatsResult()
    {
        var json = Questions(Q("要哪個版本？", TwoOptions));
        var answered = Answered(json, """[{"question_index":0,"selected":["完整版"],"other_text":null}]""");

        var result = await Tool.ExecuteAsync(answered, Context(), default);

        Assert.False(result.IsError);
        Assert.Equal("問題：要哪個版本？\n回答：完整版", result.Content);
        Assert.Equal("你選了：完整版", result.Summary);
    }

    [Fact]
    public async Task Execute_MultiChoice_JoinsWithComma()
    {
        var json = Questions(Q("用哪種語言？", """[{"label":"繁中"},{"label":"英文"},{"label":"日文"}]""", multi: true));
        var answered = Answered(json, """[{"question_index":0,"selected":["繁中","日文"],"other_text":null}]""");

        var result = await Tool.ExecuteAsync(answered, Context(), default);

        Assert.Equal("問題：用哪種語言？\n回答：繁中、日文", result.Content);
    }

    [Fact]
    public async Task Execute_OtherText_IsIncluded()
    {
        var json = Questions(Q("要哪個版本？", TwoOptions));

        var withSelection = await Tool.ExecuteAsync(
            Answered(json, """[{"question_index":0,"selected":["快速版"],"other_text":"要有圖表"}]"""), Context(), default);
        var onlyOther = await Tool.ExecuteAsync(
            Answered(json, """[{"question_index":0,"selected":[],"other_text":"我想要別的"}]"""), Context(), default);

        Assert.Equal("問題：要哪個版本？\n回答：快速版（使用者自己輸入：要有圖表）", withSelection.Content);
        Assert.Equal("問題：要哪個版本？\n回答：我想要別的", onlyOther.Content);
        Assert.Equal("你選了：我想要別的", onlyOther.Summary);
    }

    [Fact]
    public async Task Execute_IgnoresUnknownOptionsAndIndexes()
    {
        var json = Questions(Q("要哪個版本？", TwoOptions));
        var answered = Answered(json,
            """[{"question_index":0,"selected":["不存在","完整版"],"other_text":null},{"question_index":9,"selected":["快速版"],"other_text":null}]""");

        var result = await Tool.ExecuteAsync(answered, Context(), default);

        Assert.False(result.IsError);
        Assert.Equal("問題：要哪個版本？\n回答：完整版", result.Content);
    }

    [Fact]
    public async Task Execute_MultipleQuestions_SummarizesCount()
    {
        var json = Questions(Q("要哪個版本？", TwoOptions), Q("用哪種語言？", """[{"label":"繁中"},{"label":"英文"}]"""));
        var answered = Answered(json,
            """[{"question_index":0,"selected":["快速版"],"other_text":null},{"question_index":1,"selected":[],"other_text":null}]""");

        var result = await Tool.ExecuteAsync(answered, Context(), default);

        Assert.Equal("問題：要哪個版本？\n回答：快速版\n\n問題：用哪種語言？\n回答：（沒有回答）", result.Content);
        Assert.Equal("你回答了 2 題", result.Summary);
    }

    // ---- 描述符 ----

    [Fact]
    public void Descriptor_IsWorkbenchOnly_AlwaysAsk_NoAlwaysAllow()
    {
        var d = Tool.Descriptor;

        Assert.Equal("ask_user", AskUserTool.AskUserToolName);
        Assert.Equal(AskUserTool.AskUserToolName, d.Name);
        Assert.Equal(ToolPermission.ReadOnly, d.Permission);
        Assert.Equal(ToolModes.Workbench, d.Modes);
        Assert.Equal(ToolGroups.General, d.Group);
        Assert.True(d.AlwaysAsk);
        Assert.False(d.CanAlwaysAllow);
        Assert.True(d.CanDisable);
    }

    /// <summary>把 <paramref name="answersJson"/> 放進參數物件的 <c>answers</c> 欄位，模擬確認卡寫回的修改後參數。</summary>
    private static string Answered(string questionsJson, string answersJson)
    {
        using var doc = JsonDocument.Parse(questionsJson);
        var root = doc.RootElement.Clone();
        return $$"""{"questions":{{root.GetProperty("questions").GetRawText()}},"answers":{{answersJson}}}""";
    }
}
