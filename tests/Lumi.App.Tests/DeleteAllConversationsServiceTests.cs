using Lumi.App.Resources;
using Lumi.App.Services;
using Lumi.App.Tests.TestSupport;
using Lumi.App.ViewModels;
using Lumi.Core.Chat;

namespace Lumi.App.Tests;

/// <summary>#23「全部刪除對話」的服務：擋下條件、摘要的數字、刪除的範圍（小精靈只清空、保留對話與標題還原）、通知工作台、研究本視窗先關。</summary>
public sealed class DeleteAllConversationsServiceTests
{
    private sealed class FakeResetHost : IConversationResetHost
    {
        public bool IsResponding { get; set; }

        public int NotifiedCount { get; private set; }

        public Task AllConversationsDeletedAsync()
        {
            NotifiedCount++;
            return Task.CompletedTask;
        }
    }

    private sealed record Rig(
        DeleteAllConversationsService Service, InMemoryConversationStore Store, SpriteConversationService Sprite,
        FakeScheduledRunService Runs, FakeResetHost Host, FakeContextNoteWindowService Window);

    private static Rig CreateRig(bool responding = false)
    {
        var store = new InMemoryConversationStore();
        var sprite = new SpriteConversationService(store);
        var runs = new FakeScheduledRunService();
        var host = new FakeResetHost { IsResponding = responding };
        var window = new FakeContextNoteWindowService();
        var service = new DeleteAllConversationsService(store, HistoryTestSupport.Deletion(store), sprite, runs, () => host, window);
        return new Rig(service, store, sprite, runs, host, window);
    }

    private static async Task<Conversation> SeedAsync(InMemoryConversationStore store, string title, ConversationKind kind = ConversationKind.Chat, bool withMessage = true)
    {
        var conversation = await store.CreateAsync(title, kind);
        if (withMessage)
            await store.AppendMessageAsync(conversation.Id, new ChatMessage(ChatMessage.NewId(), ChatRole.User, [new TextBlock("內容")], DateTimeOffset.UtcNow));
        return conversation;
    }

    private static async Task<Conversation> SeedSpriteAsync(Rig rig)
    {
        var conversation = await rig.Sprite.GetOrCreateAsync(Strings.Sprite_ConversationTitle);
        await rig.Store.AppendMessageAsync(conversation.Id, new ChatMessage(ChatMessage.NewId(), ChatRole.User, [new TextBlock("嗨")], DateTimeOffset.UtcNow));
        await rig.Store.RenameAsync(conversation.Id, "改過的名字");
        return conversation;
    }

    [Fact]
    public void CheckBlock_IsNone_WhenIdle()
    {
        var rig = CreateRig();

        Assert.Equal(DeleteAllBlock.None, rig.Service.CheckBlock());
    }

    [Fact]
    public void CheckBlock_IsResponding_WhenHostIsResponding()
    {
        var rig = CreateRig(responding: true);

        Assert.Equal(DeleteAllBlock.Responding, rig.Service.CheckBlock());
    }

    [Fact]
    public void CheckBlock_IsScheduleRunning_WhenAScheduledRunIsActive()
    {
        var rig = CreateRig();
        rig.Runs.HasActiveRuns = true;

        Assert.Equal(DeleteAllBlock.ScheduleRunning, rig.Service.CheckBlock());
    }

    [Fact]
    public async Task Summarize_CountsChatsAndScheduledRuns_WithMessages_AndExcludesSpriteBranchesAndEmpty()
    {
        var rig = CreateRig();
        var chat = await SeedAsync(rig.Store, "一般對話");
        await SeedAsync(rig.Store, "排程執行", ConversationKind.ScheduledRun);
        await SeedAsync(rig.Store, "沒有訊息", withMessage: false);
        await SeedAsync(rig.Store, "支線", ConversationKind.Branch);
        rig.Store.NoteConversationIds.Add(chat.Id);
        await SeedSpriteAsync(rig);

        var summary = await rig.Service.SummarizeAsync();

        Assert.Equal(2, summary.ConversationCount);
        Assert.Equal(1, summary.ContextNoteCount);
        Assert.True(summary.SpriteHasMessages);
        Assert.False(summary.IsEmpty);
    }

    [Fact]
    public async Task Summarize_IsEmpty_WhenThereIsNothingToDelete()
    {
        var rig = CreateRig();
        await SeedAsync(rig.Store, "空白", withMessage: false);

        var summary = await rig.Service.SummarizeAsync();

        Assert.Equal(0, summary.ConversationCount);
        Assert.False(summary.SpriteHasMessages);
        Assert.True(summary.IsEmpty);
    }

    [Fact]
    public async Task DeleteAll_RemovesEverythingButSprite_AndClearsSpriteAndRestoresItsTitle()
    {
        var rig = CreateRig();
        await SeedAsync(rig.Store, "一般對話");
        await SeedAsync(rig.Store, "排程執行", ConversationKind.ScheduledRun);
        await SeedAsync(rig.Store, "支線", ConversationKind.Branch);
        var sprite = await SeedSpriteAsync(rig);

        var result = await rig.Service.DeleteAllAsync();

        Assert.Equal(0, result.Failed);
        var remaining = await rig.Store.ListInventoryAsync();
        var only = Assert.Single(remaining);
        Assert.Equal(sprite.Id, only.Id);
        Assert.False(only.HasMessages);
        var restored = await rig.Store.GetConversationAsync(sprite.Id);
        Assert.Equal(Strings.Sprite_ConversationTitle, restored!.Title);
    }

    [Fact]
    public async Task DeleteAll_NotifiesHostOnce()
    {
        var rig = CreateRig();
        await SeedAsync(rig.Store, "一般對話");

        await rig.Service.DeleteAllAsync();

        Assert.Equal(1, rig.Host.NotifiedCount);
    }

    [Fact]
    public async Task DeleteAll_CloseNoteWindowFirst()
    {
        var rig = CreateRig();
        await SeedAsync(rig.Store, "一般對話");
        rig.Window.IsOpen = true;

        await rig.Service.DeleteAllAsync();

        Assert.Equal(["Close"], rig.Window.Calls);
        Assert.False(rig.Window.IsOpen);
    }

    [Fact]
    public async Task DeleteAll_WhenResponding_ThrowsAndDeletesNothing()
    {
        var rig = CreateRig(responding: true);
        await SeedAsync(rig.Store, "一般對話");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.DeleteAllAsync());

        Assert.Single(await rig.Store.ListInventoryAsync());
        Assert.Equal(0, rig.Host.NotifiedCount);
        Assert.Empty(rig.Window.Calls);
    }

    [Fact]
    public async Task DeleteAll_WhenScheduleRunning_ThrowsAndDeletesNothing()
    {
        var rig = CreateRig();
        rig.Runs.HasActiveRuns = true;
        await SeedAsync(rig.Store, "一般對話");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.DeleteAllAsync());

        Assert.Single(await rig.Store.ListInventoryAsync());
    }
}
