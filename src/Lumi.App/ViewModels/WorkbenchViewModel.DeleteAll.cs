namespace Lumi.App.ViewModels;

/// <summary>
/// 「全部刪除對話」（#23）在工作台這一側：刪完之後把畫面收回到一致的狀態（實作 <see cref="IConversationResetHost"/>）。
/// 規則與擋下條件在 <c>DeleteAllConversationsService</c>。
/// </summary>
public partial class WorkbenchViewModel : IConversationResetHost
{
    /// <summary>全部對話已刪除：關掉排程紀錄檢視、清掉錯誤與草稿；開著小精靈就重新載入（變成空白），否則開新的空白對話；重新整理歷史清單與排程分頁。</summary>
    async Task IConversationResetHost.AllConversationsDeletedAsync()
    {
        CloseRunView();
        ErrorMessage = null;
        IsStoppedWithoutReply = false;
        if (IsSpriteConversation)
        {
            await ReloadMessagesAsync();
            NotifySpriteConversation();
        }
        else
        {
            await CreateNewConversationAsync();
        }
        InputText = "";
        await History.RefreshAsync(CurrentConversationId);
        await History.Runs.ReloadAsync();
    }
}
