using Lumi.Core.Chat;
using Lumi.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Lumi.Infrastructure.Tests;

/// <summary>FT-11：歷史清單與搜尋結果的 <see cref="Conversation.HasContextNote"/>，只看 <c>context_notes</c> 有沒有這則對話的列。</summary>
public sealed class SqliteConversationStoreContextNoteFlagTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lumi-note-flag-tests-" + Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_directory, "nested", "lumi.db");

    private SqliteConversationStore NewStore() =>
        new(Options.Create(new PersistenceOptions { DatabasePath = DatabasePath }));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private static ChatMessage Message(params ContentBlock[] content) =>
        new(ChatMessage.NewId(), ChatRole.User, content, DateTimeOffset.UtcNow);

    /// <summary>建一則有訊息的對話（列表與搜尋都只看有訊息的對話）。</summary>
    private static async Task<Conversation> WithText(SqliteConversationStore store, string title, string text)
    {
        var conversation = await store.CreateAsync(title);
        await store.AppendMessageAsync(conversation.Id, Message(new TextBlock(text)));
        return conversation;
    }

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
    public async Task ListAsync_MarksConversationsWithNotes()
    {
        var store = NewStore();
        var withNote = await WithText(store, "有研究本", "第一則");
        var without = await WithText(store, "沒有研究本", "第二則");
        InsertContextNote(withNote.Id);

        var list = await store.ListAsync(10);

        Assert.True(list.Single(c => c.Id == withNote.Id).HasContextNote);
        Assert.False(list.Single(c => c.Id == without.Id).HasContextNote);
    }

    [Fact]
    public async Task SearchAsync_MarksConversationsWithNotes()
    {
        var store = NewStore();
        var withNote = await WithText(store, "研究", "關於研究的內容");
        var without = await WithText(store, "研究二", "也有研究字樣");
        InsertContextNote(withNote.Id);

        var hits = await store.SearchAsync("研究", 10);

        Assert.True(hits.Single(h => h.Conversation.Id == withNote.Id).Conversation.HasContextNote);
        Assert.False(hits.Single(h => h.Conversation.Id == without.Id).Conversation.HasContextNote);
    }
}
