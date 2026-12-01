using Lumi.Core.Chat;
using Lumi.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Lumi.Infrastructure.Tests;

/// <summary>#23「全部刪除對話」用的 <c>ListInventoryAsync</c>：所有種類、含沒有訊息的對話，旗標只看訊息與研究本的列。</summary>
public sealed class SqliteConversationStoreInventoryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lumi-inventory-tests-" + Guid.NewGuid().ToString("N"));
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

    /// <summary>直接插入一列研究本（只填必填欄位，其他用資料表的預設值）。</summary>
    private void InsertContextNote(string conversationId)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO context_notes (id, conversation_id, goal, created_at, updated_at)
            VALUES ($id, $conversation, '研究目標', '2026-10-18T09:00:00.0000000Z', '2026-10-18T09:00:00.0000000Z');
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$conversation", conversationId);
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task ListInventory_ListsEveryKind_WithItsKind()
    {
        var store = NewStore();
        var chat = await store.CreateAsync("一般");
        var scheduled = await store.CreateAsync("排程", ConversationKind.ScheduledRun);
        var branch = await store.CreateAsync("支線", ConversationKind.Branch);

        var list = await store.ListInventoryAsync();

        Assert.Equal(3, list.Count);
        Assert.Equal(ConversationKind.Chat, list.Single(i => i.Id == chat.Id).Kind);
        Assert.Equal(ConversationKind.ScheduledRun, list.Single(i => i.Id == scheduled.Id).Kind);
        Assert.Equal(ConversationKind.Branch, list.Single(i => i.Id == branch.Id).Kind);
    }

    [Fact]
    public async Task ListInventory_IncludesConversationsWithoutMessages_AndFlagsThem()
    {
        var store = NewStore();
        var empty = await store.CreateAsync("空白");
        var withText = await store.CreateAsync("有訊息");
        await store.AppendMessageAsync(withText.Id, Message("第一則"));

        var list = await store.ListInventoryAsync();

        Assert.False(list.Single(i => i.Id == empty.Id).HasMessages);
        Assert.True(list.Single(i => i.Id == withText.Id).HasMessages);
    }

    [Fact]
    public async Task ListInventory_FlagsConversationsWithContextNote()
    {
        var store = NewStore();
        var withNote = await store.CreateAsync("有研究本");
        var without = await store.CreateAsync("沒有研究本");
        InsertContextNote(withNote.Id);

        var list = await store.ListInventoryAsync();

        Assert.True(list.Single(i => i.Id == withNote.Id).HasContextNote);
        Assert.False(list.Single(i => i.Id == without.Id).HasContextNote);
    }

    [Fact]
    public async Task ListInventory_NoLongerContainsDeletedConversation()
    {
        var store = NewStore();
        var keep = await store.CreateAsync("保留");
        var gone = await store.CreateAsync("要刪");
        await store.AppendMessageAsync(gone.Id, Message("會被刪掉"));

        Assert.True(await store.DeleteAsync(gone.Id));

        var list = await store.ListInventoryAsync();
        Assert.DoesNotContain(list, i => i.Id == gone.Id);
        Assert.Contains(list, i => i.Id == keep.Id);
    }
}
