using System.Text.Json.Nodes;
using Lumi.Core.Prompts;
using Lumi.Core.Chat;
using Lumi.Core.Tests.TestSupport;
using Lumi.Core.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lumi.Core.Tests.Chat;

/// <summary>
/// FT-09：問題卡的權限段落（fx-batch5 D7、D8）。<c>ask_user</c> 本身在 Lumi.Tools，Core 測試用這裡的假工具：
/// Preview 回帶 <see cref="UserQuestionProposal"/> 的 <see cref="ToolPreview"/>，執行時記下收到的參數與 <see cref="ToolContext"/>。
/// </summary>
public class ConversationQuestionTests
{
    private static readonly UserQuestionProposal Proposal = new(
    [
        new UserQuestion("要哪個版本？", null, [new UserQuestionOption("快速版", null), new UserQuestionOption("完整版", null)], false),
    ]);

    private const string ModelArgs = """{"questions":[{"question":"要哪個版本？","options":[{"label":"快速版"},{"label":"完整版"}]}],"answers":[{"question_index":0,"selected":["快速版"],"other_text":null}]}""";

    private const string AmendedArgs = """{"questions":[{"question":"要哪個版本？","options":[{"label":"快速版"},{"label":"完整版"}]}],"answers":[{"question_index":0,"selected":["完整版"],"other_text":"要有圖表"}]}""";

    private const string SkippedMessage = "使用者略過了這些問題，沒有回答。請依目前的資訊自己判斷，或在回答裡直接問。";

    private static async Task<List<ChatEvent>> Collect(IAsyncEnumerable<ChatEvent> events)
    {
        var list = new List<ChatEvent>();
        await foreach (var e in events)
            list.Add(e);
        return list;
    }

    private static ToolUseBlock Use(string id, string json) => new(id, QuestionProbeTool.ToolName, json);

    private static ConversationService Service(IChatProvider provider, ITool tool, IToolApprovalService approvals,
        out InMemoryConversationStore store)
    {
        store = new InMemoryConversationStore();
        var catalog = new FakeModelCatalog();
        return new ConversationService(provider, store, catalog, new ToolRegistry([tool]), approvals,
            new ToolPermissionMemory(), new ToolLoopOptions(), TimeProvider.System, NullLogger<ConversationService>.Instance);
    }

    private static async Task<ToolUseBlock> StoredToolUse(InMemoryConversationStore store, string conversationId) =>
        (await store.GetMessagesAsync(conversationId)).SelectMany(m => m.Content).OfType<ToolUseBlock>().Single();

    [Fact]
    public async Task ModelFilledAnswers_AreRemoved_WhenNotAmended()
    {
        var tool = new QuestionProbeTool();
        var inner = new AnsweringApprovalService(new ApprovalAnswer(ApprovalDecision.AllowOnce));
        var provider = new SequenceChatProvider(SequenceChatProvider.ToolCalls(Use("t1", ModelArgs)), SequenceChatProvider.Answer("好"));
        var service = Service(provider, tool, inner, out var store);
        var conversation = await store.CreateAsync("測試");

        await Collect(service.SendAsync(conversation.Id, "嗨"));

        var ran = Assert.Single(tool.Calls);
        Assert.False(JsonNode.Parse(ran.Json)!.AsObject().ContainsKey(UserQuestionFields.Answers));   // 模型自己填的回答不可信
        Assert.Equal(ModelArgs, (await StoredToolUse(store, conversation.Id)).InputJson);
    }

    [Fact]
    public async Task AmendedAnswers_ReachTool()
    {
        var tool = new QuestionProbeTool();
        var inner = new AnsweringApprovalService(new ApprovalAnswer(ApprovalDecision.AllowOnce, AmendedArgs));
        var provider = new SequenceChatProvider(SequenceChatProvider.ToolCalls(Use("t1", ModelArgs)), SequenceChatProvider.Answer("好"));
        var service = Service(provider, tool, inner, out var store);
        var conversation = await store.CreateAsync("測試");

        var events = await Collect(service.SendAsync(conversation.Id, "嗨"));

        var ran = Assert.Single(tool.Calls);
        Assert.Equal(AmendedArgs, ran.Json);
        Assert.Equal(ToolApproval.AllowedOnce, Assert.Single(events.OfType<ToolCallCompleted>()).Result.Approval);
    }

    [Fact]
    public async Task Skip_ReturnsSkippedMessage()
    {
        var tool = new QuestionProbeTool();
        var inner = new AnsweringApprovalService(new ApprovalAnswer(ApprovalDecision.Deny));
        var provider = new SequenceChatProvider(SequenceChatProvider.ToolCalls(Use("t1", ModelArgs)), SequenceChatProvider.Answer("好"));
        var service = Service(provider, tool, inner, out var store);
        var conversation = await store.CreateAsync("測試");

        var events = await Collect(service.SendAsync(conversation.Id, "嗨"));

        Assert.Empty(tool.Calls);
        var done = Assert.Single(events.OfType<ToolCallCompleted>()).Result;
        Assert.True(done.IsError);
        Assert.Equal(SkippedMessage, done.Content);
        Assert.Equal("已略過", done.Summary);
        Assert.Equal(ToolApproval.Denied, done.Approval);
    }

    [Fact]
    public async Task ScheduledRun_SetsUnattended()
    {
        var tool = new QuestionProbeTool();
        var inner = new AnsweringApprovalService(new ApprovalAnswer(ApprovalDecision.AllowOnce));
        var provider = new SequenceChatProvider(SequenceChatProvider.ToolCalls(Use("t1", ModelArgs)), SequenceChatProvider.Answer("好"));
        var service = Service(provider, tool, inner, out var store);
        var conversation = await store.CreateAsync("排程");
        var now = DateTimeOffset.UtcNow;
        var options = new ConversationRunOptions(new ScheduledRunInfo("晨間整理", now, now));

        await Collect(service.SendAsync(conversation.Id, "執行", options: options));

        var ran = Assert.Single(tool.Calls);
        Assert.True(ran.Context.Unattended);
    }

    [Fact]
    public async Task StoredToolUse_KeepsOriginalArguments()
    {
        var tool = new QuestionProbeTool();
        var inner = new AnsweringApprovalService(new ApprovalAnswer(ApprovalDecision.AllowOnce, AmendedArgs));
        var provider = new SequenceChatProvider(SequenceChatProvider.ToolCalls(Use("t1", ModelArgs)), SequenceChatProvider.Answer("好"));
        var service = Service(provider, tool, inner, out var store);
        var conversation = await store.CreateAsync("測試");

        await Collect(service.SendAsync(conversation.Id, "嗨"));

        Assert.Equal(ModelArgs, (await StoredToolUse(store, conversation.Id)).InputJson);   // 存檔的 tool_use 仍是模型原本的參數
    }

    /// <summary>回傳固定問題卡的假 <c>ask_user</c>：記下收到的參數與 <see cref="ToolContext"/>。</summary>
    private sealed class QuestionProbeTool : ITool
    {
        public const string ToolName = "ask_user";

        public ToolDescriptor Descriptor { get; } = new(
            ToolName, "問你問題", "測試用。", ToolPermission.ReadOnly, ToolModes.Workbench, TimeSpan.FromSeconds(5),
            AlwaysAsk: true, CanAlwaysAllow: false);

        public JsonNode InputSchema { get; } = new JsonObject { ["type"] = "object" };

        public List<(string Json, ToolContext Context)> Calls { get; } = [];

        // 這裡不做排程拒絕（那是 ask_user 自己的 Describe）：只測對話迴圈有沒有把 Unattended 傳進 ToolContext
        public ToolPreview Preview(string argumentsJson, ToolContext context) => new("要哪個版本？", null, Question: Proposal);

        public Task<ToolResult> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken ct)
        {
            Calls.Add((argumentsJson, context));
            return Task.FromResult(ToolResult.Ok("完成"));
        }
    }
}
