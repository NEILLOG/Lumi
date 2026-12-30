using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Lumi.Core.Branches;
using Lumi.Core.Browser;
using Lumi.Core.Context;
using Lumi.Core.ContextNotes;
using Lumi.Core.Memory;
using Lumi.Core.Models;
using Lumi.Core.Network;
using Lumi.Core.Prompts;
using Lumi.Core.Skills;
using Lumi.Core.Tools;
using Lumi.Core.Usage;
using Lumi.Core.Web;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lumi.Core.Chat;

/// <summary>
/// 對話流程：存使用者訊息 → 組請求 → 呼叫 <see cref="IChatProvider"/> → 轉發事件 → 存助理訊息；
/// 助理要呼叫工具時進入工具迴圈：確認權限、執行、存結果、再次送出，直到不再呼叫工具或達到次數上限。
/// 事件與 <see cref="IChatProvider"/> 的約定相同，另外一輪可以有多個 <see cref="Completed"/>（每次供應商呼叫一個）；
/// 取消時丟 <see cref="OperationCanceledException"/>。
/// 工具清單在一則對話內固定（M15 D1）：第一次送出時記下工具定義的快照，之後這則對話一律送快照。
/// </summary>
public sealed class ConversationService
{
    public const int TitleMaxLength = 30;

    /// <summary>工具進度文字的上限（M19 D12）。</summary>
    public const int ProgressMaxChars = 100;

    /// <summary>估算超過上下文上限的這個比例就開始整理（M22）：先做第一層（清掉舊的工具結果）。</summary>
    public const double CompactAtRatio = 0.8;

    /// <summary>第一層之後重新估算仍超過這個比例，再做第二層（LLM 摘要）。</summary>
    public const double SummaryAtRatio = 0.7;

    /// <summary>摘要那次呼叫的輸出上限。</summary>
    public const int SummaryMaxOutputTokens = 4000;

    /// <summary>同一個工具、相同參數連續失敗這麼多次（每輪只有這一個呼叫）就提早停下（L2）。</summary>
    public const int RepeatedToolFailureLimit = 3;

    private const string ContextTooLongMessage = "這則對話太長，整理後仍超過模型能處理的長度。請開新對話繼續。";
    private const string EmptySummaryMessage = "整理對話時沒有取得摘要內容。";
    private const string NoModelMessage = "還沒有可用的模型，請先到設定加入連線與模型。";
    private const string InterruptedMessage = "對話被中斷，沒有取得這個工具的結果。";
    private const string StoppedMessage = "使用者已停止。";
    private const string DeniedMessage = "使用者拒絕執行";

    /// <summary>問題卡（<c>ask_user</c>）被略過時給模型的結果（fx-batch5 D8）。</summary>
    internal const string QuestionSkippedMessage = "使用者略過了這些問題，沒有回答。請依目前的資訊自己判斷，或在回答裡直接問。";
    private const string WrongModeMessage = "這個工具在目前模式不能使用。";
    private const string MemoryOffMessage = "長期記憶已在設定裡關閉，不能新增、修改或刪除記憶。";
    private const string UnavailableMessage = "這個工具目前無法使用。";
    private const string OptInOffMessage = "這個工具已經在設定關閉，不能使用。";

    /// <summary>技能工具的名稱（M29）：只有這則對話的工具快照含它時，system 才列技能清單（E2）。</summary>
    private const string ReadSkillToolName = "read_skill";

    private readonly IChatProvider _provider;
    private readonly IUsageRecorder _usage;
    private readonly IConversationStore _store;
    private readonly IModelCatalog _catalog;
    private readonly IToolApprovalService _approvals;
    private readonly ToolPermissionMemory _memory;
    private readonly ToolLoopOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ConversationService> _logger;
    private readonly IConversationContextStore _contextStore;
    private readonly IFileScopeFactory _scopeFactory;
    private readonly IContextAttachmentBuilder _attachmentBuilder;
    private readonly IPromptComposer _composer;
    private readonly PromptOptions _promptOptions;
    private readonly INetworkStatus _network;
    private readonly IMemoryStore? _memoryStore;
    private readonly IToolCatalog _toolCatalog;
    private readonly IAttachmentStore? _attachments;
    private readonly ISkillStore _skills;
    private readonly IConversationTitler _titler;
    private readonly IContextNoteStore _contextNotes;
    private readonly IBranchStore _branches;
    private readonly ConcurrentDictionary<string, byte> _active = new(StringComparer.Ordinal);

    /// <summary>不帶任何工具的最小組合（測試與不需要工具的場合）。</summary>
    public ConversationService(IChatProvider provider, IConversationStore store, IModelCatalog catalog)
        : this(provider, store, catalog, new ToolRegistry([]), new DenyAllToolApprovalService(), new ToolPermissionMemory(),
            new ToolLoopOptions(), TimeProvider.System, NullLogger<ConversationService>.Instance)
    {
    }

    public ConversationService(
        IChatProvider provider,
        IConversationStore store,
        IModelCatalog catalog,
        IToolRegistry registry,
        IToolApprovalService approvals,
        ToolPermissionMemory memory,
        ToolLoopOptions options,
        TimeProvider time,
        ILogger<ConversationService> logger,
        IConversationContextStore? contextStore = null,
        IFileScopeFactory? scopeFactory = null,
        IContextAttachmentBuilder? attachmentBuilder = null,
        IPromptComposer? composer = null,
        PromptOptions? promptOptions = null,
        INetworkStatus? network = null,
        IMemoryStore? memoryStore = null,
        IToolCatalog? toolCatalog = null,
        IAttachmentStore? attachments = null,
        IUsageRecorder? usageRecorder = null,
        ISkillStore? skills = null,
        IConversationTitler? titler = null,
        IContextNoteStore? contextNotes = null,
        IBranchStore? branches = null)
    {
        _provider = provider;
        _usage = usageRecorder ?? new NullUsageRecorder();
        _store = store;
        _catalog = catalog;
        _approvals = approvals;
        _memory = memory;
        _options = options;
        _time = time;
        _logger = logger;
        _contextStore = contextStore ?? new NullConversationContextStore();
        _scopeFactory = scopeFactory ?? new EmptyFileScopeFactory();
        _attachmentBuilder = attachmentBuilder ?? new NullContextAttachmentBuilder();
        _composer = composer ?? new NullPromptComposer();
        _promptOptions = promptOptions ?? new PromptOptions();
        _network = network ?? new AlwaysOnlineNetworkStatus();
        _memoryStore = memoryStore;
        _toolCatalog = toolCatalog ?? new ToolCatalog(registry, catalog);
        _attachments = attachments;
        _skills = skills ?? new InMemorySkillStore();
        _titler = titler ?? new NullConversationTitler();
        _contextNotes = contextNotes ?? new InMemoryContextNoteStore();
        _branches = branches ?? new InMemoryBranchStore();
    }

    /// <summary>
    /// 先把使用者訊息存檔，再串流助理回應。第一則訊息會順便設定對話標題。
    /// <paramref name="options"/> 是排程自動執行時的額外資訊（M24）；一般對話不傳。
    /// </summary>
    public async IAsyncEnumerable<ChatEvent> SendAsync(
        string conversationId, string userText, [EnumeratorCancellation] CancellationToken ct = default, ChatMode mode = ChatMode.Workbench,
        ConversationRunOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userText);
        Begin(conversationId);
        try
        {
            await foreach (var chatEvent in SendBodyAsync(conversationId, userText, mode, options, retitle: true, ct).ConfigureAwait(false))
                yield return chatEvent;
        }
        finally
        {
            End(conversationId);
        }
    }

    /// <summary>
    /// 送出的本體（不含 Begin／End）：存使用者訊息，再串流回應。<paramref name="retitle"/> 為 false 時第一則也不改標題、不請標題模型（FT-04 編輯重送，標題不變）。
    /// </summary>
    private async IAsyncEnumerable<ChatEvent> SendBodyAsync(
        string conversationId, string userText, ChatMode mode, ConversationRunOptions? options, bool retitle,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await EnsureCanAdvanceAsync(conversationId, ct).ConfigureAwait(false);
        var branch = await _branches.GetAsync(conversationId, ct).ConfigureAwait(false);
        var existing = await _store.GetMessagesAsync(conversationId, ct).ConfigureAwait(false);

        // 還沒送出的上下文項目：把「現在」的內容拍成快照，和使用者的文字一起存成同一則訊息，之後不再重複送（M4 的 Q1）
        var pending = (await _contextStore.GetAsync(conversationId, ct).ConfigureAwait(false)).Where(i => i.IsPending).ToList();
        var attachments = pending.Count == 0
            ? ContextAttachments.None
            : await _attachmentBuilder.BuildAsync(pending, ct).ConfigureAwait(false);

        // 近況清單（M26）：新對話的第一則、工作台、非排程、設定開啟時才帶入；支線不帶（M36 4.3）。
        // 要在存使用者訊息之前讀，這時目前對話還沒有訊息，ListAsync 不會列到它；失敗只記 log，這則就不帶（D9）
        var digest = existing.Count == 0 && branch is null && mode == ChatMode.Workbench && options?.Run is null && _catalog.Current.Memory.RecentConversations
            ? await BuildRecentDigestAsync(conversationId, ct).ConfigureAwait(false)
            : null;

        // 支線（M36 4.3 送出 2、3）：第一則帶出處；已帶回、還沒交出的下一層摘要（主線也一樣，帶回的摘要交給上一層的下一則訊息）
        IReadOnlyList<Branch> deliverable = await _branches.ListUndeliveredAsync(conversationId, ct).ConfigureAwait(false);

        List<ContentBlock> content = digest is null ? [] : [digest];
        if (branch is not null && existing.Count == 0)
            content.Add(BranchBlocks.Origin(branch, TimeZoneInfo.Local));
        foreach (var child in deliverable)
        {
            var childTitle = (await _store.GetConversationAsync(child.ConversationId, ct).ConfigureAwait(false))?.Title ?? BranchLimits.DefaultTitle;
            content.Add(BranchBlocks.Summary(child, childTitle));
        }
        content.AddRange(attachments.Blocks);
        content.Add(new TextBlock(userText));
        var userMessage = new ChatMessage(ChatMessage.NewId(), ChatRole.User, content, DateTimeOffset.UtcNow);
        await _store.AppendMessageAsync(conversationId, userMessage, ct).ConfigureAwait(false);
        if (deliverable.Count > 0)
        {
            // 訊息已經存好：標記不受取消影響，否則下一則會再帶一次摘要
            await _branches.MarkDeliveredAsync(deliverable.Select(c => c.ConversationId).ToList(), userMessage.Id, CancellationToken.None).ConfigureAwait(false);
        }
        if (attachments.ItemIds.Count > 0)
        {
            // 訊息已經存好：標記不受取消影響，否則下次會把同樣的內容再帶一次
            await _contextStore.MarkEmbeddedAsync(conversationId, attachments.ItemIds, userMessage.Id, CancellationToken.None).ConfigureAwait(false);
        }
        if (retitle && existing.Count == 0)
        {
            // 先用原文當標題；一般對話再在背景請模型取一個容易辨識的（排程自己有名稱，不產生）。不等它，不影響回應
            var title = MakeTitle(userText);
            await _store.RenameAsync(conversationId, title, ct).ConfigureAwait(false);
            if (options?.Run is null)
                _ = Task.Run(() => _titler.GenerateAsync(conversationId, userText, title, mode, CancellationToken.None), CancellationToken.None);
        }

        await foreach (var chatEvent in RunTurnAsync(conversationId, mode, ct, options).ConfigureAwait(false))
            yield return chatEvent;
    }

    /// <summary>
    /// 不新增使用者訊息，用目前的歷史再要一次回應（重試、存好金鑰後重送、工具迴圈中途失敗後接著跑）。
    /// 最後一則必須是使用者訊息或工具結果。
    /// </summary>
    public async IAsyncEnumerable<ChatEvent> RetryAsync(
        string conversationId, [EnumeratorCancellation] CancellationToken ct = default, ChatMode mode = ChatMode.Workbench)
    {
        Begin(conversationId);
        try
        {
            await EnsureCanAdvanceAsync(conversationId, ct).ConfigureAwait(false);
            await foreach (var chatEvent in RunTurnAsync(conversationId, mode, ct).ConfigureAwait(false))
                yield return chatEvent;
        }
        finally
        {
            End(conversationId);
        }
    }

    /// <summary>
    /// 重新產生：移除最後一輪的助理與工具訊息（從尾端一路移除到最後一則使用者訊息，包含「已停止」的），
    /// 用同一段歷史再要一次回應，新回應取代舊的。只有從尾端移除，前面的訊息沒有任何改變（agent.md 第 7 節）。
    /// 最後一則是使用者訊息時丟 <see cref="InvalidOperationException"/>。
    /// </summary>
    public async IAsyncEnumerable<ChatEvent> RegenerateAsync(
        string conversationId, [EnumeratorCancellation] CancellationToken ct = default, ChatMode mode = ChatMode.Workbench)
    {
        Begin(conversationId);
        try
        {
            await EnsureCanAdvanceAsync(conversationId, ct).ConfigureAwait(false);
            var history = await _store.GetMessagesAsync(conversationId, ct).ConfigureAwait(false);
            if (history.Count == 0 || history[^1].Role == ChatRole.User)
                throw new InvalidOperationException("最後一則必須是助理訊息才能重新產生。");

            // 沒有可用的模型時，不要先把舊的回答刪掉
            if (ResolveModel() is null)
            {
                yield return new Failed(new ChatFailure(ChatFailureKind.ModelNotConfigured, NoModelMessage, Retryable: false));
                yield break;
            }

            var toRemove = history.Reverse().TakeWhile(m => m.Role != ChatRole.User).Count();
            for (var i = 0; i < toRemove; i++)
                await _store.RemoveLastMessageAsync(conversationId, CancellationToken.None).ConfigureAwait(false);

            await foreach (var chatEvent in RunTurnAsync(conversationId, mode, ct).ConfigureAwait(false))
                yield return chatEvent;
        }
        finally
        {
            End(conversationId);
        }
    }

    /// <summary>
    /// 編輯後重送（FT-04，fx-batch5 D1～D4）：移除第 <paramref name="userMessageIndex"/> 則使用者訊息（從 0 起算）和之後的所有訊息，
    /// 再用 <paramref name="userText"/> 照一般送出的流程送出；標題不變。
    /// </summary>
    public async IAsyncEnumerable<ChatEvent> EditAndResendAsync(
        string conversationId, int userMessageIndex, string userText,
        [EnumeratorCancellation] CancellationToken ct = default, ChatMode mode = ChatMode.Workbench)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userText);
        Begin(conversationId);
        try
        {
            await EnsureCanAdvanceAsync(conversationId, ct).ConfigureAwait(false);

            // 沒有可用的模型時，不要先把使用者訊息和之後的回答刪掉（照 RegenerateAsync）
            if (ResolveModel() is null)
            {
                yield return new Failed(new ChatFailure(ChatFailureKind.ModelNotConfigured, NoModelMessage, Retryable: false));
                yield break;
            }

            var history = await _store.GetMessagesAsync(conversationId, ct).ConfigureAwait(false);
            var userMessages = history.Where(m => m.Role == ChatRole.User).ToList();
            if (userMessageIndex < 0 || userMessageIndex >= userMessages.Count)
                throw new InvalidOperationException("找不到要編輯的訊息。");
            var target = userMessages[userMessageIndex];

            // 截斷不受取消影響：要嘛全部移除、要嘛不動（同一個交易）
            await _store.TruncateFromAsync(conversationId, target.Id, CancellationToken.None).ConfigureAwait(false);

            await foreach (var chatEvent in SendBodyAsync(conversationId, userText, mode, null, retitle: false, ct).ConfigureAwait(false))
                yield return chatEvent;
        }
        finally
        {
            End(conversationId);
        }
    }

    /// <summary>
    /// 支線（M36 E13）：上一層有進行中的下一層時，這則對話不能前進（送出、重試、重新產生）；這則本身是支線、已經結束時也不能送。
    /// 上一層一變，進行中支線的前綴就和存檔不一致（thinking 簽章會 400）。
    /// </summary>
    private async Task EnsureCanAdvanceAsync(string conversationId, CancellationToken ct)
    {
        if (await HasActiveChildAsync(conversationId, ct).ConfigureAwait(false))
            throw new InvalidOperationException(BranchMessages.ActiveChildMessage);
        if (await _branches.GetAsync(conversationId, ct).ConfigureAwait(false) is { Status: not BranchStatus.Active })
            throw new InvalidOperationException(BranchMessages.FinishedBranchMessage);
    }

    /// <summary>這則對話有沒有進行中的下一層支線（最多一條）。</summary>
    private async Task<bool> HasActiveChildAsync(string conversationId, CancellationToken ct) =>
        (await _branches.ListChildrenAsync(conversationId, ct).ConfigureAwait(false)).Any(c => c.Status == BranchStatus.Active);

    /// <summary>
    /// 支線的歷史（4.3 第 1 點）：由上而下（主線在前）的每一層。主線用它的訊息與整理狀態；中間的支線與支線自己用它的訊息、沒有整理狀態。
    /// </summary>
    private async Task<IReadOnlyList<BranchHistoryLayer>> BranchLayersAsync(Branch branch, CancellationToken ct)
    {
        // 由自己往上走到第一層支線（上一層是主線時 GetAsync 回 null）
        var chain = new List<Branch>();
        Branch? current = branch;
        while (current is not null)
        {
            chain.Add(current);
            current = await _branches.GetAsync(current.ParentId, ct).ConfigureAwait(false);
        }

        var layers = new List<BranchHistoryLayer>
        {
            new(await _store.GetMessagesAsync(branch.RootId, ct).ConfigureAwait(false),
                await _store.GetCompactionStateAsync(branch.RootId, ct).ConfigureAwait(false)),
        };
        for (var i = chain.Count - 1; i >= 0; i--)
            layers.Add(new BranchHistoryLayer(await _store.GetMessagesAsync(chain[i].ConversationId, ct).ConfigureAwait(false), CompactionState.Empty));
        return layers;
    }

    /// <summary>
    /// 組出近況清單的區塊（M26）。沒有可用的對話時回 null。取消照常往外丟；其他例外記 log 後回 null，訊息照送。
    /// </summary>
    private async Task<ContextBlock?> BuildRecentDigestAsync(string conversationId, CancellationToken ct)
    {
        try
        {
            var recent = await _store.ListAsync(RecentConversationDigest.MaxConversations + 2, ct).ConfigureAwait(false);
            var sources = new List<(Conversation Conversation, IReadOnlyList<ChatMessage> Messages)>();
            foreach (var conversation in recent.Where(c => c.Id != conversationId))
                sources.Add((conversation, await _store.GetMessagesAsync(conversation.Id, ct).ConfigureAwait(false)));

            var digest = RecentConversationDigest.Build(sources, _time.GetUtcNow());
            return digest is null ? null : new ContextBlock(ContextKind.RecentConversations, "recent_conversations", "", digest, true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "組合近況清單失敗，這則訊息不帶近況清單");
            return null;
        }
    }

    /// <summary>
    /// 研究本的錨（計畫 4.8）。目前的「目標＋已決定」和送出的較早訊息裡最後一次附的不同才附在 <paramref name="turnSuffix"/> 後面。
    /// 整本研究本（<c>&lt;note&gt;</c>）只在摘要整理之後、送出的訊息裡都沒有錨的時候附，而且不超過 <see cref="ContextNoteLimits.AnchorFullNoteMaxChars"/>。
    /// 沒有研究本或讀取失敗（只記 log）時原樣回傳。
    /// </summary>
    private async Task<string?> AppendContextNoteAnchorAsync(
        string conversationId, string? turnSuffix, IReadOnlyList<ChatMessage> requestMessages, CompactionState compaction, CancellationToken ct)
    {
        try
        {
            var note = await _contextNotes.GetByConversationAsync(conversationId, ct).ConfigureAwait(false);
            if (note is null)
                return turnSuffix;
            var revision = await _contextNotes.GetRevisionAsync(note.Id, note.CurrentVersion, ct).ConfigureAwait(false);
            if (revision is null)
                return turnSuffix;

            // 送出的較早訊息（套用整理之後）：摘要整理之後原本的錨可能已經不在裡面
            var sent = requestMessages.Take(requestMessages.Count - 1).Select(m => m.TurnSuffix).ToList();
            var core = ContextNoteAnchor.Core(note.Goal, ContextNoteDocument.Parse(revision.Content));
            if (core == ContextNoteAnchor.LastCoreIn(sent))
                return turnSuffix;

            var fullNote = compaction.SummaryUptoSeq is not null && !ContextNoteAnchor.AnyIn(sent) && revision.Content.Length <= ContextNoteLimits.AnchorFullNoteMaxChars
                ? revision.Content
                : null;
            var anchor = ContextNoteAnchor.Wrap(core, fullNote);
            return turnSuffix is null ? anchor : turnSuffix + "\n\n" + anchor;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 只記例外的型別，不記研究本的內容
            _logger.LogWarning("讀取研究本失敗（{Type}），這一次不附研究本的錨", ex.GetType().Name);
            return turnSuffix;
        }
    }

    private async IAsyncEnumerable<ChatEvent> RunTurnAsync(
        string conversationId, ChatMode mode, [EnumeratorCancellation] CancellationToken ct, ConversationRunOptions? options = null)
    {
        var model = ResolveModel();
        if (model is null)
        {
            yield return new Failed(new ChatFailure(ChatFailureKind.ModelNotConfigured, NoModelMessage, Retryable: false));
            yield break;
        }

        // 支線（M36 4.3）：是支線時請求的歷史是上一層（與上上層）接上自己的；用量記在主線（D8）。不是支線時下面都照舊
        var branch = await _branches.GetAsync(conversationId, ct).ConfigureAwait(false);
        var usageId = branch?.RootId ?? conversationId;
        var purpose = branch is null ? UsagePurpose.Chat : UsagePurpose.Branch;

        // 模型設定的「使用工具」關掉時，請求完全不帶工具定義，也不記快照。
        // 其他情況送的是這則對話的工具快照（M15 D1），不依模式過濾：切換模式改變工具清單會讓整個快取失效（M5 的 Q1），模式在執行時檢查
        var offered = model.Model.ToolsEnabled ? await ResolveToolSnapshotAsync(conversationId, ct).ConfigureAwait(false) : [];
        // 工具定義的大小（估算）：每次請求都一樣，算一次。用量紀錄與使用習慣提示用（M23）
        var toolDefinitionTokens = offered.Count > 0 ? ContextEstimator.EstimateText(ToolSnapshotJson.Serialize(offered)) : 0;

        // 小精靈的輸出上限較低；thinking 參數不因模式改變（改了訊息快取會失效，M5 的 Q4）
        int? maxOutputTokens = mode == ChatMode.Sprite ? Math.Min(model.Model.MaxOutputTokens, _promptOptions.SpriteMaxOutputTokens) : null;

        var contextRetried = false;   // 超過上限後已經整理並重送過一次（成功拿到回應後重設）
        var repeatedFailure = new RepeatedToolFailure();   // L2：同一個工具、相同參數連續失敗的次數

        for (var iteration = 1; iteration <= _options.MaxIterations; iteration++)
        {
            // 每一輪重新取得對話目前的範圍（使用者加入的檔案與資料夾）。需要範圍的工具定義一律照送，不因為有沒有範圍而增減：
            // 工具清單變了，Anthropic 的 thinking 區塊（簽章綁定 tools）就失效、整個請求 400；沒有範圍時執行會回「沒有加入任何檔案或資料夾」
            var scope = _scopeFactory.Create(await _contextStore.GetAsync(conversationId, ct).ConfigureAwait(false));
            var memoryEnabled = _catalog.Current.Memory.Enabled;
            // 記憶工具也一律照送（同上：開關改變不能讓工具清單改變）；記憶關閉時執行會被擋下
            var context = new ToolContext(conversationId, mode, _time, scope, ContextWindowTokens: model.Model.ContextWindow, Unattended: options?.Run is not null);

            var history = await _store.GetMessagesAsync(conversationId, ct).ConfigureAwait(false);
            // 支線：由上而下（主線在前）每一層的訊息。主線套用它的整理狀態，支線本身沒有（4.3 第 1 點）
            IReadOnlyList<BranchHistoryLayer>? layers = branch is null ? null : await BranchLayersAsync(branch, ct).ConfigureAwait(false);
            // 網址來源與外部內容警告看的歷史：支線看合併後的（主線使用者給的網址，在支線裡也算看過）
            IReadOnlyList<ChatMessage> visible = layers is null ? history : layers.SelectMany(layer => layer.Messages).ToList();

            // ---- 上下文整理（M22）：估算超過上限的 80% 先清舊工具結果，仍超過 70% 再做 LLM 摘要。只影響送出的內容，存檔不變 ----
            // 支線不做（C4）：支線的前綴要和上一層相同，整理會讓它不同
            var compaction = layers is null ? await _store.GetCompactionStateAsync(conversationId, ct).ConfigureAwait(false) : CompactionState.Empty;
            if (layers is null && model.Model.ContextWindow > 0)
            {
                var window = model.Model.ContextWindow;
                var overhead = ContextEstimator.EstimateText(await _store.GetSystemPromptAsync(conversationId, ct).ConfigureAwait(false))
                               + (offered.Count > 0 ? ContextEstimator.EstimateText(ToolSnapshotJson.Serialize(offered)) : 0);
                var estimate = ContextEstimator.Estimate(CompactionApplier.Apply(history, compaction), compaction, overhead);
                if (estimate > window * CompactAtRatio)
                {
                    var boundary = CompactionApplier.ToolResultsBoundary(history);
                    if (boundary > (compaction.ToolResultsUptoSeq ?? 0))
                    {
                        await foreach (var compactionEvent in CompactToolResultsAsync(conversationId, boundary, model, ct).ConfigureAwait(false))
                            yield return compactionEvent;
                        compaction = await _store.GetCompactionStateAsync(conversationId, ct).ConfigureAwait(false);
                        estimate = ContextEstimator.Estimate(CompactionApplier.Apply(history, compaction), compaction, overhead);
                    }

                    if (estimate > window * SummaryAtRatio)
                    {
                        var outcome = new CompactionOutcome();
                        await foreach (var compactionEvent in CompactSummaryAsync(conversationId, model, history, compaction, outcome, mode, ct).ConfigureAwait(false))
                            yield return compactionEvent;
                        if (outcome.Completed)
                            compaction = await _store.GetCompactionStateAsync(conversationId, ct).ConfigureAwait(false);
                    }
                }
            }

            var requestMessages = BuildRequestMessages(layers is null ? CompactionApplier.Apply(history, compaction) : BranchHistory.Combine(layers));
            if (requestMessages.Count == 0 || requestMessages[^1].Role is not (ChatRole.User or ChatRole.Tool))
                throw new InvalidOperationException("最後一則訊息必須是使用者訊息或工具結果才能要求回應。");

            // 每次呼叫供應商前重組：兩次請求之間設定或記憶可能被改了（同一輪模型剛存的記憶，下一次呼叫就帶上）
            var memory = await LoadMemoryAsync(ct).ConfigureAwait(false);
            var skills = await LoadSkillsAsync(offered, ct).ConfigureAwait(false);
            var prompt = _composer.Compose(new PromptContext(mode, _catalog.Current.Persona, memory, options?.Run, _catalog.Current.Memory.RecentConversations, skills));

            // system 在一則對話內固定：第一次送出時記下來，之後都送它。記憶、人設、記憶開關在中途改變時，
            // 不改 system，而是把最新的完整內容附在這一則訊息後面（SystemPromptUpdate）——thinking 簽章綁定 system，改了會 400
            var system = await _store.GetSystemPromptAsync(conversationId, CancellationToken.None).ConfigureAwait(false);
            if (system is null && prompt.System is not null)
            {
                await _store.SetSystemPromptAsync(conversationId, prompt.System, CancellationToken.None).ConfigureAwait(false);
                system = prompt.System;
            }
            system ??= prompt.System;

            var turnSuffix = prompt.TurnSuffix;
            var earlier = requestMessages.Take(requestMessages.Count - 1).Select(m => m.TurnSuffix);
            var announced = SystemPromptUpdate.LastIn(earlier) ?? system;   // 模型目前看到的最新版本
            if (prompt.System is not null && prompt.System != announced)
                turnSuffix = turnSuffix is null ? SystemPromptUpdate.Wrap(prompt.System) : turnSuffix + "\n\n" + SystemPromptUpdate.Wrap(prompt.System);

            // 研究本的錨（計畫 4.8）：工作台、非排程、這則對話有研究本時才看；目標或已決定變了才附（和 SystemPromptUpdate 同樣只往後加）
            if (mode == ChatMode.Workbench && options?.Run is null)
                turnSuffix = await AppendContextNoteAnchorAsync(conversationId, turnSuffix, requestMessages, compaction, ct).ConfigureAwait(false);

            // 這一次的指示跟著這一則（請求的最後一則）存起來，之後每次請求都原樣帶上：歷史只往後加，thinking 簽章才不會失效。
            // 它還是最後一則，所以重試或重新產生時可以直接改成這次的內容
            var last = requestMessages[^1];
            if (last.TurnSuffix != turnSuffix)
            {
                await _store.SetTurnSuffixAsync(conversationId, last.Id, turnSuffix, CancellationToken.None).ConfigureAwait(false);
                requestMessages = [.. requestMessages.Take(requestMessages.Count - 1), last with { TurnSuffix = turnSuffix }];
            }

            var request = new ChatRequest(model, requestMessages, offered.Count > 0 ? offered : null, system, turnSuffix, maxOutputTokens);
            Completed? completed = null;
            var failed = false;

            Failed? tooLong = null;

            await foreach (var chatEvent in StreamOnceAsync(conversationId, request, model, mode, toolDefinitionTokens, usageId, purpose, ct).ConfigureAwait(false))
            {
                // 支線超過上限：不整理，直接回失敗（C4）
                if (branch is not null && chatEvent is Failed { Failure.Kind: ChatFailureKind.ContextTooLong } branchTooLong)
                {
                    yield return new Failed(branchTooLong.Failure with { Message = BranchMessages.BranchTooLongMessage });
                    yield break;
                }
                // 超過上限：先不轉發，下面整理後重送一次（還是失敗才回報）
                if (chatEvent is Failed { Failure.Kind: ChatFailureKind.ContextTooLong } overLimit && !contextRetried)
                {
                    tooLong = overLimit;
                    continue;
                }
                if (chatEvent is Completed c) completed = c;
                if (chatEvent is Failed) failed = true;
                // 整理後重送仍然超過上限：請使用者開新對話
                yield return chatEvent is Failed { Failure.Kind: ChatFailureKind.ContextTooLong } again
                    ? new Failed(again.Failure with { Message = ContextTooLongMessage })
                    : chatEvent;
            }

            if (tooLong is not null)
            {
                contextRetried = true;
                var outcome = new CompactionOutcome();
                var latest = await _store.GetCompactionStateAsync(conversationId, ct).ConfigureAwait(false);
                await foreach (var compactionEvent in CompactSummaryAsync(conversationId, model, history, latest, outcome, mode, ct).ConfigureAwait(false))
                    yield return compactionEvent;
                if (outcome.Completed)
                {
                    iteration--;   // 不算一次迴圈，用整理後的歷史再送一次
                    continue;
                }
                yield return new Failed(tooLong.Failure with { Message = ContextTooLongMessage });
                yield break;
            }

            if (completed is not null)
                contextRetried = false;

            var uses = completed?.Message.Content.OfType<ToolUseBlock>().ToList() ?? [];
            if (failed || completed is null || uses.Count == 0 || completed.Reason != StopReason.ToolUse)
                yield break;

            // ---- 依序處理每個工具呼叫（Q4：不平行，每個各自走權限確認）----
            var results = new List<ToolResultBlock>();
            // 這一輪已經處理過的工具名稱（不論成功、失敗、被擋或被拒）：外部內容警告用（M31 設計 3）。
            // 「沒有這個工具」與「找不到」的呼叫不算：沒有執行任何東西，也沒有讀到外部內容
            var executedNames = new List<string>();
            var stopped = false;
            foreach (var use in uses)
            {
                // 快照裡沒有的名稱：模型憑空叫的，照舊回「沒有這個工具」
                if (!offered.Any(d => d.Name == use.Name))
                {
                    var unknown = new ToolResultBlock(use.Id, $"沒有這個工具：{use.Name}", true, use.Name, null, "沒有這個工具", 0, ToolApproval.NotRequired);
                    yield return new ToolCallStarted(use.Id, use.Name, use.Name, ToolPermission.ReadOnly, null, use.InputJson);
                    yield return new ToolCallCompleted(use.Id, unknown);
                    results.Add(unknown);
                    continue;
                }

                // 在快照裡、但現在找不到（程式更新後拿掉了）：回錯誤，不執行（M15 D4）
                var tool = _toolCatalog.Find(use.Name);
                if (tool is null)
                {
                    var unavailable = new ToolResultBlock(use.Id, UnavailableMessage, true, use.Name, null, "無法使用", 0, ToolApproval.NotRequired);
                    yield return new ToolCallStarted(use.Id, use.Name, use.Name, ToolPermission.ReadOnly, null, use.InputJson);
                    yield return new ToolCallCompleted(use.Id, unavailable);
                    results.Add(unavailable);
                    continue;
                }

                var descriptor = tool.Descriptor;
                var preview = tool.Preview(use.InputJson, context);
                executedNames.Add(use.Name);

                // 預設關閉的工具（M31 D14）：設定關掉後立即生效，已經開著的對話也不能再用；不詢問、不執行
                if (!stopped && descriptor.OptInWarning is not null && !_catalog.Current.Tools.Enabled.Contains(descriptor.Name, StringComparer.Ordinal))
                {
                    var optInOff = new ToolResultBlock(use.Id, OptInOffMessage, true, descriptor.DisplayName, preview.Target, "已關閉", 0, ToolApproval.NotRequired);
                    yield return new ToolCallStarted(use.Id, descriptor.Name, descriptor.DisplayName, descriptor.Permission, preview.Target, use.InputJson);
                    yield return new ToolCallCompleted(use.Id, optInOff);
                    results.Add(optInOff);
                    continue;
                }

                if (!stopped && descriptor.RequiresMemory && !memoryEnabled)
                {
                    // 定義有送（為了簽章），但使用者把長期記憶關掉了：不詢問權限、不執行
                    var memoryOff = new ToolResultBlock(use.Id, MemoryOffMessage, true, descriptor.DisplayName, preview.Target, "長期記憶已關閉", 0, ToolApproval.NotRequired);
                    yield return new ToolCallStarted(use.Id, descriptor.Name, descriptor.DisplayName, descriptor.Permission, preview.Target, use.InputJson);
                    yield return new ToolCallCompleted(use.Id, memoryOff);
                    results.Add(memoryOff);
                    continue;
                }

                if (!stopped && !descriptor.Modes.Allows(mode))
                {
                    // 定義有送（為了快取），但這個模式不能執行：不詢問權限、不執行
                    var wrongMode = new ToolResultBlock(use.Id, WrongModeMessage, true, descriptor.DisplayName, preview.Target, "目前模式不能用", 0, ToolApproval.NotRequired);
                    yield return new ToolCallStarted(use.Id, descriptor.Name, descriptor.DisplayName, descriptor.Permission, preview.Target, use.InputJson);
                    yield return new ToolCallCompleted(use.Id, wrongMode);
                    results.Add(wrongMode);
                    continue;
                }

                // 工具自己擋掉的（M31 D11，例如被擋的指令）：不詢問、不執行，直接把原因回給模型
                if (!stopped && preview.Rejection is { } rejection)
                {
                    var rejected = new ToolResultBlock(use.Id, rejection, true, descriptor.DisplayName, preview.Target, "已擋下", 0, ToolApproval.NotRequired);
                    yield return new ToolCallStarted(use.Id, descriptor.Name, descriptor.DisplayName, descriptor.Permission, preview.Target, use.InputJson);
                    yield return new ToolCallCompleted(use.Id, rejected);
                    results.Add(rejected);
                    continue;
                }

                if (stopped)
                {
                    // 前一個呼叫被使用者停止：後面還沒開始的也補「已停止」，否則 tool_use 缺結果，下次送出會被 API 拒絕
                    results.Add(StoppedResult(use, descriptor, preview, ToolApproval.NotRequired));
                    continue;
                }

                yield return new ToolCallStarted(use.Id, descriptor.Name, descriptor.DisplayName, descriptor.Permission, preview.Target, use.InputJson);

                // ---- 網址來源（M17 D4）：沒出現過的網站與搜尋引擎一定詢問，不看「永遠允許」與「本次對話都允許」----
                var urlCheck = UrlCheck.Known;
                if (preview.Url is { } url)
                {
                    var provenance = UrlProvenance.From(visible, results);
                    urlCheck = NetworkUrlPolicy.Check(url, provenance, origin => _memory.IsSiteApproved(conversationId, origin));
                }
                var mustAsk = urlCheck != UrlCheck.Known;

                // ---- 權限 ----
                // AlwaysAsk（建立排程，M24）：不看「永遠允許」與「本次對話都允許」，一定詢問
                var approval = ToolApproval.NotRequired;
                var denied = false;
                string? amendedArguments = null;
                if (descriptor.Permission != ToolPermission.ReadOnly || mustAsk || descriptor.AlwaysAsk)
                {
                    if (!mustAsk && !descriptor.AlwaysAsk && IsAlwaysAllowed(descriptor))
                    {
                        // 設定頁的「永遠允許」：不詢問，也不記在對話裡（設定立即生效，M15 D5）
                        approval = ToolApproval.AllowedAlways;
                    }
                    else if (!mustAsk && !descriptor.AlwaysAsk && _memory.IsAllowed(conversationId, descriptor))
                    {
                        approval = ToolApproval.AllowedForConversation;
                    }
                    else
                    {
                        // 外部內容警告（M31 D12）放在網址警告之後；這則對話讀過網頁或外部工具的內容時才加
                        var externalWarning = descriptor.WarnsAfterExternalContent
                            && ExternalContentProvenance.Seen(visible, executedNames, name => _toolCatalog.Find(name)?.Descriptor.Group.StartsWith("mcp:", StringComparison.Ordinal) == true);
                        var warnings = new List<string>();
                        if (mustAsk)
                            warnings.Add(NetworkUrlPolicy.Warning(urlCheck, preview.Url!));
                        if (externalWarning)
                            warnings.Add(ExternalContentProvenance.Warning);
                        // 工具自己的警告（例如收件人不在自己的網域）接在最後
                        if (preview.Warnings is { } toolWarnings)
                            warnings.AddRange(toolWarnings);
                        var approvalRequest = new ToolApprovalRequest(use.Id, descriptor.Name, descriptor.DisplayName, descriptor.Permission, preview, use.InputJson)
                        {
                            Warnings = warnings,
                            AllowRemember = urlCheck != UrlCheck.SearchEngine && !descriptor.AlwaysAsk,
                            ConversationId = conversationId,
                        };
                        // 排程授權範圍內（M24）：不詢問、也不發 ApprovalRequired（介面會顯示確認按鈕）
                        ApprovalAnswer? answer = _approvals.AutoAnswer(approvalRequest);
                        if (answer is null)
                        {
                            yield return new ApprovalRequired(approvalRequest);

                            try
                            {
                                answer = await _approvals.RequestAnswerAsync(approvalRequest, ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                stopped = true;
                            }
                        }

                        if (stopped)
                        {
                            var cancelledResult = StoppedResult(use, descriptor, preview, ToolApproval.NotRequired);
                            results.Add(cancelledResult);
                            yield return new ToolCallCompleted(use.Id, cancelledResult);
                            continue;
                        }

                        amendedArguments = answer?.AmendedArgumentsJson;
                        switch (answer?.Decision)
                        {
                            case ApprovalDecision.AllowBySchedule:
                                // 排程授權範圍內（M24 4.3）：由 RoutingToolApprovalService 決定，不記在對話裡
                                approval = ToolApproval.AllowedBySchedule;
                                break;
                            case ApprovalDecision.AllowForConversation when urlCheck == UrlCheck.SearchEngine || descriptor.AlwaysAsk:
                                // 搜尋引擎網址與一定詢問的工具（建立排程）不能「本次對話都允許」：當成允許一次，什麼都不記
                                approval = ToolApproval.AllowedOnce;
                                if (urlCheck == UrlCheck.UnknownSite)
                                    _memory.ApproveSite(conversationId, WebOrigin.Of(preview.Url!));
                                break;
                            case ApprovalDecision.AllowForConversation:
                                _memory.Allow(conversationId, descriptor);   // Destructive 不會被記住；MCP 工具依名稱記住（M16 D13）
                                approval = descriptor.Permission == ToolPermission.Destructive ? ToolApproval.AllowedOnce : ToolApproval.AllowedForConversation;
                                if (urlCheck == UrlCheck.UnknownSite)
                                    _memory.ApproveSite(conversationId, WebOrigin.Of(preview.Url!));
                                break;
                            case ApprovalDecision.AllowOnce:
                                approval = ToolApproval.AllowedOnce;
                                if (urlCheck == UrlCheck.UnknownSite)
                                    _memory.ApproveSite(conversationId, WebOrigin.Of(preview.Url!));
                                break;
                            default:
                                approval = ToolApproval.Denied;
                                denied = true;
                                break;
                        }
                    }
                }

                // ---- 執行 ----
                ToolResultBlock block;
                if (denied)
                {
                    // 問題卡按「略過」也是拒絕，但給模型的說法不同（fx-batch5 D8）
                    block = preview.Question is not null
                        ? new ToolResultBlock(use.Id, QuestionSkippedMessage, true, descriptor.DisplayName, preview.Target, "已略過", 0, ToolApproval.Denied)
                        : new ToolResultBlock(use.Id, DeniedMessage, true, descriptor.DisplayName, preview.Target, "你已拒絕", 0, ToolApproval.Denied);
                }
                else
                {
                    var started = _time.GetTimestamp();
                    ToolResult toolResult;

                    // 工具執行中轉發進度（M19 D12）。等待工具時不能在 try 裡 yield，所以迴圈放在 try 外面；
                    // 工具結束後不再發剩下的進度。取消、逾時、例外仍由下面的 ToolExecutor 與 catch 處理
                    var progress = new ToolProgressSink();
                    using var toolCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    // 執行用的參數：使用者在確認卡改過的優先（M24）；建立排程的工具沒有修改時，拿掉模型自己填的授權（不可信）。
                    // 存檔的 tool_use 仍是模型原本的參數，不改
                    // 問題卡（FT-09）同理：回答只能由確認卡帶回，模型自己填的 answers 拿掉
                    var runArguments = amendedArguments
                        ?? (preview.Schedule is not null ? ScheduleToolFields.RemoveGrantedPermissions(use.InputJson)
                            : preview.Question is not null ? UserQuestionFields.RemoveAnswers(use.InputJson)
                            : use.InputJson);
                    var running = ToolExecutor.RunAsync(tool, runArguments, context with { Progress = progress }, _options.MaxResultChars, _logger, toolCts.Token);
                    try
                    {
                        var ready = progress.WaitToReadAsync(ct).AsTask();
                        while (!running.IsCompleted && !ct.IsCancellationRequested)
                        {
                            await Task.WhenAny(running, ready).ConfigureAwait(false);
                            if (running.IsCompleted)
                                break;
                            while (progress.TryRead(out var text))
                            {
                                if (NormalizeProgress(text) is { } shown)
                                    yield return new ToolCallProgress(use.Id, shown);
                            }
                            ready = progress.WaitToReadAsync(ct).AsTask();
                        }
                    }
                    finally
                    {
                        progress.Complete();
                        // 迭代器在工具執行中被釋放（呼叫端放棄列舉）時，不讓工具繼續跑下去
                        if (!running.IsCompleted)
                            toolCts.Cancel();
                    }

                    try
                    {
                        toolResult = await running.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        stopped = true;
                        toolResult = ToolResult.Error(StoppedMessage, "已停止");
                    }

                    var images = await SaveToolImagesAsync(toolResult).ConfigureAwait(false);
                    var imageFiles = toolResult.ImageFiles.Count > 0 ? toolResult.ImageFiles : null;
                    block = new ToolResultBlock(use.Id, toolResult.Content, toolResult.IsError, descriptor.DisplayName,
                        preview.Target, toolResult.Summary, ToolExecutor.ElapsedMilliseconds(started, _time), approval, images, imageFiles);
                }

                results.Add(block);
                yield return new ToolCallCompleted(use.Id, block);
            }

            // 先存結果再決定要不要往下：每個 tool_use 都必須有結果，存檔不受取消影響
            await _store.AppendMessageAsync(conversationId,
                new ChatMessage(ChatMessage.NewId(), ChatRole.Tool, results, _time.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);

            if (stopped)
                throw new OperationCanceledException(ct);

            // L2：一輪只有一個工具呼叫，而且失敗；和上一輪是同一個工具、相同參數就累加，否則歸零。結果已經存好，可以直接重試
            var single = uses.Count == 1 ? results[0] : null;
            if (single is { IsError: true } && single.Approval != ToolApproval.Denied)   // 使用者自己按的「拒絕」不算工具故障
                repeatedFailure.Record(uses[0].Name, NormalizeArguments(uses[0].InputJson));
            else
                repeatedFailure.Reset();

            if (repeatedFailure.Count >= RepeatedToolFailureLimit && single is not null)
            {
                _logger.LogInformation("工具 {Tool} 連續失敗 {Count} 次，提早停止", uses[0].Name, repeatedFailure.Count);
                yield return new Failed(new ChatFailure(ChatFailureKind.ToolRepeatedFailure,
                    $"「{single.DisplayName}」連續 {RepeatedToolFailureLimit} 次失敗，先停下來了。最後一次的錯誤：{single.Summary ?? single.Content}。可以補充說明後再試。",
                    Retryable: true));
                yield break;
            }
        }

        yield return new Failed(new ChatFailure(ChatFailureKind.ToolLoopLimit,
            $"已經連續使用工具 {_options.MaxIterations} 輪，先停下來了。已完成的步驟都保留，按「繼續」接著做。", Retryable: true));
    }

    /// <summary>手動整理（M22）：直接做第二層（LLM 摘要），不看門檻。沒有東西可整理時不發任何事件。</summary>
    public async IAsyncEnumerable<ChatEvent> CompactAsync(string conversationId, [EnumeratorCancellation] CancellationToken ct = default)
    {
        Begin(conversationId);
        try
        {
            // 支線（M36 4.3）：上一層有進行中的支線時不能整理（上一層一變，支線的前綴就對不上）；支線本身不做整理（C4）
            if (await HasActiveChildAsync(conversationId, ct).ConfigureAwait(false))
            {
                yield return new CompactionFailed(CompactionKind.Summary, new ChatFailure(ChatFailureKind.Unknown, BranchMessages.ActiveChildMessage, Retryable: false));
                yield break;
            }
            if (await _branches.GetAsync(conversationId, ct).ConfigureAwait(false) is not null)
            {
                yield return new CompactionFailed(CompactionKind.Summary, new ChatFailure(ChatFailureKind.Unknown, BranchMessages.BranchCompactMessage, Retryable: false));
                yield break;
            }

            var model = ResolveModel();
            if (model is null)
            {
                yield return new CompactionFailed(CompactionKind.Summary, new ChatFailure(ChatFailureKind.ModelNotConfigured, NoModelMessage, Retryable: false));
                yield break;
            }

            var history = await _store.GetMessagesAsync(conversationId, ct).ConfigureAwait(false);
            var state = await _store.GetCompactionStateAsync(conversationId, ct).ConfigureAwait(false);
            await foreach (var compactionEvent in CompactSummaryAsync(conversationId, model, history, state, new CompactionOutcome(), ChatMode.Workbench, ct).ConfigureAwait(false))
                yield return compactionEvent;
        }
        finally
        {
            End(conversationId);
        }
    }

    private sealed class CompactionOutcome
    {
        public bool Completed { get; set; }
    }

    /// <summary>第一層：不呼叫模型，只記下邊界。</summary>
    private async IAsyncEnumerable<ChatEvent> CompactToolResultsAsync(
        string conversationId, int boundary, ResolvedModel model, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return new CompactionStarted(CompactionKind.ToolResults);
        await _store.AddCompactionAsync(conversationId,
            new CompactionRecord(CompactionRecord.NewId(), CompactionKind.ToolResults, boundary, null, model.Model.ModelId, _time.GetUtcNow()),
            CancellationToken.None).ConfigureAwait(false);
        yield return new CompactionCompleted(CompactionKind.ToolResults, boundary);
    }

    /// <summary>
    /// 第二層：用同一個模型（不帶工具、不要求 thinking、輸出上限 <see cref="SummaryMaxOutputTokens"/>）把邊界之前的內容整理成摘要並存檔。
    /// 刻意不改用便宜的模型：同一個模型才吃得到前文的快取，換模型反而要全價重送（M23 L6）。
    /// 邊界沒有比上次往前（沒有新的東西可整理）時什麼都不做。失敗不存任何東西，發 <see cref="CompactionFailed"/>。
    /// 摘要那次呼叫的用量以 <see cref="UsageEvent"/> 轉發，並存進整理紀錄與 <see cref="CompactionCompleted.Usage"/>。
    /// </summary>
    private async IAsyncEnumerable<ChatEvent> CompactSummaryAsync(
        string conversationId, ResolvedModel model, IReadOnlyList<ChatMessage> history, CompactionState state,
        CompactionOutcome outcome, ChatMode mode, [EnumeratorCancellation] CancellationToken ct)
    {
        var boundary = CompactionApplier.SummaryBoundary(history);
        if (boundary <= (state.SummaryUptoSeq ?? 0))
            yield break;

        yield return new CompactionStarted(CompactionKind.Summary);

        var input = CompactionApplier.BuildSummaryInput(history, state, boundary);
        var summaryModel = new ResolvedModel(model.Model with { ShowThinking = false }, model.Connection);
        var request = new ChatRequest(summaryModel, input, null, null, null, Math.Min(SummaryMaxOutputTokens, model.Model.MaxOutputTokens));

        Completed? completed = null;
        ChatFailure? failure = null;
        TokenUsage? lastUsage = null;
        var tally = new CallUsage();
        try
        {
            await foreach (var chatEvent in _provider.StreamAsync(request, ct).ConfigureAwait(false))
            {
                if (chatEvent is not Failed)
                    tally.Observe(chatEvent);
                switch (chatEvent)
                {
                    case UsageEvent usage:
                        lastUsage = usage.Tokens;
                        yield return usage;
                        break;
                    case Completed c:
                        completed = c;
                        break;
                    case Failed f:
                        failure = DecorateFailure(f.Failure, model);
                        break;
                    // 文字與思考不轉發：摘要不是一則助理回應，不能出現在畫面上
                }
            }
        }
        finally
        {
            // 摘要那次呼叫的用量（完成、失敗、停止都記）。不能用 catch：這裡有 yield，只能用 finally
            await RecordCallAsync(conversationId, UsagePurpose.Compaction, mode, model, request, 0, tally, completed).ConfigureAwait(false);
        }

        var summary = completed is null
            ? ""
            : string.Concat(completed.Message.Content.OfType<TextBlock>().Select(t => t.Text)).Trim();
        if (failure is null && summary.Length == 0)
            failure = new ChatFailure(ChatFailureKind.Unknown, EmptySummaryMessage, Retryable: true);
        if (failure is not null)
        {
            _logger.LogWarning("對話整理失敗：{Kind}", failure.Kind);
            yield return new CompactionFailed(CompactionKind.Summary, failure);
            yield break;
        }

        var usageToStore = completed!.Message.Usage ?? lastUsage;
        await _store.AddCompactionAsync(conversationId,
            new CompactionRecord(CompactionRecord.NewId(), CompactionKind.Summary, boundary, summary, model.Model.ModelId, _time.GetUtcNow(), usageToStore),
            CancellationToken.None).ConfigureAwait(false);
        outcome.Completed = true;
        yield return new CompactionCompleted(CompactionKind.Summary, boundary, usageToStore);
    }

    /// <summary>
    /// 把工具回傳的圖片存進附件資料夾（M18 D12）：最多前 <see cref="BrowserLimits.MaxScreenshotImages"/> 張、超過
    /// <see cref="BrowserLimits.MaxScreenshotBytes"/> 的略過、存檔失敗的略過；沒有附件儲存時整批丟棄。沒有可記的圖片回 null。
    /// </summary>
    private async Task<IReadOnlyList<ImageBlock>?> SaveToolImagesAsync(ToolResult toolResult)
    {
        if (_attachments is null || toolResult.Images.Count == 0)
            return null;

        var saved = new List<ImageBlock>();
        foreach (var image in toolResult.Images.Take(BrowserLimits.MaxScreenshotImages))
        {
            if (image.Data.LongLength > BrowserLimits.MaxScreenshotBytes)
                continue;
            try
            {
                var fileName = await _attachments.SaveAsync(image.Data, image.MediaType, CancellationToken.None).ConfigureAwait(false);
                saved.Add(new ImageBlock(fileName, image.MediaType, image.DisplayName));
            }
            catch (Exception ex)
            {
                // 不記內容；少一張圖不該讓整個工具結果失敗
                _logger.LogWarning(ex, "工具結果的圖片存檔失敗，已略過這一張。");
            }
        }
        return saved.Count == 0 ? null : saved;
    }

    /// <summary>長期記憶（第 5 層）：記憶關閉或沒有記憶儲存時為 null；只取有效的記憶。</summary>
    private async Task<MemoryPromptContext?> LoadMemoryAsync(CancellationToken ct)
    {
        if (!_catalog.Current.Memory.Enabled || _memoryStore is null)
            return null;
        var today = DateOnly.FromDateTime(_time.GetLocalNow().DateTime);
        return new MemoryPromptContext(await _memoryStore.ListActiveAsync(today, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// 技能清單（第 8 層，M29）：只有這則對話的工具快照含 <c>read_skill</c> 才讀；舊對話、模型關閉使用工具、工具頁關掉 <c>read_skill</c> 時回 null。
    /// 讀取失敗（非取消）記 log 後回 null，不能讓對話失敗。
    /// </summary>
    private async Task<IReadOnlyList<SkillInfo>?> LoadSkillsAsync(IReadOnlyList<ToolDefinition> offered, CancellationToken ct)
    {
        if (!offered.Any(d => d.Name == ReadSkillToolName))
            return null;
        try
        {
            return await _skills.ListAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "讀取技能清單失敗，這則訊息不帶技能清單");
            return null;
        }
    }

    /// <summary>
    /// 兩種模式都用同一個預設模型（<see cref="AppSettings.WorkbenchModelId"/>）：小精靈不另外選模型，
    /// 設定檔裡舊的 <see cref="AppSettings.SpriteModelId"/> 不再使用。
    /// </summary>
    private ResolvedModel? ResolveModel() => _catalog.Resolve(_catalog.Current.WorkbenchModelId);

    private ChatFailure DecorateFailure(ChatFailure failure, ResolvedModel model) =>
        ChatFailureText.Decorate(failure, _network.HasUsableNetworkInterface(), ChatFailureText.IsLocalTarget(model.Connection.BaseUrl));

    /// <summary>
    /// 這則對話的工具定義：有快照就原樣使用；沒有就記下來。已經有助理訊息的舊對話補上「全部」工具（和過去送的一樣），
    /// 還沒有助理訊息的新對話補上「已啟用」的工具（M15 D1、D3）。
    /// </summary>
    private async Task<IReadOnlyList<ToolDefinition>> ResolveToolSnapshotAsync(string conversationId, CancellationToken ct)
    {
        var saved = ToolSnapshotJson.Deserialize(await _store.GetToolSnapshotAsync(conversationId, ct).ConfigureAwait(false));
        if (saved is not null)
            return saved;

        var history = await _store.GetMessagesAsync(conversationId, ct).ConfigureAwait(false);
        // 舊對話補「全部」工具時排除預設關閉的工具（M31 D13）：它們不能因為舊對話而被補進去，要使用者在設定開啟的新對話才會有
        var tools = history.Any(m => m.Role == ChatRole.Assistant)
            ? _toolCatalog.GetAll().Where(t => t.Descriptor.OptInWarning is null).ToList()
            : await _toolCatalog.GetEnabledForNewConversationAsync(ct).ConfigureAwait(false);
        var definitions = tools.Select(ToolDefinition.From).ToList();
        await _store.SetToolSnapshotAsync(conversationId, ToolSnapshotJson.Serialize(definitions), CancellationToken.None).ConfigureAwait(false);
        return definitions;
    }

    /// <summary>設定頁的「永遠允許」：名單裡有，而且這個工具允許設定（Write／Network 且 <see cref="ToolDescriptor.CanAlwaysAllow"/>）。</summary>
    private bool IsAlwaysAllowed(ToolDescriptor descriptor) =>
        _catalog.Current.Tools.AlwaysAllow.Contains(descriptor.Name, StringComparer.Ordinal) && IToolCatalog.CanAlwaysAllow(descriptor);

    private static ToolResultBlock StoppedResult(ToolUseBlock use, ToolDescriptor descriptor, ToolPreview preview, ToolApproval approval) =>
        new(use.Id, StoppedMessage, true, descriptor.DisplayName, preview.Target, "已停止", 0, approval);

    /// <summary>進度文字：空白的略過（null），超過 <see cref="ProgressMaxChars"/> 字截斷。</summary>
    private static string? NormalizeProgress(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (text.Length <= ProgressMaxChars)
            return text;
        // 不把代理對（emoji）切成兩半
        var cut = char.IsHighSurrogate(text[ProgressMaxChars - 1]) ? ProgressMaxChars - 1 : ProgressMaxChars;
        return text[..cut];
    }

    /// <summary>
    /// 工具的進度通道（M19 D12）。不用 <see cref="Progress{T}"/>（它會抓同步內容、回到呼叫端的執行緒）；
    /// 寫入是有界佇列，滿了丟掉最舊的，工具不會因為畫面來不及而被卡住。
    /// </summary>
    private sealed class ToolProgressSink : IProgress<string>
    {
        private readonly Channel<string> _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

        public void Report(string value) => _channel.Writer.TryWrite(value);

        public ValueTask<bool> WaitToReadAsync(CancellationToken ct) => _channel.Reader.WaitToReadAsync(ct);

        public bool TryRead(out string value) => _channel.Reader.TryRead(out value!);

        public void Complete() => _channel.Writer.TryComplete();
    }

    /// <summary>呼叫一次供應商：轉發事件、完成時存助理訊息、取消時把已收到的文字存成「已停止」。</summary>
    private async IAsyncEnumerable<ChatEvent> StreamOnceAsync(
        string conversationId, ChatRequest request, ResolvedModel model, ChatMode mode, int toolDefinitionTokens,
        string usageId, UsagePurpose purpose, [EnumeratorCancellation] CancellationToken ct)
    {
        var modelId = model.Model.ModelId;
        var receivedText = new StringBuilder();
        var tally = new CallUsage();   // 這次呼叫的用量（M23）：沒有供應商回報時用來估算，不影響存檔

        await using var enumerator = _provider.StreamAsync(request, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 已收到的文字存成「已停止」；未完成的思考內容沒有 signature、沒完成的工具呼叫不完整，都不保留。
                // 存檔不受取消影響。
                if (receivedText.Length > 0)
                {
                    var stopped = new ChatMessage(
                        ChatMessage.NewId(), ChatRole.Assistant, [new TextBlock(receivedText.ToString())],
                        DateTimeOffset.UtcNow, MessageStatus.Stopped, modelId);
                    await _store.AppendMessageAsync(conversationId, stopped, CancellationToken.None).ConfigureAwait(false);
                }
                await RecordCallAsync(usageId, purpose, mode, model, request, toolDefinitionTokens, tally, null).ConfigureAwait(false);
                throw;
            }

            if (!hasNext)
                yield break;

            var chatEvent = enumerator.Current;
            if (chatEvent is not Failed)
                tally.Observe(chatEvent);
            switch (chatEvent)
            {
                case TextDelta delta:
                    receivedText.Append(delta.Text);
                    break;
                case Completed completed:
                    // 先存檔再通知，UI 收到 Completed 時資料庫已經是最新狀態；用量也在通知之前記下
                    await _store.AppendMessageAsync(conversationId, completed.Message, CancellationToken.None).ConfigureAwait(false);
                    await RecordCallAsync(usageId, purpose, mode, model, request, toolDefinitionTokens, tally, completed).ConfigureAwait(false);
                    break;
                case Failed:
                    // 失敗：只有收到過事件才記（例如 401、連不上什麼都沒有，不記）
                    await RecordCallAsync(usageId, purpose, mode, model, request, toolDefinitionTokens, tally, null).ConfigureAwait(false);
                    break;
                // Failed：不存（Q15）；失敗文字的補充（離線、RetryAfter）在這裡一處套用，錯誤列與小精靈氣泡共用
            }

            yield return chatEvent is Failed failed ? new Failed(DecorateFailure(failed.Failure, model)) : chatEvent;
        }
    }

    /// <summary>
    /// 一次供應商呼叫的用量（M23 第 3 節）：供應商回報的用量記成實際值；缺漏時用估算，畫面標「≈」。
    /// 沒有完成的呼叫（停止、失敗）只要收到過任何事件就記；什麼都沒收到（例如 HTTP 401、連不上）不記。
    /// 記錄失敗只記 log，不影響對話。
    /// </summary>
    private async Task RecordCallAsync(
        string usageId, UsagePurpose purpose, ChatMode mode, ResolvedModel model, ChatRequest request,
        int toolDefinitionTokens, CallUsage tally, Completed? completed)
    {
        if (completed is null && !tally.AnyEvent)
            return;

        var (tokens, estimated) = SettleUsage(request, tally, completed);
        try
        {
            await _usage.RecordAsync(
                new UsageObservation(usageId, purpose, mode, model, tokens, estimated, toolDefinitionTokens),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 介面的實作應該已經吞掉自己的錯誤；這裡再擋一次，記錄失敗絕不能讓對話失敗
            _logger.LogWarning(ex, "記錄用量失敗，這次請求沒有計入用量。");
        }
    }

    /// <summary>決定這次呼叫要記的 token 與是否為估算（M23 第 3 節的表）。</summary>
    private static (TokenUsage Tokens, bool Estimated) SettleUsage(ChatRequest request, CallUsage tally, Completed? completed)
    {
        // 正常完成，訊息帶著供應商的用量
        if (completed?.Message.Usage is { } reported)
            return (reported, false);

        // 正常完成，但用量只出現在串流事件裡
        if (completed is not null && tally.LastUsage is { } last)
            return (last, false);

        // 沒有任何用量（或中途停止、失敗）：輸出取「已回報的」與「依文字估算的」較大值，計入比漏算安全（決定 5）
        var estimatedOutput = ContextEstimator.EstimateText(tally.Output);
        if (tally.LastUsage is not { } partial)
            return (new TokenUsage(EstimateRequestInput(request), estimatedOutput, 0, 0), true);

        return (new TokenUsage(partial.InputTokens, Math.Max(partial.OutputTokens, estimatedOutput),
            partial.CacheCreationInputTokens, partial.CacheReadInputTokens), true);
    }

    /// <summary>
    /// 估算一次請求的輸入 token：system、工具定義、全部訊息。估算時快取全部當作未命中（保守，決定 5）。
    /// </summary>
    internal static int EstimateRequestInput(ChatRequest request) =>
        ContextEstimator.EstimateText(request.System)
        + (request.Tools is { Count: > 0 } tools ? ContextEstimator.EstimateText(ToolSnapshotJson.Serialize(tools)) : 0)
        + request.Messages.Sum(ContextEstimator.EstimateMessage);

    /// <summary>工具參數的比對寫法：能解析就重新序列化（去掉空白與排版），解析不了就只去掉空白字元。</summary>
    internal static string NormalizeArguments(string inputJson)
    {
        try
        {
            using var document = JsonDocument.Parse(inputJson);
            return JsonSerializer.Serialize(document.RootElement);
        }
        catch (JsonException)
        {
            return new string(inputJson.Where(c => !char.IsWhiteSpace(c)).ToArray());
        }
    }

    /// <summary>一次供應商呼叫的用量觀察：最後一次回報的 usage、收到的文字與思考（估算輸出用），以及是否收到過事件。</summary>
    private sealed class CallUsage
    {
        private readonly StringBuilder _output = new();

        public TokenUsage? LastUsage { get; private set; }

        /// <summary>收到過任何事件（不含最後的 <see cref="Failed"/>）。</summary>
        public bool AnyEvent { get; private set; }

        public string Output => _output.ToString();

        public void Observe(ChatEvent chatEvent)
        {
            AnyEvent = true;
            switch (chatEvent)
            {
                case UsageEvent usage:
                    LastUsage = usage.Tokens;
                    break;
                case TextDelta text:
                    _output.Append(text.Text);
                    break;
                case ThinkingDelta thinking:
                    _output.Append(thinking.Text);
                    break;
            }
        }
    }

    /// <summary>L2：同一個工具、相同參數連續失敗的次數。換了工具或參數、或中間有一次不是失敗，就歸零重算。</summary>
    private sealed class RepeatedToolFailure
    {
        private string? _tool;
        private string? _arguments;

        public int Count { get; private set; }

        public void Record(string tool, string arguments)
        {
            Count = tool == _tool && arguments == _arguments ? Count + 1 : 1;
            _tool = tool;
            _arguments = arguments;
        }

        public void Reset()
        {
            Count = 0;
            _tool = null;
            _arguments = null;
        }
    }

    /// <summary>
    /// 把存檔的歷史轉成要送出的訊息：只送 Complete／Stopped、略過沒有內容的訊息、
    /// 連續的使用者（或助理）訊息合併成一則（API 要求交替）。只影響送出的請求，不改存檔。
    /// 工具歷史保持成對：每個 <see cref="ToolUseBlock"/> 後面緊接一則工具結果訊息，缺結果的（例如程式當掉）
    /// 補一個錯誤結果，沒有對應呼叫的孤兒結果丟掉——否則兩家 API 都會回 400。
    /// </summary>
    public static IReadOnlyList<ChatMessage> BuildRequestMessages(IReadOnlyList<ChatMessage> history)
    {
        var messages = history
            .Where(m => m.Status is MessageStatus.Complete or MessageStatus.Stopped && HasContent(m))
            .ToList();
        var result = new List<ChatMessage>();

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];

            // 工具結果只在「前面的助理訊息有 tool_use」時有意義，會跟著那則助理訊息一起處理；單獨出現的是孤兒
            if (message.Role == ChatRole.Tool)
                continue;

            AddMerged(result, message);

            var uses = message.Role == ChatRole.Assistant ? message.Content.OfType<ToolUseBlock>().ToList() : [];
            if (uses.Count == 0)
                continue;

            var found = new List<ToolResultBlock>();
            var next = i + 1;
            while (next < messages.Count && messages[next].Role == ChatRole.Tool)
            {
                found.AddRange(messages[next].Content.OfType<ToolResultBlock>());
                next++;
            }

            var ordered = uses
                .Select(use => found.FirstOrDefault(r => r.ToolUseId == use.Id)
                               ?? new ToolResultBlock(use.Id, InterruptedMessage, true, use.Name, null, "沒有結果", 0, ToolApproval.NotRequired))
                .Cast<ContentBlock>()
                .ToList();
            var source = i + 1 < messages.Count && messages[i + 1].Role == ChatRole.Tool ? messages[i + 1] : null;
            result.Add(new ChatMessage(source?.Id ?? ChatMessage.NewId(), ChatRole.Tool, ordered, source?.CreatedAt ?? message.CreatedAt, TurnSuffix: source?.TurnSuffix));
            i = next - 1;
        }

        // API 要求第一則是使用者訊息
        while (result.Count > 0 && result[0].Role != ChatRole.User)
            result.RemoveAt(0);

        return result;
    }

    private static void AddMerged(List<ChatMessage> result, ChatMessage message)
    {
        if (result.Count > 0 && result[^1].Role == message.Role && message.Role != ChatRole.Tool)
        {
            var previous = result[^1];
            // 合併後的指示以最後一則為準：中間的使用者訊息之間沒有（存檔的）助理訊息，沒有 thinking 區塊綁在它們後面
            result[^1] = previous with { Content = [.. previous.Content, .. message.Content], TurnSuffix = message.TurnSuffix };
        }
        else
        {
            result.Add(message);
        }
    }

    public static string MakeTitle(string userText)
    {
        var singleLine = string.Join(' ', userText.Split((char[])['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        var elements = System.Globalization.StringInfo.ParseCombiningCharacters(singleLine);
        // 以字形叢集為單位截斷，避免把 emoji 切壞
        return elements.Length <= TitleMaxLength
            ? singleLine
            : singleLine[..elements[TitleMaxLength]] + "…";
    }

    private static bool HasContent(ChatMessage message) => message.Content.Any(block => block switch
    {
        TextBlock t => t.Text.Length > 0,
        _ => true,
    });

    private void Begin(string conversationId)
    {
        if (!_active.TryAdd(conversationId, 0))
            throw new InvalidOperationException("這則對話已經有回應在進行中。");
    }

    private void End(string conversationId) => _active.TryRemove(conversationId, out _);
}
