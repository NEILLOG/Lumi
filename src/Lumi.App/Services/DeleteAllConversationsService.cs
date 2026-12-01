using Lumi.App.Resources;
using Lumi.App.ViewModels;
using Lumi.Core.Chat;
using Lumi.Core.Reminders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lumi.App.Services;

/// <summary>擋下「全部刪除對話」的原因（#23 D4）。</summary>
public enum DeleteAllBlock { None, Responding, ScheduleRunning }

/// <summary>
/// 確認視窗要寫的數字（#23）：會刪幾則（不含小精靈、不含沒有訊息的空白對話、支線不另外算）、其中幾本研究本，
/// 小精靈的對話有沒有內容（有就會被清空）。
/// </summary>
public sealed record DeleteAllSummary(int ConversationCount, int ContextNoteCount, bool SpriteHasMessages)
{
    /// <summary>沒有任何東西可以刪（不用跳確認）。</summary>
    public bool IsEmpty => ConversationCount == 0 && !SpriteHasMessages;
}

/// <summary>
/// 「全部刪除對話」（#23）：刪掉工作台的全部對話（含支線與排程執行的紀錄），小精靈的專屬對話只清空內容、保留對話與 id。
/// 不刪長期記憶、技能、排程、設定與用量紀錄。有回應進行中或排程正在執行時不刪（<see cref="CheckBlock"/>）。
/// 順序：先關研究本視窗 → 逐則刪除（<see cref="ConversationDeletionService.DeleteManyAsync"/>）→ 清小精靈對話 → 通知工作台重新載入。
/// </summary>
public sealed class DeleteAllConversationsService(
    IConversationStore store, ConversationDeletionService deletion, SpriteConversationService sprite, IScheduledRunService runs,
    Func<IConversationResetHost> host, IContextNoteWindowService? noteWindow = null, ILogger<DeleteAllConversationsService>? logger = null)
{
    private readonly ILogger<DeleteAllConversationsService> _logger = logger ?? NullLogger<DeleteAllConversationsService>.Instance;

    /// <summary>目前能不能全部刪除；不能的原因給畫面顯示。</summary>
    public DeleteAllBlock CheckBlock()
    {
        if (host().IsResponding)
            return DeleteAllBlock.Responding;
        if (runs.HasActiveRuns)
            return DeleteAllBlock.ScheduleRunning;
        return DeleteAllBlock.None;
    }

    /// <summary>確認視窗的數字：小精靈以外的對話（只算 Chat 與 ScheduledRun 且有訊息的）、研究本數、小精靈有沒有內容。</summary>
    public async Task<DeleteAllSummary> SummarizeAsync(CancellationToken ct = default)
    {
        var spriteId = await sprite.GetIdAsync(ct);
        var items = await store.ListInventoryAsync(ct);
        var others = items.Where(i => i.Id != spriteId).ToList();

        var count = others.Count(i => i.HasMessages && (i.Kind == ConversationKind.Chat || i.Kind == ConversationKind.ScheduledRun));
        var notes = others.Count(i => i.HasContextNote);
        var spriteHasMessages = items.Any(i => i.Id == spriteId && i.HasMessages);
        return new DeleteAllSummary(count, notes, spriteHasMessages);
    }

    /// <summary>
    /// 刪除工作台的全部對話。被擋下（<see cref="CheckBlock"/> 不是 None）時丟 <see cref="InvalidOperationException"/>，什麼都不刪。
    /// 回傳逐則刪除的結果（不含小精靈的清空）。
    /// </summary>
    public async Task<BulkDeletionResult> DeleteAllAsync(CancellationToken ct = default)
    {
        if (CheckBlock() != DeleteAllBlock.None)
            throw new InvalidOperationException("有回應或排程進行中，不能全部刪除。");

        // 研究本視窗可能還開著：先關掉，避免視窗把編輯存回已經刪掉的研究本
        if (noteWindow is not null)
            await noteWindow.CloseAsync();

        var spriteId = await sprite.GetIdAsync(ct);
        var items = await store.ListInventoryAsync(ct);

        // 非支線在前、支線在後（DeleteManyAsync 本身也會先刪支線，這裡只是讓順序更直觀）
        var ids = items
            .Where(i => i.Id != spriteId)
            .OrderBy(i => i.Kind == ConversationKind.Branch ? 1 : 0)
            .Select(i => i.Id)
            .ToList();
        var result = await deletion.DeleteManyAsync(ids, ct);
        if (result.Failed > 0)
            _logger.LogWarning("全部刪除對話：{Failed} 則沒有刪除成功", result.Failed);

        // 小精靈的對話：清空內容、保留對話與 id，標題還原
        if (spriteId is not null && items.Any(i => i.Id == spriteId && i.HasMessages))
        {
            await deletion.ClearAsync(spriteId, ct);
            await store.RenameAsync(spriteId, Strings.Sprite_ConversationTitle, ct);
        }

        await host().AllConversationsDeletedAsync();
        return result;
    }
}
