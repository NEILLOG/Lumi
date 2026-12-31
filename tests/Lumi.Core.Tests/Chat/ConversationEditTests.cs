using Lumi.Core.Branches;
using Lumi.Core.Chat;
using Lumi.Core.Tests.TestSupport;
using Lumi.Core.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lumi.Core.Tests.Chat;

/// <summary>FT-04 編輯後重送（fx-batch5 D1～D4）：截斷之後照一般送出的流程送出；標題不變；失敗時不刪任何東西。</summary>
public class ConversationEditTests
{
    private static readonly FakeModelCatalog Catalog = new();

    /// <summary>送出的摘要假實作：不呼叫模型，固定回一段文字。</summary>
    private sealed class FakeSummarizer : IBranchSummarizer
    {
        public Task<BranchSummaryDraft> SummarizeAsync(BranchSummaryRequest request, CancellationToken ct = default) =>
            Task.FromResult(new BranchSummaryDraft("摘要", null));
    }

    /// <summary>記下標題模型被叫過的次數。</summary>
    private sealed class RecordingTitler : IConversationTitler
    {
        public event EventHandler<ConversationTitleGenerated>? TitleGenerated { add { } remove { } }

        public List<string> Calls { get; } = [];

        /// <summary>第一次被呼叫時完成（ConversationService 在背景 Task.Run 呼叫標題產生器，測試要等它）。</summary>
        public TaskCompletionSource FirstCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task GenerateAsync(string conversationId, string userText, string fallbackTitle, ChatMode mode, CancellationToken ct = default)
        {
            lock (Calls)
                Calls.Add(userText);
            FirstCall.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private static ConversationService Service(
        IChatProvider provider, InMemoryConversationStore store, FakeModelCatalog? catalog = null,
        InMemoryBranchStore? branches = null, IConversationTitler? titler = null) =>
        new(provider, store, catalog ?? Catalog, new ToolRegistry([]), new DenyAllToolApprovalService(), new ToolPermissionMemory(),
            new ToolLoopOptions(), TimeProvider.System, NullLogger<ConversationService>.Instance,
            branches: branches, titler: titler);

    private static async Task<List<ChatEvent>> Collect(IAsyncEnumerable<ChatEvent> events)
    {
        var list = new List<ChatEvent>();
        await foreach (var e in events)
            list.Add(e);
        return list;
    }

    private static string Text(ChatMessage message) => string.Concat(message.Content.OfType<TextBlock>().Select(t => t.Text));

    private static ChatMessage User(string text) =>
        new(ChatMessage.NewId(), ChatRole.User, [new TextBlock(text)], DateTimeOffset.UtcNow);

    private static ChatMessage AssistantText(string text) =>
        new(ChatMessage.NewId(), ChatRole.Assistant, [new TextBlock(text)], DateTimeOffset.UtcNow);

    /// <summary>送出三輪（第 1、2、3 輪的回答分別是 a1、a2、a3）。</summary>
    private static async Task<(InMemoryConversationStore Store, string Id)> ThreeRoundsAsync(ConversationService service, InMemoryConversationStore store, string first = "問一")
    {
        var conversation = await store.CreateAsync("新對話");
        await Collect(service.SendAsync(conversation.Id, first));
        await Collect(service.SendAsync(conversation.Id, "問二"));
        await Collect(service.SendAsync(conversation.Id, "問三"));
        return (store, conversation.Id);
    }

    private static SequenceChatProvider Rounds(params string[] answers) =>
        new(answers.Select(SequenceChatProvider.Answer).ToArray());

    [Fact]
    public async Task Edit_ReplacesMessageAndFollowing_WithNewTurn()
    {
        var store = new InMemoryConversationStore();
        var provider = Rounds("a1", "a2", "a3", "新回答");
        var service = Service(provider, store);
        var (_, id) = await ThreeRoundsAsync(service, store);

        var events = await Collect(service.EditAndResendAsync(id, 1, "改過的問二"));

        Assert.IsType<Completed>(events[^1]);
        var messages = await store.GetMessagesAsync(id);
        Assert.Equal(4, messages.Count);
        Assert.Equal("問一", Text(messages[0]));
        Assert.Equal("a1", Text(messages[1]));
        Assert.Equal("改過的問二", Text(messages[2]));
        Assert.Equal("新回答", Text(messages[3]));
        // 送給模型的歷史是截斷後的第一輪加上新的使用者訊息
        var request = provider.Requests[^1];
        Assert.Equal(3, request.Messages.Count);
    }

    [Fact]
    public async Task Edit_FirstMessage_KeepsTitle()
    {
        var store = new InMemoryConversationStore();
        var titler = new RecordingTitler();
        var service = Service(Rounds("a1", "新回答"), store, titler: titler);
        var conversation = await store.CreateAsync("新對話");
        await Collect(service.SendAsync(conversation.Id, "第一個問題"));
        await titler.FirstCall.Task.WaitAsync(TimeSpan.FromSeconds(5));   // 標題產生器在背景執行
        Assert.Equal("第一個問題", store.Get(conversation.Id).Title);
        Assert.Single(titler.Calls);

        await Collect(service.EditAndResendAsync(conversation.Id, 0, "完全不同的問題"));

        Assert.Equal("第一個問題", store.Get(conversation.Id).Title);
        Assert.Single(titler.Calls);   // 編輯重送不請標題模型
        var messages = await store.GetMessagesAsync(conversation.Id);
        Assert.Equal("完全不同的問題", Text(messages[0]));
    }

    [Fact]
    public async Task Edit_IndexOutOfRange_Throws()
    {
        var store = new InMemoryConversationStore();
        var service = Service(Rounds("a1", "a2", "a3"), store);
        var (_, id) = await ThreeRoundsAsync(service, store);
        var before = await store.GetMessagesAsync(id);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Collect(service.EditAndResendAsync(id, 3, "x")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Collect(service.EditAndResendAsync(id, -1, "x")));

        Assert.Equal(before.Select(m => m.Id), (await store.GetMessagesAsync(id)).Select(m => m.Id));
    }

    [Fact]
    public async Task Edit_NoModel_FailsWithoutDeleting()
    {
        var store = new InMemoryConversationStore();
        var conversation = await store.CreateAsync("新對話");
        await store.AppendMessageAsync(conversation.Id, User("問"));
        await store.AppendMessageAsync(conversation.Id, AssistantText("舊答案"));
        var provider = new ScriptedChatProvider();
        var service = Service(provider, store, new FakeModelCatalog(withModel: false));

        var events = await Collect(service.EditAndResendAsync(conversation.Id, 0, "改"));

        Assert.Equal(ChatFailureKind.ModelNotConfigured, Assert.IsType<Failed>(Assert.Single(events)).Failure.Kind);
        Assert.Equal(2, (await store.GetMessagesAsync(conversation.Id)).Count);
        Assert.Empty(provider.Requests);
    }

    [Fact]
    public async Task Edit_WithActiveChildBranch_Throws()
    {
        var store = new InMemoryConversationStore();
        var branches = new InMemoryBranchStore();
        var service = Service(Rounds("a1"), store, branches: branches);
        var conversation = await store.CreateAsync("主線");
        await Collect(service.SendAsync(conversation.Id, "嗨"));
        var forkId = (await store.GetMessagesAsync(conversation.Id)).Last(m => m.Role == ChatRole.Assistant).Id;
        var branchService = new BranchService(store, branches, new InMemoryConversationContextStore(), new FakeSummarizer(),
            new SpriteConversationService(store), TimeProvider.System, NullLogger<BranchService>.Instance);
        await branchService.StartAsync(conversation.Id, forkId, null);

        var edit = await Assert.ThrowsAsync<InvalidOperationException>(() => Collect(service.EditAndResendAsync(conversation.Id, 0, "改")));

        Assert.Equal(BranchMessages.ActiveChildMessage, edit.Message);
        Assert.Equal(2, (await store.GetMessagesAsync(conversation.Id)).Count);
    }

    [Fact]
    public async Task Send_StillRetitlesFirstMessage()
    {
        var store = new InMemoryConversationStore();
        var titler = new RecordingTitler();
        var service = Service(Rounds("a1"), store, titler: titler);
        var conversation = await store.CreateAsync("新對話");

        await Collect(service.SendAsync(conversation.Id, "第一個問題"));
        await titler.FirstCall.Task.WaitAsync(TimeSpan.FromSeconds(5));   // 標題產生器在背景執行

        Assert.Equal("第一個問題", store.Get(conversation.Id).Title);
        Assert.Equal(["第一個問題"], titler.Calls);
    }
}
