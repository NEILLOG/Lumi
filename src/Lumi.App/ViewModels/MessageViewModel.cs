using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.App.Resources;
using Lumi.Core.Chat;
using Lumi.Core.Context;

namespace Lumi.App.ViewModels;

/// <summary>訊息列表裡的一則訊息。串流中的助理訊息會持續更新 <see cref="Text"/>、<see cref="Thinking"/>。</summary>
public partial class MessageViewModel : ObservableObject
{
    private static readonly IReadOnlyList<MessageChipViewModel> NoChips = [];

    private DateTimeOffset? _thinkingStartedAt;

    private protected MessageViewModel(bool isUser, DateTimeOffset? createdAt = null)
    {
        IsUser = isUser;
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow;
        ReplyAttachments.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasReplyAttachments));
            OnPropertyChanged(nameof(ShowTypingDots));
            OnPropertyChanged(nameof(ShowTypingIndicator));
            OnPropertyChanged(nameof(ShowBubble));
            OnPropertyChanged(nameof(ShowActions));
        };
    }

    /// <summary>訊息建立時間。載入的訊息用資料庫裡的 <c>CreatedAt</c>；串流中的助理訊息用氣泡建立的當下。</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>訊息上方顯示的時間：本地時間 <c>HH:mm</c>（24 小時制，與地區設定無關）。</summary>
    public string TimeText => CreatedAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    public bool IsUser { get; }

    /// <summary>助理的文字氣泡（工具段落 <see cref="ToolRunViewModel"/> 不是）。</summary>
    public virtual bool IsAssistant => !IsUser;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasText), nameof(CanCopy), nameof(ShowTypingIndicator), nameof(ShowTypingDots), nameof(ShowActions), nameof(ShowBubble),
        nameof(IsLongUserText), nameof(UserTextMaxLines), nameof(ShowUserActions))]
    private string _text = "";

    /// <summary>收合時顯示的行數。</summary>
    public const int CollapsedUserLines = 6;

    /// <summary>超過這麼多行（換行字元）就收合。</summary>
    public const int CollapseLineThreshold = 8;

    /// <summary>超過這麼多字就收合（一段很長、沒有換行的文字也會佔很多行）。</summary>
    public const int CollapseCharThreshold = 600;

    /// <summary>
    /// 使用者的長訊息（貼上的長 prompt）：預設只顯示前 <see cref="CollapsedUserLines"/> 行，按「顯示全部」展開，
    /// 避免長對話讓整個捲軸變得很長。助理的回答不收合。
    /// </summary>
    public bool IsLongUserText => IsUser && (Text.Length > CollapseCharThreshold || CountLines(Text) > CollapseLineThreshold);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UserTextMaxLines), nameof(UserTextToggleText))]
    private bool _isUserTextExpanded;

    /// <summary>氣泡的 MaxLines：0 是不限制。</summary>
    public int UserTextMaxLines => IsLongUserText && !IsUserTextExpanded ? CollapsedUserLines : 0;

    public string UserTextToggleText => IsUserTextExpanded ? Strings.Message_CollapseUserText : Strings.Message_ExpandUserText;

    [RelayCommand]
    private void ToggleUserText() => IsUserTextExpanded = !IsUserTextExpanded;

    private static int CountLines(string text)
    {
        var lines = 1;
        foreach (var c in text)
        {
            if (c == '\n')
                lines++;
        }
        return lines;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThinking), nameof(ShowBubble))]
    private string _thinking = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBubble), nameof(ShowStoppedNote))]
    private bool _isStopped;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTypingIndicator), nameof(ShowTypingDots), nameof(ShowActions), nameof(ShowBubble))]
    private bool _isStreaming;

    /// <summary>後面緊接著工具段落：這則只是「先說一聲再去用工具」，不是這一輪的結尾，不顯示動作列。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActions))]
    private bool _isFollowedByTools;

    /// <summary>排程紀錄檢視裡的使用者訊息（那次執行送出的 prompt）：氣泡上標「排程」（M24 4.7.2）。</summary>
    [ObservableProperty]
    private bool _showScheduleBadge;

    /// <summary>這則的用量；串流中沒有，完成後才有（OpenAI 相容伺服器可能沒回）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsageText), nameof(HasUsage))]
    private TokenUsage? _usage;

    /// <summary>回答這則的模型（供應商回報的名稱，存檔裡的 <c>ModelId</c>）；串流中還沒有，舊資料可能沒有。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModel))]
    private string? _modelId;

    public bool HasModel => !string.IsNullOrEmpty(ModelId);

    /// <summary>存檔的訊息 id（開支線要用）；串流中的是 null，工作台在 <c>Completed</c> 時補上（M36）。</summary>
    [ObservableProperty]
    private string? _messageId;

    /// <summary>不是對話內容的項目：整理分隔線、支線的出處卡片、摘要卡（M36）。判斷「最後一則」「沒有訊息」時要略過。</summary>
    public virtual bool IsMarker => false;

    /// <summary>動作列顯示「開支線」（M36，工作台設定）。</summary>
    [ObservableProperty]
    private bool _showBranchAction;

    /// <summary>「開支線」可以按（回應中、已經在第二層時不行）。</summary>
    [ObservableProperty]
    private bool _canBranch;

    /// <summary>「開支線」的 Tooltip（停用時說明原因）。</summary>
    [ObservableProperty]
    private string _branchTip = "";

    /// <summary>目前的對話裡最後一則助理訊息：只有它有「重新產生」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActions))]
    private bool _isLastAssistant;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyLabel))]
    private bool _isCopied;

    public string CopyLabel => IsCopied ? Strings.Workbench_Copied : Strings.Workbench_Copy;

    /// <summary>
    /// 思考花了幾秒。只在當下串流時量得到（第一個思考片段到第一個文字片段或完成）；
    /// 從資料庫載入的訊息是 null，標題就只顯示「思考過程」。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThinkingTitle))]
    private int? _thinkingSeconds;

    /// <summary>使用者訊息上方的 chip：送出當時帶的檔案、資料夾、圖片（來自訊息的 <c>ContextBlock</c>／<c>ImageBlock</c>）。</summary>
    public IReadOnlyList<MessageChipViewModel> Attachments { get; private set; } = NoChips;

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>
    /// 回覆附件（M25，ui-spec 3.1）：前面工具段落產生的牌陣、圖片，畫在名稱與時間下方、氣泡上方。
    /// 由工作台依「附件跟著工具之後的第一段助理文字」分配，不存檔（從工具結果還原）。
    /// </summary>
    public ObservableCollection<ReplyAttachmentViewModel> ReplyAttachments { get; } = [];

    public bool HasReplyAttachments => ReplyAttachments.Count > 0;

    /// <summary>
    /// 只為了放附件而補的助理訊息：工具之後沒有任何文字（停止、出錯、模型直接結束）時，附件自成一則（ui-spec 3.1）。
    /// 不對應任何存檔的訊息。
    /// </summary>
    public bool IsAttachmentHost { get; init; }

    public bool HasText => Text.Length > 0;

    /// <summary>「複製」只複製文字（ui-spec 3.1）：沒有文字（只放附件）就不顯示。</summary>
    public bool CanCopy => HasText;

    public bool HasThinking => Thinking.Length > 0;

    public bool HasUsage => Usage is not null;

    /// <summary>已送出、還沒收到任何文字、也沒有附件時顯示會動的三圓點（ui-spec 3.1 R4）。</summary>
    public bool ShowTypingIndicator => IsStreaming && !HasText && !HasReplyAttachments && !IsAttachmentHost;

    /// <summary>工具完成、文字還沒出現而附件已經在：附件下方的小氣泡同樣是三圓點（ui-spec 3.1 R4）。</summary>
    public bool ShowTypingDots => IsStreaming && !HasText && HasReplyAttachments;

    /// <summary>只放附件的訊息沒有氣泡（ui-spec 3.1）。</summary>
    public bool ShowBubble => !IsAttachmentHost && (HasThinking || HasText || ShowTypingIndicator || ShowTypingDots || IsStopped);

    /// <summary>只放附件的訊息被停止：附件下方顯示「你已停止這次回應」，不在氣泡裡（ui-spec 3.1）。</summary>
    public bool ShowStoppedNote => IsAttachmentHost && IsStopped;

    /// <summary>
    /// 動作列（複製、重新產生、token）。一般助理訊息：不在串流中、有文字、不是「先說一聲再用工具」的那則。
    /// 只放附件的訊息：只有最後一則才有「重新產生」（沒有文字可複製）。
    /// </summary>
    public bool ShowActions => IsAttachmentHost
        ? IsLastAssistant && !IsStreaming
        : IsAssistant && !IsStreaming && HasText && !IsFollowedByTools;

    /// <summary>使用者訊息正在原地編輯（FT-04）：氣泡換成編輯框，動作列收起來。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUserActions))]
    private bool _isEditing;

    /// <summary>編輯框裡的文字（開始編輯時從 <see cref="Text"/> 複製，取消或送出後清空）。</summary>
    [ObservableProperty]
    private string _editText = "";

    /// <summary>使用者訊息的動作列（「編輯」）：有文字、不在編輯中才顯示。停用的原因由 <c>WorkbenchViewModel.EditTip</c> 說明。</summary>
    public bool ShowUserActions => IsUser && HasText && !IsEditing;

    public string ThinkingTitle => ThinkingSeconds is { } seconds
        ? string.Format(CultureInfo.CurrentCulture, Strings.Workbench_ThinkingWithSeconds, seconds)
        : Strings.Workbench_Thinking;

    /// <summary>
    /// <c>↑ 輸入 1.2K（快取 1.0K） · ↓ 輸出 350 tokens</c>；輸入含快取，括號是其中命中 prompt 快取的部分
    /// （沒有命中就不顯示）。M5 驗收「切換模式不會讓快取失效」要靠它。
    /// </summary>
    public string UsageText => Usage is { } u
        ? string.Format(CultureInfo.CurrentCulture, Strings.Workbench_UsageFormat,
            WorkbenchViewModel.FormatTokens(u.InputTokens + u.CacheCreationInputTokens + u.CacheReadInputTokens)
                + (u.CacheReadInputTokens > 0
                    ? string.Format(CultureInfo.CurrentCulture, Strings.Workbench_UsageCacheFormat, WorkbenchViewModel.FormatTokens(u.CacheReadInputTokens))
                    : ""),
            WorkbenchViewModel.FormatTokens(u.OutputTokens))
        : "";

    public static MessageViewModel User(string text, IReadOnlyList<MessageChipViewModel>? attachments = null, DateTimeOffset? createdAt = null) =>
        new(isUser: true, createdAt) { Text = text, Attachments = attachments ?? NoChips };

    public static MessageViewModel StreamingAssistant(DateTimeOffset? createdAt = null) =>
        new(isUser: false, createdAt) { IsStreaming = true };

    /// <summary>只放附件的助理訊息（見 <see cref="IsAttachmentHost"/>）。</summary>
    public static MessageViewModel AttachmentHost(DateTimeOffset? createdAt = null) =>
        new(isUser: false, createdAt) { IsAttachmentHost = true };

    public static MessageViewModel From(ChatMessage message)
    {
        var vm = new MessageViewModel(message.Role == ChatRole.User, message.CreatedAt);
        vm.ApplyContent(message);
        vm.IsStopped = message.Status == MessageStatus.Stopped;
        if (message.Role == ChatRole.User)
            vm.Attachments = MessageChipViewModel.FromBlocks(message.Content);
        return vm;
    }

    public void AppendText(string text, DateTimeOffset now)
    {
        EndThinking(now);
        Text += text;
    }

    public void AppendThinking(string text, DateTimeOffset now)
    {
        _thinkingStartedAt ??= now;
        Thinking += text;
    }

    /// <summary>用完整的訊息取代串流中累積的內容（兩者應該相同，以完整訊息為準）。</summary>
    public void Complete(ChatMessage message, DateTimeOffset now)
    {
        EndThinking(now);
        ApplyContent(message);
        IsStreaming = false;
    }

    public void MarkStopped(DateTimeOffset now)
    {
        EndThinking(now);
        IsStopped = true;
        IsStreaming = false;
    }

    private void EndThinking(DateTimeOffset now)
    {
        if (_thinkingStartedAt is not { } started)
            return;
        _thinkingStartedAt = null;
        ThinkingSeconds = Math.Max(1, (int)Math.Ceiling((now - started).TotalSeconds));
    }

    private void ApplyContent(ChatMessage message)
    {
        Text = string.Concat(message.Content.OfType<TextBlock>().Select(b => b.Text));
        Thinking = string.Join("\n\n", message.Content.OfType<ThinkingBlock>().Select(b => b.Thinking).Where(t => t.Length > 0));
        Usage = message.Usage;
        ModelId = message.ModelId;
        MessageId = message.Id;
    }
}

/// <summary>
/// 使用者氣泡上方的一個 chip（唯讀；加入與移除在輸入框上方的上下文列）。排程紀錄的引用（M24 4.7.3）畫成引用卡：
/// <see cref="RunId"/> 是紀錄 id（查看原紀錄用），<see cref="RunGone"/> 表示紀錄已經被清掉（停用按鈕）。
/// </summary>
public sealed record MessageChipViewModel(ContextKind Kind, string DisplayName, string? Detail, bool HasProblem, string Tooltip, string? RunId = null, bool RunGone = false)
{
    public bool IsFolder => Kind == ContextKind.Folder;

    public bool IsImage => Kind == ContextKind.Image;

    public bool IsScheduledRun => Kind == ContextKind.ScheduledRun;

    public bool IsRunGone => IsScheduledRun && RunGone;

    /// <summary>引用卡的時間已經在引用文字裡，不另外顯示。</summary>
    public bool HasDetail => Detail is not null && !IsScheduledRun;

    /// <summary>引用卡的文字：「引用排程結果 · 名稱 · 時間」，紀錄已清掉時時間換成「原紀錄已清除」。</summary>
    public string QuoteText => string.Format(CultureInfo.CurrentCulture, Strings.Schedule_QuoteTitleFormat, DisplayName,
        IsRunGone || Detail is null ? Strings.Schedule_QuoteGone : Detail);

    /// <summary>引用卡上的「查看原紀錄」；紀錄已清掉時改成「原紀錄已清除」（停用）。</summary>
    public string ViewOriginalText => IsRunGone ? Strings.Schedule_QuoteGone : Strings.Schedule_QuoteViewOriginal;

    /// <summary>從訊息的內容區塊重建（重開程式後也看得到當時帶了什麼）。</summary>
    public static IReadOnlyList<MessageChipViewModel> FromBlocks(IEnumerable<ContentBlock> blocks)
    {
        var chips = new List<MessageChipViewModel>();
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ContextBlock { Kind: ContextKind.RecentConversations }:
                    break;   // 近況清單（M26）是程式自動帶入的，畫面不顯示
                case ContextBlock { Kind: ContextKind.BranchOrigin or ContextKind.BranchSummary }:
                    break;   // 支線的出處與帶回的摘要（M36）：畫成訊息列表的卡片，不是 chip
                case ContextBlock { Kind: ContextKind.ScheduledRun } run:
                    // 引用卡：時間放在 Note（內嵌時），紀錄已清掉（沒有內嵌）時 RunGone
                    chips.Add(new MessageChipViewModel(ContextKind.ScheduledRun, run.DisplayName, run.Embedded ? run.Note : null, false,
                        run.DisplayName, run.Path, !run.Embedded));
                    break;
                case ContextBlock c:
                    chips.Add(new MessageChipViewModel(
                        c.Kind, c.DisplayName,
                        c is { Embedded: true, Kind: ContextKind.Folder, ItemCount: { } count }
                            ? string.Format(CultureInfo.CurrentCulture, Strings.Context_FolderEntries, count.ToString("N0", CultureInfo.CurrentCulture))
                            : c.Embedded ? null : Strings.Context_NotEmbedded,
                        !c.Embedded,
                        c.Note is null ? c.Path : $"{c.Path}\n{c.Note}"));
                    break;
                case ImageBlock i:
                    chips.Add(new MessageChipViewModel(ContextKind.Image, i.DisplayName, null, false, i.DisplayName));
                    break;
            }
        }
        return chips;
    }

    /// <summary>送出的瞬間，用待送出的 chip 先在氣泡上顯示（訊息存好之後重讀會得到同樣的結果）。</summary>
    public static IReadOnlyList<MessageChipViewModel> FromChips(IEnumerable<ContextChipViewModel> chips) =>
        chips.Select(c => c.IsScheduledRun
            ? new MessageChipViewModel(c.Kind, c.DisplayName, c.RunTime, false, c.DisplayName, c.Path, c.IsRunGone)
            : new MessageChipViewModel(c.Kind, c.DisplayName, c.Detail, c.HasProblem, c.Tooltip)).ToList();
}
