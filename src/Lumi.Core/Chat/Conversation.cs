namespace Lumi.Core.Chat;

/// <summary>對話的種類：一般對話、排程執行的紀錄（M24）、支線（M36）。歷史清單、搜尋、啟動時載入的最近對話只看 <see cref="Chat"/>。</summary>
public enum ConversationKind { Chat, ScheduledRun, Branch }

public sealed record Conversation(
    string Id, string Title, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, ConversationKind Kind = ConversationKind.Chat)
{
    public static string NewId() => Guid.CreateVersion7().ToString();

    /// <summary>這則對話有研究本（FT-11）。只有歷史清單的查詢（<c>ListAsync</c>、<c>SearchAsync</c>）會填，其他查詢一律是 false。</summary>
    public bool HasContextNote { get; init; }

    /// <summary>釘選的時間（FT-10）；null＝沒有釘選。只有歷史清單的查詢（<c>ListAsync</c>、<c>SearchAsync</c>、<c>ListPinnedAsync</c>）會填，其他查詢一律是 null。</summary>
    public DateTimeOffset? PinnedAt { get; init; }
}

/// <summary>
/// 分頁游標：上一頁最後一則對話的 (更新時間, id)。相同更新時間時靠 id 分出先後，所以不會重複也不會漏掉。
/// </summary>
public sealed record ConversationCursor(DateTimeOffset UpdatedAt, string Id);

/// <summary>搜尋結果：對話本身，加上命中的片段（只有訊息內文命中時才有；只有標題命中時是空字串）。</summary>
public sealed record ConversationSearchHit(Conversation Conversation, string Snippet);
