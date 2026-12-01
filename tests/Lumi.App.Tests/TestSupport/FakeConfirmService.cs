using Lumi.App.ViewModels;

namespace Lumi.App.Tests.TestSupport;

internal sealed class FakeConfirmService : IConfirmService
{
    public bool Answer { get; set; } = true;

    /// <summary>回答之前呼叫（模擬確認視窗開著的時候，背景開始了回應）。</summary>
    public Action? BeforeAnswer { get; set; }

    public List<(string Message, string ConfirmText)> Asked { get; } = [];

    public Task<bool> ConfirmAsync(string message, string confirmText)
    {
        Asked.Add((message, confirmText));
        BeforeAnswer?.Invoke();
        return Task.FromResult(Answer);
    }
}
