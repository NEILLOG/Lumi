namespace Lumi.Core.Chat;

/// <summary>
/// 「全部刪除對話」（#23）用的對話清單的一筆：所有種類（一般、排程執行、支線），也包含還沒有訊息的對話。
/// </summary>
/// <param name="HasMessages">這則對話至少有一則訊息。</param>
/// <param name="HasContextNote">這則對話有研究本。</param>
public sealed record ConversationInventoryItem(string Id, ConversationKind Kind, bool HasMessages, bool HasContextNote);
