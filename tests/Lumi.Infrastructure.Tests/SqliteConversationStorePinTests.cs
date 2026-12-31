using Lumi.Core.Chat;
using Lumi.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Lumi.Infrastructure.Tests;

/// <summary>FT-10：釘選對話（<c>conversations.pinned_at</c>）。釘選不改更新時間；只有一般對話、有訊息的才列在已釘選。</summary>
public sealed class SqliteConversationStorePinTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lumi-pin-tests-" + Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_directory, "nested", "lumi.db");

    private SqliteConversationStore NewStore() =>
        new(Options.Create(new PersistenceOptions { DatabasePath = DatabasePath }));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private static ChatMessage Message(string text) =>
        new(ChatMessage.NewId(), ChatRole.User, [new TextBlock(text)], DateTimeOffset.UtcNow);

    /// <summary>建一則有訊息的一般對話（列表、搜尋與已釘選都只看有訊息的對話）。</summary>
    private static async Task<Conversation> WithText(SqliteConversationStore store, string title, string text)
    {
        var conversation = await store.CreateAsync(title);
        await store.AppendMessageAsync(conversation.Id, Message(text));
        return conversation;
    }

    /// <summary>直接讀出 updated_at 的原始文字（不經過程式的解析，確認釘選前後完全相同）。</summary>
    private string RawUpdatedAt(string conversationId)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT updated_at FROM conversations WHERE id = $id;";
        command.Parameters.AddWithValue("$id", conversationId);
        return (string)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task SetPinned_ThenListPinned_ReturnsIt()
    {
        var store = NewStore();
        var conversation = await WithText(store, "釘選的", "第一則");

        Assert.True(await store.SetPinnedAsync(conversation.Id, true));

        var pinned = await store.ListPinnedAsync();
        var item = Assert.Single(pinned);
        Assert.Equal(conversation.Id, item.Id);
        Assert.NotNull(item.PinnedAt);
    }

    [Fact]
    public async Task ListPinned_OrdersByPinnedTimeNewestFirst()
    {
        var store = NewStore();
        var first = await WithText(store, "先釘", "一");
        var second = await WithText(store, "後釘", "二");
        var third = await WithText(store, "最後釘", "三");

        await store.SetPinnedAsync(first.Id, true);
        await Task.Delay(5);   // 讓釘選時間有先後（時間精度到 100 奈秒，這裡保險起見多等一下）
        await store.SetPinnedAsync(second.Id, true);
        await Task.Delay(5);
        await store.SetPinnedAsync(third.Id, true);

        var pinned = await store.ListPinnedAsync();
        Assert.Equal(new[] { third.Id, second.Id, first.Id }, pinned.Select(c => c.Id));
    }

    [Fact]
    public async Task Unpin_RemovesFromPinnedList()
    {
        var store = NewStore();
        var conversation = await WithText(store, "會取消", "第一則");
        await store.SetPinnedAsync(conversation.Id, true);

        Assert.True(await store.SetPinnedAsync(conversation.Id, false));

        Assert.Empty(await store.ListPinnedAsync());
        var listed = await store.ListAsync(10);
        Assert.Null(listed.Single(c => c.Id == conversation.Id).PinnedAt);
    }

    [Fact]
    public async Task SetPinned_DoesNotChangeUpdatedAt()
    {
        var store = NewStore();
        var conversation = await WithText(store, "不改時間", "第一則");
        var before = RawUpdatedAt(conversation.Id);

        await store.SetPinnedAsync(conversation.Id, true);
        Assert.Equal(before, RawUpdatedAt(conversation.Id));

        await store.SetPinnedAsync(conversation.Id, false);
        Assert.Equal(before, RawUpdatedAt(conversation.Id));
    }

    [Fact]
    public async Task SetPinned_ReturnsFalse_ForMissingOrNonChatConversation()
    {
        var store = NewStore();
        var scheduled = await store.CreateAsync("排程", ConversationKind.ScheduledRun);
        await store.AppendMessageAsync(scheduled.Id, Message("排程的紀錄"));

        Assert.False(await store.SetPinnedAsync("不存在的對話", true));
        Assert.False(await store.SetPinnedAsync(scheduled.Id, true));

        Assert.Empty(await store.ListPinnedAsync());
    }

    [Fact]
    public async Task ListPinned_SkipsConversationsWithoutMessages()
    {
        var store = NewStore();
        var empty = await store.CreateAsync("沒有訊息");
        var withMessages = await WithText(store, "有訊息", "第一則");
        await store.SetPinnedAsync(empty.Id, true);
        await store.SetPinnedAsync(withMessages.Id, true);

        var pinned = await store.ListPinnedAsync();

        Assert.Equal(new[] { withMessages.Id }, pinned.Select(c => c.Id));
    }

    [Fact]
    public async Task ListAsync_AndSearchAsync_FillPinnedAt()
    {
        var store = NewStore();
        var pinned = await WithText(store, "釘選的搜尋對象", "關於釘選的內容");
        var plain = await WithText(store, "沒釘選的搜尋對象", "也有釘選字樣");
        await store.SetPinnedAsync(pinned.Id, true);

        var list = await store.ListAsync(10);
        Assert.NotNull(list.Single(c => c.Id == pinned.Id).PinnedAt);
        Assert.Null(list.Single(c => c.Id == plain.Id).PinnedAt);

        var hits = await store.SearchAsync("釘選", 10);
        Assert.NotNull(hits.Single(h => h.Conversation.Id == pinned.Id).Conversation.PinnedAt);
        Assert.Null(hits.Single(h => h.Conversation.Id == plain.Id).Conversation.PinnedAt);
    }
}
