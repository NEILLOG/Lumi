using CommunityToolkit.Mvvm.Input;
using Lumi.App.Resources;

namespace Lumi.App.ViewModels;

/// <summary>編輯已送出的訊息後重送（FT-04，fx-batch5 D4～D6）。</summary>
public partial class WorkbenchViewModel
{
    [RelayCommand(CanExecute = nameof(CanEditMessage))]
    private void StartEdit(MessageViewModel? message) => throw new NotImplementedException("TODO(包C)");

    [RelayCommand]
    private void CancelEdit(MessageViewModel? message) => throw new NotImplementedException("TODO(包C)");

    [RelayCommand(CanExecute = nameof(CanEditMessage))]
    private Task ResendEditedAsync(MessageViewModel? message) => throw new NotImplementedException("TODO(包C)");

    private bool CanEditMessage(MessageViewModel? message) => false;   // TODO(包C)

    /// <summary>「編輯」按鈕的 Tooltip：回應中寫出停用的原因。</summary>
    public string EditTip => IsResponding ? Strings.Message_EditDisabledResponding : Strings.Message_EditTip;
}
