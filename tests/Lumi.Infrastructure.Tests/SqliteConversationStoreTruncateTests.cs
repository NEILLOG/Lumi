using Lumi.Core.Chat;
using Lumi.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Lumi.Infrastructure.Tests;

/// <summary>FT-04 截斷（fx-batch5 D1、D2）：從尾端移除訊息，同一個交易裡整理紀錄、上下文項目與支線摘要一起處理；用量不動。</summary>
public sealed class SqliteConversationStoreTruncateTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lumi-truncate-tests-" + Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_directory, "lumi.db");

    private SqliteConversationStore NewStore() => new(Options.Create(new PersistenceOptions { DatabasePath = DatabasePath }));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private static ChatMessage Message(ChatRole role, string text) =>
        new(ChatMessage.NewId(), role, [new TextBlock(text)], DateTimeOffset.UtcNow);

    /// <summary>送出三輪：seq 1～6，奇數是使用者、偶數是助理。</summary>
    private async Task<(SqliteConversationStore Store, string Id, List<ChatMessage> Messages)> SixMessagesAsync()
    {
        var store = NewStore();
        var c = await store.CreateAsync("c");
        for (var i = 0; i < 6; i++)
            await store.AppendMessageAsync(c.Id, Message(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"m{i + 1}"));
        return (store, c.Id, (await store.GetMessagesAsync(c.Id)).ToList());
    }

    private void Exec(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private long Scalar(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return (long)command.ExecuteScalar()!;
    }

    private string? ScalarText(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command.ExecuteScalar() as string;
    }

    private void AddCompaction(string conversationId, string id, int uptoSeq, int atSeq) =>
        Exec("INSERT INTO conversation_compactions (id, conversation_id, kind, upto_seq, summary, model_id, created_at, at_seq) VALUES ($id, $c, 'summary', $upto, 's', 'm', '2026-01-01T00:00:00.0000000Z', $at);",
            ("$id", id), ("$c", conversationId), ("$upto", uptoSeq), ("$at", atSeq));

    [Fact]
    public async Task Truncate_RemovesMessageAndEverythingAfter()
    {
        var (store, id, messages) = await SixMessagesAsync();

        var removed = await store.TruncateFromAsync(id, messages[2].Id);

        Assert.Equal([messages[2].Id, messages[3].Id, messages[4].Id, messages[5].Id], removed);
        var remaining = await store.GetMessagesAsync(id);
        Assert.Equal(messages.Take(2).Select(m => m.Id), remaining.Select(m => m.Id));
    }

    [Fact]
    public async Task Truncate_UnknownMessage_DoesNothing()
    {
        var (store, id, messages) = await SixMessagesAsync();

        var removed = await store.TruncateFromAsync(id, "不存在的訊息");

        Assert.Empty(removed);
        Assert.Equal(messages.Select(m => m.Id), (await store.GetMessagesAsync(id)).Select(m => m.Id));
    }

    [Fact]
    public async Task Truncate_DropsCompactionsCoveringRemovedMessages()
    {
        var (store, id, messages) = await SixMessagesAsync();
        // seq 3 起算被截斷：upto_seq 4 與 5 的要刪，upto_seq 2 的留著
        AddCompaction(id, "early", uptoSeq: 2, atSeq: 2);
        AddCompaction(id, "covers-removed", uptoSeq: 4, atSeq: 4);
        AddCompaction(id, "covers-removed-2", uptoSeq: 5, atSeq: 6);

        await store.TruncateFromAsync(id, messages[2].Id);

        var left = ScalarText("SELECT group_concat(id) FROM conversation_compactions WHERE conversation_id = $c;", ("$c", id));
        Assert.Equal("early", left);
    }

    [Fact]
    public async Task Truncate_ClampsAtSeq()
    {
        var (store, id, messages) = await SixMessagesAsync();
        AddCompaction(id, "later-at", uptoSeq: 1, atSeq: 6);   // at_seq 6 ≥ 3 → 2
        AddCompaction(id, "earlier-at", uptoSeq: 1, atSeq: 2); // at_seq 2 < 3 → 不動

        await store.TruncateFromAsync(id, messages[2].Id);

        Assert.Equal(2L, Scalar("SELECT at_seq FROM conversation_compactions WHERE id = 'later-at';"));
        Assert.Equal(2L, Scalar("SELECT at_seq FROM conversation_compactions WHERE id = 'earlier-at';"));
    }

    [Fact]
    public async Task Truncate_ResetsEmbeddedContextItems()
    {
        var (store, id, messages) = await SixMessagesAsync();
        Exec("INSERT INTO conversation_context (id, conversation_id, kind, path, display_name, added_at, embedded_in_message_id) VALUES ('ctx-removed', $c, 'file', 'a.txt', 'a.txt', '2026-01-01T00:00:00.0000000Z', $m);",
            ("$c", id), ("$m", messages[4].Id));
        Exec("INSERT INTO conversation_context (id, conversation_id, kind, path, display_name, added_at, embedded_in_message_id) VALUES ('ctx-early', $c, 'file', 'b.txt', 'b.txt', '2026-01-01T00:00:00.0000000Z', $m);",
            ("$c", id), ("$m", messages[0].Id));

        await store.TruncateFromAsync(id, messages[2].Id);

        Assert.Null(ScalarText("SELECT embedded_in_message_id FROM conversation_context WHERE id = 'ctx-removed';"));
        Assert.Equal(messages[0].Id, ScalarText("SELECT embedded_in_message_id FROM conversation_context WHERE id = 'ctx-early';"));
    }

    [Fact]
    public async Task Truncate_ResetsDeliveredBranchSummaries()
    {
        var (store, id, messages) = await SixMessagesAsync();
        var child = await store.CreateAsync("支線", ConversationKind.Branch);
        Exec("INSERT INTO conversation_branches (conversation_id, parent_id, root_id, depth, fork_message_id, fork_excerpt, fork_message_at, status, delivered_message_id, created_at) VALUES ($child, $c, $c, 1, $fork, 'x', '2026-01-01T00:00:00.0000000Z', 'returned', $m, '2026-01-01T00:00:00.0000000Z');",
            ("$child", child.Id), ("$c", id), ("$fork", messages[0].Id), ("$m", messages[4].Id));

        await store.TruncateFromAsync(id, messages[2].Id);

        Assert.Null(ScalarText("SELECT delivered_message_id FROM conversation_branches WHERE conversation_id = $child;", ("$child", child.Id)));
    }

    [Fact]
    public async Task Truncate_NextAppendContinuesSeq()
    {
        var (store, id, messages) = await SixMessagesAsync();
        await store.TruncateFromAsync(id, messages[2].Id);

        await store.AppendMessageAsync(id, Message(ChatRole.User, "新的"));

        var seqs = (await store.GetMessagesAsync(id)).Select(m => m.Seq);
        Assert.Equal([1, 2, 3], seqs);
    }

    [Fact]
    public async Task Truncate_KeepsRequestUsage()
    {
        var (store, id, messages) = await SixMessagesAsync();
        Exec("INSERT INTO request_usage (id, created_at, conversation_id, purpose, mode, model_id, connection_name, input_tokens, output_tokens, cache_creation_input_tokens, cache_read_input_tokens) VALUES ('u1', '2026-01-01T00:00:00.0000000Z', $c, 'chat', 'workbench', 'm', 'conn', 1, 1, 0, 0);",
            ("$c", id));
        var before = Scalar("SELECT count(*) FROM request_usage;");

        await store.TruncateFromAsync(id, messages[2].Id);

        Assert.Equal(before, Scalar("SELECT count(*) FROM request_usage;"));
    }
}
