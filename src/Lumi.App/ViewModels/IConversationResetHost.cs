namespace Lumi.App.ViewModels;

/// <summary>
/// 「全部刪除對話」（#23）和工作台之間的掛鉤（實作是 <c>WorkbenchViewModel</c>）。設定視窗的資料與隱私頁透過
/// <c>DeleteAllConversationsService</c> 使用它。
/// </summary>
public interface IConversationResetHost
{
    /// <summary>回應中（含小精靈回應中、等待工具確認）。回應中不能全部刪除。</summary>
    bool IsResponding { get; }

    /// <summary>
    /// 全部對話已經從資料庫刪除（小精靈的對話已清空）：關掉排程紀錄的檢視、清掉錯誤與輸入框草稿；
    /// 目前開著小精靈的對話就重新載入它，否則開新的空白對話；重新整理歷史清單與排程分頁。
    /// </summary>
    Task AllConversationsDeletedAsync();
}
