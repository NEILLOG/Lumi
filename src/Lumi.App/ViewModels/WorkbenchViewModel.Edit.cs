using CommunityToolkit.Mvvm.Input;
using Lumi.App.Resources;

namespace Lumi.App.ViewModels;

/// <summary>編輯已送出的訊息後重送（FT-04，fx-batch5 D4～D6）。</summary>
public partial class WorkbenchViewModel
{
    /// <summary>
    /// 開始編輯。參數是 null 時（停止列的「編輯」）用最後一則使用者訊息。
    /// 其他正在編輯的訊息先取消，同一時間只會有一則在編輯。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditMessage))]
    private void StartEdit(MessageViewModel? message)
    {
        var target = ResolveEditTarget(message);
        if (target is null || !CanEditMessage(target))
            return;

        foreach (var other in Messages.OfType<MessageViewModel>().Where(x => x.IsEditing && !ReferenceEquals(x, target)).ToList())
            CancelEditing(other);

        target.EditText = target.Text;
        target.IsEditing = true;
    }

    [RelayCommand]
    private void CancelEdit(MessageViewModel? message)
    {
        if (ResolveEditTarget(message) is { } target)
            CancelEditing(target);
    }

    /// <summary>
    /// 重新送出編輯後的文字（D1：截斷後重送）。這則與它之後的項目從畫面移除，接著照一般送出的流程送出。
    /// 這則之後還有內容時先確認；沒有東西會被刪時不問。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditMessage))]
    private async Task ResendEditedAsync(MessageViewModel? message)
    {
        if (ResolveEditTarget(message) is not { } target)
            return;

        var text = target.EditText.Trim();
        if (text.Length == 0)
            return;

        var users = Messages.OfType<MessageViewModel>().Where(x => x.IsUser).ToList();
        var index = users.IndexOf(target);   // D4：第幾則使用者訊息（從 0 起算）
        if (index < 0)
            return;

        var position = Messages.IndexOf(target);
        if (position < Messages.Count - 1
            && (_confirm is null || !await _confirm.ConfirmDestructiveAsync(Strings.Message_EditConfirm, Strings.Message_EditConfirmButton)))
            return;   // 取消：保持編輯中

        var conversationId = CurrentConversationId;
        while (Messages.Count > position)
            Messages.RemoveAt(Messages.Count - 1);
        target.IsEditing = false;
        target.EditText = "";
        Messages.Add(MessageViewModel.User(text, createdAt: _time.GetUtcNow()));
        ErrorMessage = null;
        IsStoppedWithoutReply = false;
        RequestScrollToLatest();

        try
        {
            await RunResponseAsync(() => _session.EditAndResendAsync(index, text), reloadOnFailure: true);
        }
        catch (InvalidOperationException)
        {
            ShowError(Strings.Message_EditFailed);
        }

        if (conversationId == CurrentConversationId)
        {
            await ReloadMessagesAsync();   // 附件與支線卡片以存檔為準
            await Context.RefreshAsync();
        }
    }

    private bool CanEditMessage(MessageViewModel? message)
    {
        var target = ResolveEditTarget(message);
        return target is { IsUser: true, HasText: true }
            && !IsResponding && !IsCompacting && InputEnabled && CurrentConversationId is not null;
    }

    /// <summary>參數是 null 時用最後一則使用者訊息（停止列的「編輯」沒有參數）。</summary>
    private MessageViewModel? ResolveEditTarget(MessageViewModel? message) =>
        message ?? Messages.OfType<MessageViewModel>().LastOrDefault(x => x.IsUser);

    private static void CancelEditing(MessageViewModel message)
    {
        message.IsEditing = false;
        message.EditText = "";
    }

    /// <summary>「編輯」按鈕的 Tooltip：回應中寫出停用的原因。</summary>
    public string EditTip => IsResponding ? Strings.Message_EditDisabledResponding : Strings.Message_EditTip;
}
