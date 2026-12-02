using Lumi.Core.Branches;
using Lumi.Core.Chat;
using Lumi.Core.ContextNotes;
using Lumi.Core.Context;
using Lumi.Core.Tests.TestSupport;
using Lumi.Core.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lumi.Core.Tests.Chat;

/// <summary>「全部刪除對話」（#23）用的 <see cref="ConversationDeletionService.DeleteManyAsync"/>：逐則刪、支線不重複、部分失敗、附件只清一次。</summary>
public class ConversationDeletionServiceDeleteManyTests
{
    /// <summary>記錄附件清理被呼叫的次數。</summary>
    private sealed class ReferencesSpy : IAttachmentReferences
    {
        public int Calls { get; private set; }

        public Task<IReadOnlySet<string>> GetReferencedFileNamesAsync(CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
        }
    }

    /// <summary>對指定的 id 刪除時丟例外的 store，其他成員都委派給內部的假實作。</summary>
    private sealed class FailingForIdStore(IConversationStore inner, string failingId) : IConversationStore
    {
        public Task<Conversation> CreateAsync(string title, CancellationToken ct = default) => inner.CreateAsync(title, ct);
        public Task<Conversation?> GetLatestAsync(CancellationToken ct = default) => inner.GetLatestAsync(ct);
        public Task<IReadOnlyList<Conversation>> ListAsync(int limit, ConversationCursor? before, CancellationToken ct = default) => inner.ListAsync(limit, before, ct);
        public Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(string conversationId, CancellationToken ct = default) => inner.GetMessagesAsync(conversationId, ct);
        public Task AppendMessageAsync(string conversationId, ChatMessage message, CancellationToken ct = default) => inner.AppendMessageAsync(conversationId, message, ct);
        public Task<bool> RemoveLastMessageAsync(string conversationId, CancellationToken ct = default) => inner.RemoveLastMessageAsync(conversationId, ct);
        public Task RenameAsync(string conversationId, string title, CancellationToken ct = default) => inner.RenameAsync(conversationId, title, ct);
        public Task<IReadOnlyList<ConversationSearchHit>> SearchAsync(string query, int limit, CancellationToken ct = default) => inner.SearchAsync(query, limit, ct);

        public Task<bool> DeleteAsync(string conversationId, CancellationToken ct = default) =>
            conversationId == failingId
                ? throw new InvalidOperationException("這一則刪不掉")
                : inner.DeleteAsync(conversationId, ct);
    }

    private static readonly DateTimeOffset Now = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);

    /// <summary>一條進行中的支線列（對話本身要先建好）。</summary>
    private static Branch BranchRow(string childId, string parentId, string rootId, int depth) =>
        new(childId, parentId, rootId, depth, "fork", "摘錄", Now, null, BranchStatus.Active, null, null, Now, null);

    private static ConversationDeletionService NewService(
        IConversationStore store, ReferencesSpy spy, IBranchStore? branches = null, IContextNoteStore? notes = null, IContextNoteFiles? files = null) =>
        new(store, new ToolPermissionMemory(),
            new AttachmentCleaner(new NullAttachmentStore(), spy, NullLogger<AttachmentCleaner>.Instance),
            notes: notes, files: files, branches: branches);

    [Fact]
    public async Task DeleteMany_RemovesEveryConversation_CountsEach()
    {
        var store = new InMemoryConversationStore();
        var a = await store.CreateAsync("甲");
        var b = await store.CreateAsync("乙", ConversationKind.ScheduledRun);
        var c = await store.CreateAsync("丙");
        var service = NewService(store, new ReferencesSpy());

        var result = await service.DeleteManyAsync([a.Id, b.Id, c.Id]);

        Assert.Equal(new BulkDeletionResult(3, 0), result);
        Assert.Empty(await store.ListInventoryAsync());
    }

    [Fact]
    public async Task DeleteMany_EmptyList_ReturnsZeros_WithoutThrowing()
    {
        var service = NewService(new InMemoryConversationStore(), new ReferencesSpy());

        var result = await service.DeleteManyAsync([]);

        Assert.Equal(new BulkDeletionResult(0, 0), result);
    }

    [Fact]
    public async Task DeleteMany_TwoLevelBranches_ListedTogether_AreDeletedOnce_AndNotDoubleCounted()
    {
        var store = new InMemoryConversationStore();
        var branches = new InMemoryBranchStore();
        var main = await store.CreateAsync("主線");
        var first = await store.CreateAsync("第一層", ConversationKind.Branch);
        var second = await store.CreateAsync("第二層", ConversationKind.Branch);
        await branches.AddAsync(BranchRow(first.Id, main.Id, main.Id, 1));
        await branches.AddAsync(BranchRow(second.Id, first.Id, main.Id, 2));
        var spy = new ReferencesSpy();
        var service = NewService(store, spy, branches: branches);

        var result = await service.DeleteManyAsync([main.Id, first.Id, second.Id]);

        // 支線是主線刪掉時一起刪的，清單裡的支線已經不在了，不算進 Deleted，也不丟例外
        Assert.Equal(new BulkDeletionResult(1, 0), result);
        Assert.Null(await store.GetConversationAsync(main.Id));
        Assert.Null(await store.GetConversationAsync(first.Id));
        Assert.Null(await store.GetConversationAsync(second.Id));
        Assert.Equal(1, spy.Calls);
    }

    [Fact]
    public async Task DeleteMany_UnrelatedPlusTree_CountsOnlyWhatWasDeletedFromTheList()
    {
        var store = new InMemoryConversationStore();
        var branches = new InMemoryBranchStore();
        var unrelated = await store.CreateAsync("不相干");
        var main = await store.CreateAsync("主線");
        var first = await store.CreateAsync("第一層", ConversationKind.Branch);
        var second = await store.CreateAsync("第二層", ConversationKind.Branch);
        await branches.AddAsync(BranchRow(first.Id, main.Id, main.Id, 1));
        await branches.AddAsync(BranchRow(second.Id, first.Id, main.Id, 2));
        var service = NewService(store, new ReferencesSpy(), branches: branches);

        var result = await service.DeleteManyAsync([unrelated.Id, main.Id, first.Id, second.Id]);

        Assert.Equal(new BulkDeletionResult(2, 0), result);
        Assert.Empty(await store.ListInventoryAsync());
    }

    [Fact]
    public async Task DeleteMany_AttachmentCleanup_RunsOnlyOnce_NoMatterHowManyConversations()
    {
        var store = new InMemoryConversationStore();
        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
            ids.Add((await store.CreateAsync($"第 {i} 則")).Id);
        var spy = new ReferencesSpy();
        var service = NewService(store, spy);

        await service.DeleteManyAsync(ids);

        Assert.Equal(1, spy.Calls);
    }

    [Fact]
    public async Task DeleteMany_WhenOneDeleteThrows_OthersAreStillDeleted_FailedIsOne_AndAttachmentsAreStillCleaned()
    {
        var inner = new InMemoryConversationStore();
        var ok1 = await inner.CreateAsync("成功一");
        var bad = await inner.CreateAsync("刪不掉");
        var ok2 = await inner.CreateAsync("成功二");
        var spy = new ReferencesSpy();
        var service = NewService(new FailingForIdStore(inner, bad.Id), spy);

        var result = await service.DeleteManyAsync([ok1.Id, bad.Id, ok2.Id]);

        Assert.Equal(new BulkDeletionResult(2, 1), result);
        Assert.Null(await inner.GetConversationAsync(ok1.Id));
        Assert.Null(await inner.GetConversationAsync(ok2.Id));
        Assert.NotNull(await inner.GetConversationAsync(bad.Id));
        Assert.Equal(1, spy.Calls);
    }

    [Fact]
    public async Task DeleteMany_WithAlreadyCancelledToken_Throws_AndDeletesNothing()
    {
        var store = new InMemoryConversationStore();
        var conversation = await store.CreateAsync("取消了");
        var service = NewService(store, new ReferencesSpy());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => service.DeleteManyAsync([conversation.Id], cts.Token));

        Assert.NotNull(await store.GetConversationAsync(conversation.Id));
    }

    [Fact]
    public async Task DeleteMany_DeletesEachResearchNoteFolder_WithItsConversation()
    {
        var store = new InMemoryConversationStore();
        var withNote = await store.CreateAsync("有研究本");
        var withoutNote = await store.CreateAsync("沒有研究本");
        var notes = new InMemoryContextNoteStore();
        var note = new ContextNote(ContextNote.NewId(), withNote.Id, "目標", true, 1, 0, null, null, Now, Now);
        await notes.CreateAsync(note, new ContextNoteRevision(ContextNoteRevision.NewId(), note.Id, 1, ContextNoteRevisionKind.StartBlank,
            "目標", "", [], null, 0, Now));
        var files = new InMemoryContextNoteFiles();
        await files.WriteNoteAsync(note.Id, "# 研究本");
        var service = NewService(store, new ReferencesSpy(), notes: notes, files: files);

        var result = await service.DeleteManyAsync([withNote.Id, withoutNote.Id]);

        Assert.Equal(new BulkDeletionResult(2, 0), result);
        Assert.Null(await files.ReadNoteAsync(note.Id));
    }
}
