using Lumi.Core.Chat;

namespace Lumi.App.Tests.TestSupport;

/// <summary>
/// 只給語音控制器用的假對話會話：可以改對話 ID、IsResponding，並手動發出 RunStarted、RunFinished、ConversationChanged。
/// 其他方法（送出、切換模式…）不在語音測試的範圍，呼叫就丟 <see cref="NotSupportedException"/>。
/// </summary>
internal sealed class FakeChatSession : IChatSession
{
    public string? ConversationId { get; set; } = "conv-1";

    public ChatMode ActiveMode { get; set; } = ChatMode.Workbench;

    public bool IsResponding { get; set; }

    public event EventHandler<ConversationChangedArgs>? ConversationChanged;
    public event EventHandler<RunStartedArgs>? RunStarted;
    public event EventHandler<ChatEvent>? EventReceived;
    public event EventHandler<RunFinishedArgs>? RunFinished;
    public event EventHandler<ChatMode>? ModeChanged;

    /// <summary>模擬一輪回應開始（同時把 IsResponding 設為 true）。</summary>
    public void StartRun()
    {
        IsResponding = true;
        RunStarted?.Invoke(this, new RunStartedArgs(ConversationId!, ActiveMode, ChatRunKind.Send, "x"));
    }

    /// <summary>發出一個回應事件（語音測試用不到，但介面要求的事件要有人能發）。</summary>
    public void Emit(ChatEvent chatEvent) => EventReceived?.Invoke(this, chatEvent);

    /// <summary>模擬切換模式。</summary>
    public void SetMode(ChatMode mode)
    {
        ActiveMode = mode;
        ModeChanged?.Invoke(this, mode);
    }

    /// <summary>模擬一輪回應結束。</summary>
    public void FinishRun()
    {
        IsResponding = false;
        RunFinished?.Invoke(this, new RunFinishedArgs(new ChatRunResult(ConversationId!, null, false, false)));
    }

    /// <summary>模擬一輪回應以指定的結果結束（停止、失敗）。</summary>
    public void FinishRun(ChatRunResult result)
    {
        IsResponding = false;
        RunFinished?.Invoke(this, new RunFinishedArgs(result));
    }

    /// <summary>模擬切換到另一則對話。</summary>
    public void SwitchConversation(string conversationId)
    {
        ConversationId = conversationId;
        var now = DateTimeOffset.UnixEpoch;
        ConversationChanged?.Invoke(this, new ConversationChangedArgs(new Conversation(conversationId, "對話", now, now)));
    }

    /// <summary>回傳目前的對話（工作台視窗開啟時會呼叫，讓畫面不需要真的會話）。</summary>
    public Task<Conversation> InitializeAsync(string newConversationTitle, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UnixEpoch;
        return Task.FromResult(new Conversation(ConversationId!, newConversationTitle, now, now));
    }
    /// <summary>被要求開啟過的對話（依序）。</summary>
    public List<string> Opened { get; } = [];

    public Task<Conversation> OpenConversationAsync(Conversation conversation)
    {
        Opened.Add(conversation.Id);
        ConversationId = conversation.Id;
        ConversationChanged?.Invoke(this, new ConversationChangedArgs(conversation));
        return Task.FromResult(conversation);
    }
    public Task<Conversation> NewConversationAsync(string title) => throw new NotSupportedException();
    /// <summary>被要求送出的文字，依序（FT-09 測試：問題卡等待中直接送出）。</summary>
    public List<string> Sent { get; } = [];

    /// <summary>記下送出的文字，回傳成功的結果（不發出回應事件）。</summary>
    public Task<ChatRunResult> SendAsync(string text, CancellationToken ct = default)
    {
        Sent.Add(text);
        return Task.FromResult(new ChatRunResult(ConversationId!, null, false, false));
    }
    public Task<ChatRunResult> RetryAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<ChatRunResult> RegenerateAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<CompactionResult> CompactAsync(CancellationToken ct = default) => throw new NotSupportedException();

    /// <summary>被要求的編輯後重送（FT-04）：第幾則使用者訊息與新的文字，依序。</summary>
    public List<(int Index, string Text)> Edits { get; } = [];

    /// <summary>記下編輯請求，發出 RunStarted（Edit）再馬上結束，回傳成功的結果。</summary>
    public Task<ChatRunResult> EditAndResendAsync(int userMessageIndex, string text, CancellationToken ct = default)
    {
        Edits.Add((userMessageIndex, text));
        IsResponding = true;
        RunStarted?.Invoke(this, new RunStartedArgs(ConversationId!, ActiveMode, ChatRunKind.Edit, text));
        var result = new ChatRunResult(ConversationId!, null, false, false);
        IsResponding = false;
        RunFinished?.Invoke(this, new RunFinishedArgs(result));
        return Task.FromResult(result);
    }
    public void Stop() { }
    /// <summary>被要求停止並等待的次數。有回應進行中時，像真的會話一樣把這一輪以「已停止」結束。</summary>
    public int StopCount { get; private set; }

    public Task StopAndWaitAsync()
    {
        StopCount++;
        if (IsResponding)
            FinishRun(new ChatRunResult(ConversationId!, null, false, true));
        return Task.CompletedTask;
    }
    public bool TrySetMode(ChatMode mode) => false;
}
