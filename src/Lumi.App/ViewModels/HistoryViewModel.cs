using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.App.Resources;
using Lumi.Core.Branches;
using Lumi.Core.Chat;
using Lumi.Core.ContextNotes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lumi.App.ViewModels;

/// <summary>日期分組的五個區段，依序顯示；空的區段不顯示。</summary>
public enum HistoryBucket
{
    Today,
    Yesterday,
    Last7Days,
    Last30Days,
    Older,
}

/// <summary>清單中的群組標題列（只顯示，不能選取）。搜尋結果的「N 筆結果」也用這個。</summary>
public sealed record HistoryGroupHeader(string Title);

/// <summary>一個群組：標題（搜尋時為 null，表示不分組）與裡面的對話。</summary>
public sealed record HistoryGroup(string? Title, IReadOnlyList<ConversationListItem> Items);

/// <summary>日期分組的純邏輯（不碰畫面），方便測試午夜與時區的邊界。</summary>
public static class HistoryGrouping
{
    /// <summary>
    /// 依本地日期比較：同一天＝今天，前一天＝昨天，之後 2～7 天＝過去 7 天，8～30 天＝過去 30 天，其他＝更早。
    /// 未來的時間（時鐘校正的誤差）歸入今天。
    /// </summary>
    public static HistoryBucket BucketOf(DateTimeOffset updatedAt, DateTimeOffset now, TimeZoneInfo zone)
    {
        var day = TimeZoneInfo.ConvertTime(updatedAt, zone).Date;
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var days = (today - day).Days;
        return days <= 0 ? HistoryBucket.Today
            : days == 1 ? HistoryBucket.Yesterday
            : days <= 7 ? HistoryBucket.Last7Days
            : days <= 30 ? HistoryBucket.Last30Days
            : HistoryBucket.Older;
    }

    public static string TitleOf(HistoryBucket bucket) => bucket switch
    {
        HistoryBucket.Today => Strings.History_GroupToday,
        HistoryBucket.Yesterday => Strings.History_GroupYesterday,
        HistoryBucket.Last7Days => Strings.History_GroupLast7,
        HistoryBucket.Last30Days => Strings.History_GroupLast30,
        _ => Strings.History_GroupOlder,
    };
}

/// <summary>
/// 歷史對話抽屜：分組清單、搜尋（節流、舊查詢取消）、載入更多（游標分頁）、改名、刪除。
/// 小精靈的專屬對話（M22）固定在清單最上方，不參與日期分組與分頁，沒有刪除、只有「清除內容」。
/// 工作台的動作（切換對話、目前對話被刪、標題同步）經 <see cref="IHistoryHost"/> 交給工作台。
/// </summary>
public partial class HistoryViewModel : ObservableObject
{
    private readonly IConversationStore _store;
    private readonly IHistoryHost _host;
    private readonly TimeProvider _time;
    private readonly HistoryOptions _options;
    private readonly ConversationDeletionService? _deletion;
    private readonly IConfirmService? _confirm;
    private readonly ILogger<HistoryViewModel> _logger;
    private readonly SpriteConversationService? _sprite;
    private readonly IContextNoteStore? _contextNotes;
    private readonly IBranchStore? _branches;
    private readonly Dictionary<string, Conversation> _byId = new(StringComparer.Ordinal);
    // 釘選的對話 id（FT-10）：分頁時排除（它們已在「已釘選」區段）
    private readonly HashSet<string> _pinnedIds = new(StringComparer.Ordinal);
    private BranchRows _branchRows = BranchRows.Empty;
    private ConversationListItem? _selected;
    private ConversationListItem? _editing;
    private string? _currentId;
    private bool _refreshing;
    private bool _loadingMore;
    private int _generation;
    private ConversationCursor? _cursor;
    private CancellationTokenSource? _searchCts;

    public HistoryViewModel(IConversationStore store, IHistoryHost host, TimeProvider time, HistoryOptions? options = null,
        ConversationDeletionService? deletion = null, IConfirmService? confirm = null, ILogger<HistoryViewModel>? logger = null,
        SpriteConversationService? sprite = null, ScheduledRunsViewModel? runs = null, IContextNoteStore? contextNotes = null,
        IBranchStore? branches = null)
    {
        _contextNotes = contextNotes;
        _branches = branches;
        _store = store;
        _host = host;
        _time = time;
        _options = options ?? HistoryOptions.Default;
        _deletion = deletion;
        _confirm = confirm;
        _logger = logger ?? NullLogger<HistoryViewModel>.Instance;
        _sprite = sprite;
        Runs = runs ?? ScheduledRunsViewModel.CreateInert();
    }

    /// <summary>「排程」分頁的內容（清單與未讀圓點）。沒有接排程時是空的。</summary>
    public ScheduledRunsViewModel Runs { get; }

    /// <summary>
    /// 「對話｜排程」分段切換的排程分頁。排程分頁時清單換成排程紀錄，搜尋框隱藏；<see cref="SearchText"/> 不清掉，切回來還在。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatsTab))]
    private bool _isRunsTab;

    /// <summary>「對話」分頁（分段切換的另一個選項）。設成 true 就切回對話分頁。</summary>
    public bool IsChatsTab
    {
        get => !IsRunsTab;
        set
        {
            if (value)
                IsRunsTab = false;
        }
    }

    /// <summary>切到排程分頁時重新載入（紀錄可能在別處變了）。</summary>
    partial void OnIsRunsTabChanged(bool value)
    {
        if (value)
            Observe(Runs.ReloadAsync());
    }

    /// <summary>目前列出的對話（browse 時是已載入的各頁，搜尋時是命中的結果），依清單順序。</summary>
    public ObservableCollection<ConversationListItem> Items { get; } = [];

    /// <summary>分組（browse 時依日期；搜尋時只有一組、標題是「N 筆結果」）。</summary>
    public ObservableCollection<HistoryGroup> Groups { get; } = [];

    /// <summary>畫面清單的實際列：群組標題列與對話列交錯排列（由 <see cref="Groups"/> 攤平）。</summary>
    public ObservableCollection<object> Rows { get; } = [];

    [ObservableProperty]
    private bool _isOpen;

    /// <summary>搜尋框的文字。去頭尾空白後是空的就是瀏覽模式（分組清單）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchMode), nameof(IsEmpty), nameof(ShowNoResults), nameof(NoResultsText))]
    private string _searchText = "";

    /// <summary>搜尋模式：搜尋框有文字（不分組，顯示結果）。</summary>
    public bool IsSearchMode => SearchText.Trim().Length > 0;

    /// <summary>節流中或等待查詢結果。新的輸入會取消舊的查詢，舊結果不會蓋過新的。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(ShowNoResults))]
    private bool _isSearching;

    /// <summary>還有下一頁（「載入更多」按鈕）。搜尋模式下不分頁，永遠是 false。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    private bool _hasMore;

    /// <summary>瀏覽模式下一則對話都沒有（「還沒有對話紀錄」）。</summary>
    public bool IsEmpty => Items.Count == 0 && !IsSearchMode;

    /// <summary>搜尋完成、沒有結果（「沒有符合『…』的對話」）。</summary>
    public bool ShowNoResults => IsSearchMode && !IsSearching && Items.Count == 0;

    public string NoResultsText => string.Format(CultureInfo.CurrentCulture, Strings.History_NoResultsFormat, SearchText.Trim());

    /// <summary>清單裡目前選中的項目＝目前開著的對話；使用者點了別的就切換。</summary>
    public ConversationListItem? SelectedItem
    {
        get => _selected;
        set
        {
            if (_refreshing || value is null || ReferenceEquals(value, _selected))
                return;
            _selected = value;
            OnPropertyChanged();
            if (_byId.TryGetValue(value.Id, out var conversation))
                Observe(_host.OpenAsync(conversation));
        }
    }

    [RelayCommand]
    private void Toggle() => IsOpen = !IsOpen;

    /// <summary>
    /// 重新載入第一頁（切換對話、送出、刪除之後）。搜尋模式下只更新「目前對話」的標記，不重查。
    /// </summary>
    public async Task RefreshAsync(string? currentId)
    {
        _currentId = currentId;
        if (IsSearchMode)
        {
            foreach (var item in Items)
                item.IsCurrent = item.Id == currentId;
            RebuildGroups();
            return;
        }

        var generation = ++_generation;
        var page = await _store.ListAsync(_options.PageSize);
        var pinned = (await _store.ListPinnedAsync()).Where(c => !IsSpriteId(c.Id)).ToList();   // 釘選的不分頁，全部列出
        var sprite = _sprite is null ? null : await _sprite.GetAsync();
        if (generation != _generation || IsSearchMode)
            return;   // 等待期間又重新載入或開始搜尋了：丟掉這次的結果

        var rootIds = page.Select(c => c.Id).Concat(pinned.Select(c => c.Id)).ToList();
        if (sprite is not null)
            rootIds.Add(sprite.Id);
        var branches = await LoadBranchRowsAsync(rootIds, currentId);
        if (generation != _generation || IsSearchMode)
            return;   // 支線也是等待期間才讀的，一樣丟掉

        CancelEditing();
        _byId.Clear();
        Items.Clear();
        _pinnedIds.Clear();
        if (sprite is not null)
            AddItem(sprite, "", "");   // 固定在最上方；還沒建立時不顯示
        foreach (var conversation in pinned)
        {
            _pinnedIds.Add(conversation.Id);
            AddItem(conversation, "", "");
        }
        // 分頁裡的釘選對話已經在「已釘選」區段，這裡不重複列出
        foreach (var conversation in page.Where(c => c.Id != sprite?.Id && !_pinnedIds.Contains(c.Id)))
            AddItem(conversation, "", "");
        _cursor = page.Count > 0 ? CursorOf(page[^1]) : null;
        HasMore = page.Count == _options.PageSize;
        ApplyBranchRows(branches);
        RebuildGroups();
    }

    /// <summary>「N 筆結果」的上限：達到搜尋上限就顯示「只顯示前 N 筆」。</summary>
    private int SearchLimit => _options.SearchLimit;

    /// <summary>改名輸入框的字數上限（畫面的 MaxLength 用，送出時 <see cref="NormalizeTitle"/> 也會截斷）。</summary>
    public int TitleMaxLength => _options.TitleMaxLength;

    // ---- 分頁 ----

    private bool CanLoadMore() => HasMore && !_loadingMore && !IsSearchMode && _cursor is not null;

    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    private async Task LoadMoreAsync()
    {
        if (_cursor is not { } cursor)
            return;
        var generation = _generation;
        _loadingMore = true;
        LoadMoreCommand.NotifyCanExecuteChanged();
        try
        {
            var page = await _store.ListAsync(_options.PageSize, cursor);
            if (generation != _generation || IsSearchMode)
                return;
            // 游標分頁不會重複，這裡是保險；小精靈的對話已經固定在最上方
            var fresh = page.Where(c => !_byId.ContainsKey(c.Id) && !IsSpriteId(c.Id) && !_pinnedIds.Contains(c.Id)).ToList();
            var rootIds = Items.Select(i => i.Id).Concat(fresh.Select(c => c.Id)).ToList();
            var branches = await LoadBranchRowsAsync(rootIds, _currentId);
            if (generation != _generation || IsSearchMode)
                return;
            foreach (var conversation in fresh)
                AddItem(conversation, "", "");
            if (page.Count > 0)
                _cursor = CursorOf(page[^1]);
            HasMore = page.Count == _options.PageSize;   // 分頁只算主線（支線不佔頁數）
            ApplyBranchRows(branches);
            RebuildGroups();
        }
        finally
        {
            _loadingMore = false;
            LoadMoreCommand.NotifyCanExecuteChanged();
        }
    }

    // ---- 搜尋 ----

    /// <summary>每次輸入都重新排程：取消前一次的查詢，停止輸入 <see cref="HistoryOptions.SearchDebounceMilliseconds"/> 後才查。</summary>
    partial void OnSearchTextChanged(string value)
    {
        _searchCts?.Cancel();
        _searchCts = null;
        var query = value.Trim();
        if (query.Length == 0)
        {
            IsSearching = false;
            Observe(RefreshAsync(_currentId));   // 回到分組清單（第一頁）
            return;
        }

        HasMore = false;   // 搜尋模式不分頁（結果出來前也先隱藏「載入更多」）
        IsSearching = true;
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        Observe(RunSearchAsync(query, cts.Token));
    }

    private async Task RunSearchAsync(string query, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(_options.SearchDebounceMilliseconds), _time, ct);
            var hits = await _store.SearchAsync(query, _options.SearchLimit, ct);
            ct.ThrowIfCancellationRequested();
            ApplySearch(query, hits);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 已經有更新的查詢（或清除了搜尋）：這次的結果不用了
        }
        catch
        {
            if (!ct.IsCancellationRequested)
                IsSearching = false;
            throw;
        }
    }

    private void ApplySearch(string query, IReadOnlyList<ConversationSearchHit> hits)
    {
        CancelEditing();
        _byId.Clear();
        Items.Clear();
        // 小精靈的對話符合才出現，出現時仍在最上方
        foreach (var hit in hits.OrderBy(h => IsSpriteId(h.Conversation.Id) ? 0 : 1))
            AddItem(hit.Conversation, hit.Snippet, query);
        _cursor = null;
        HasMore = false;
        IsSearching = false;
        RebuildGroups();
    }

    // ---- 改名 ----

    /// <summary>進入改名（列的「…」選單、F2）。已經在改名的另一列會先取消。</summary>
    public event EventHandler<ConversationListItem>? EditStarted;

    [RelayCommand]
    private void Rename(ConversationListItem? item)
    {
        if (item is null || item.IsBranch)
            return;   // 支線不能改名
        CancelEditing();
        item.EditText = item.Title;
        item.IsEditing = true;
        _editing = item;
        EditStarted?.Invoke(this, item);
    }

    /// <summary>確認改名：去頭尾空白；空字串或沒有變動就是取消；上限 <see cref="HistoryOptions.TitleMaxLength"/> 字。</summary>
    [RelayCommand]
    private async Task CommitRenameAsync(ConversationListItem? item)
    {
        if (item is null || !item.IsEditing)
            return;
        var title = NormalizeTitle(item.EditText, _options.TitleMaxLength);
        item.IsEditing = false;
        item.EditText = "";
        if (ReferenceEquals(_editing, item))
            _editing = null;
        if (title is null || title == item.Title)
            return;

        await SaveTitleAsync(item.Id, title, item);
    }

    /// <summary>
    /// 工作台「⋯」的重新命名（標題要先經過 <see cref="NormalizeTitle"/>，呼叫端負責）。和清單內改名走同一條寫入路徑；
    /// 清單裡找不到這則（例如還沒載入）也照樣寫入並同步工作台標題。
    /// </summary>
    public Task<bool> RenameConversationAsync(string id, string title) =>
        SaveTitleAsync(id, title, Items.FirstOrDefault(i => i.Id == id));

    /// <summary>別處已經存好的新標題（背景產生的標題）：只更新清單列與快取，不寫資料庫、不通知工作台。清單裡沒有這則就不做事。</summary>
    public void ApplyTitle(string id, string title)
    {
        Items.FirstOrDefault(i => i.Id == id && !i.IsEditing)?.SetTitle(title);
        foreach (var branch in BranchItems().Where(i => i.Id == id))
            branch.SetTitle(title);
        if (_byId.TryGetValue(id, out var conversation))
            _byId[id] = conversation with { Title = title };
    }

    /// <summary>寫入新標題，成功後更新清單列、快取與工作台標題。失敗記 log 並回 false。</summary>
    private async Task<bool> SaveTitleAsync(string id, string title, ConversationListItem? item)
    {
        try
        {
            await _store.RenameAsync(id, title);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "改名對話失敗");
            return false;
        }
        item?.SetTitle(title);
        if (_byId.TryGetValue(id, out var conversation))
            _byId[id] = conversation with { Title = title };
        _host.TitleChanged(id, title);
        return true;
    }

    /// <summary>放棄改名（Esc、失去焦點）。</summary>
    [RelayCommand]
    private void CancelRename(ConversationListItem? item)
    {
        if (item is null || !item.IsEditing)
            return;
        item.IsEditing = false;
        item.EditText = "";
        if (ReferenceEquals(_editing, item))
            _editing = null;
    }

    private void CancelEditing()
    {
        if (_editing is not null)
            CancelRename(_editing);
    }

    /// <summary>去頭尾空白；空字串回 null（＝取消）；超過上限就截掉多的字元。</summary>
    public static string? NormalizeTitle(string? input, int maxLength)
    {
        var trimmed = (input ?? "").Trim();
        if (trimmed.Length == 0)
            return null;
        var clipped = string.Concat(trimmed.EnumerateRunes().Take(maxLength).Select(r => r.ToString())).TrimEnd();
        return clipped.Length == 0 ? null : clipped;
    }

    // ---- 刪除 ----

    /// <summary>有刪除服務與確認服務時才能刪除（工作台的「⋯」用它決定要不要啟用刪除項目）。</summary>
    public bool CanDeleteConversation => _deletion is not null && _confirm is not null;

    /// <summary>回應中（含小精靈回應中）不能刪除：不分是不是目前的對話，避免清附件時誤刪進行中的圖片。</summary>
    private bool CanDelete(ConversationListItem? item) => item is not null && !item.IsSprite && !item.IsBranch && CanDeleteConversation && !_host.IsResponding;

    /// <summary>
    /// 刪除前經過確認。目前開著的對話會先導向清單中的下一則（沒有就開新的空白對話），再從資料庫刪除。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync(ConversationListItem? item)
    {
        if (item is null || item.IsSprite || item.IsBranch || !CanDeleteConversation || _host.IsResponding)
            return;
        if (!await ConfirmDeleteAsync(item.Id, item.Title))
            return;
        // 確認期間可能開始回應或列表已經換過了
        if (_host.IsResponding || !Items.Contains(item))
            return;
        await DeleteCoreAsync(item.Id, item);
    }

    /// <summary>
    /// 工作台「⋯」的刪除：和清單的刪除同一套確認、同一套「刪除後切到下一則」流程（<see cref="IHistoryHost.ConversationDeletedAsync"/>）。
    /// </summary>
    public async Task DeleteConversationAsync(string id, string title)
    {
        if (!CanDeleteConversation || _host.IsResponding || IsSpriteId(id))
            return;   // 小精靈的專屬對話不能刪除，只能清除內容
        if (!await ConfirmDeleteAsync(id, title))
            return;
        if (_host.IsResponding)
            return;
        await DeleteCoreAsync(id, Items.FirstOrDefault(i => i.Id == id));
    }

    // ---- 清除小精靈對話的內容（M22；取代刪除） ----

    /// <summary>這個 id 是小精靈的專屬對話（固定在清單最上方，沒有刪除）。</summary>
    public bool IsSpriteId(string? id) => _sprite?.IsSpriteConversation(id) == true;

    /// <summary>有刪除服務與確認服務時才能清除內容。</summary>
    public bool CanClearConversation => CanDeleteConversation;

    private bool CanClearSprite(ConversationListItem? item) => item is { IsSprite: true } && CanClearConversation && !_host.IsResponding;

    /// <summary>清單列「⋯」的「清除內容」。</summary>
    [RelayCommand(CanExecute = nameof(CanClearSprite))]
    private Task ClearSpriteConversationAsync(ConversationListItem? item) =>
        item is { IsSprite: true } ? ClearConversationAsync(item.Id) : Task.CompletedTask;

    /// <summary>
    /// 清除小精靈對話的內容：確認後刪掉全部訊息與整理紀錄，保留對話與 id，標題還原成預設的「與小精靈的對話」
    /// （第一則訊息會把標題改成那句話，不還原的話清單上會一直留著上次的內容），再通知工作台重新載入。
    /// 工作台第二列「⋯」的「清除內容」走同一條路。回應中不能清除（和刪除相同）。
    /// </summary>
    public async Task ClearConversationAsync(string id)
    {
        if (!CanClearConversation || _host.IsResponding || !IsSpriteId(id))
            return;
        if (!await _confirm!.ConfirmDestructiveAsync(Strings.Confirm_ClearSpriteConversation, Strings.Confirm_Clear))
            return;
        if (_host.IsResponding)
            return;   // 確認期間開始回應了
        try
        {
            await _deletion!.ClearAsync(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "清除小精靈對話的內容失敗");
            return;
        }
        await SaveTitleAsync(id, Strings.Sprite_ConversationTitle, Items.FirstOrDefault(i => i.Id == id));
        await _host.ConversationClearedAsync(id);
    }

    /// <summary>
    /// 刪除確認。這則對話有研究本時，確認文字後面空一行說明研究本會一起刪除（M35 C2）。
    /// 工作台「⋯」的刪除也經過這裡。
    /// </summary>
    private async Task<bool> ConfirmDeleteAsync(string id, string title)
    {
        if (_confirm is null)
            return false;
        var message = string.Format(CultureInfo.CurrentCulture, Strings.History_DeleteConfirmFormat, title);
        if (await HasContextNoteAsync(id))
            message += "\n\n" + Strings.ContextNote_DeleteWithConversation;
        return await _confirm.ConfirmDestructiveAsync(message, Strings.Confirm_Delete);
    }

    private async Task<bool> HasContextNoteAsync(string id)
    {
        if (_contextNotes is null)
            return false;
        try
        {
            return await _contextNotes.GetByConversationAsync(id) is not null;
        }
        catch (Exception ex)
        {
            // 讀不到就照一般的確認文字；刪除本身不受影響
            _logger.LogWarning(ex, "讀取研究本失敗（刪除確認）");
            return false;
        }
    }

    /// <summary>已確認：只有刪的是目前開著的對話才決定下一則；刪資料庫，更新清單，最後通知工作台。</summary>
    private async Task DeleteCoreAsync(string id, ConversationListItem? item)
    {
        var next = id == _host.CurrentConversationId ? NextAfter(id) : null;
        try
        {
            await _deletion!.DeleteAsync(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "刪除對話失敗");
            return;
        }

        if (item is not null)
        {
            if (item.IsEditing)
                CancelRename(item);
            if (ReferenceEquals(_selected, item))
                _selected = null;
            Items.Remove(item);
        }
        _byId.Remove(id);
        RebuildGroups();
        await _host.ConversationDeletedAsync(id, next);
    }

    /// <summary>清單中緊接在後面的對話（目前清單的順序）；沒有（或不在清單中）就是 null。</summary>
    private Conversation? NextAfter(string id)
    {
        for (var i = 0; i + 1 < Items.Count; i++)
        {
            if (Items[i].Id == id)
                return _byId.TryGetValue(Items[i + 1].Id, out var next) ? next : null;
        }
        return null;
    }

    /// <summary>工作台的回應狀態變了：更新「不能刪除」的標記與命令的可用狀態。</summary>
    public void HostStateChanged()
    {
        foreach (var item in Items)
            item.DeleteBlocked = _host.IsResponding;
        DeleteCommand.NotifyCanExecuteChanged();
        ClearSpriteConversationCommand.NotifyCanExecuteChanged();
    }

    // ---- 分組與列 ----

    private void AddItem(Conversation conversation, string snippet, string query)
    {
        _byId[conversation.Id] = conversation;
        Items.Add(new ConversationListItem(conversation.Id, conversation.Title, FormatTime(conversation.UpdatedAt),
            conversation.Id == _currentId, snippet, query)
        {
            DeleteBlocked = _host.IsResponding,
            TitleMaxLength = _options.TitleMaxLength,
            IsSprite = IsSpriteId(conversation.Id),
            HasContextNote = conversation.HasContextNote,
            IsPinned = conversation.PinnedAt is not null,
        });
    }

    // ---- 釘選（FT-10） ----

    /// <summary>釘選失敗時清單上顯示的文字（空字串＝沒有錯誤）。下一次釘選操作開始時清掉。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPinError))]
    private string _pinError = "";

    public bool HasPinError => PinError.Length > 0;

    /// <summary>只有一般對話能釘選（小精靈的專屬對話與支線列沒有釘選項目）。</summary>
    private bool CanTogglePin(ConversationListItem? item) => item is { CanPin: true };

    /// <summary>
    /// 釘選或取消釘選（FT-10）。搜尋模式下只改這一列的圖釘，結果順序不變（搜尋不把釘選的排前面）；
    /// 瀏覽模式重新載入第一頁，列會移到「已釘選」區段，或回到日期群組。失敗時顯示 <see cref="PinError"/>，列不變。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanTogglePin))]
    private async Task TogglePinAsync(ConversationListItem? item)
    {
        if (item is null || !CanTogglePin(item))
            return;
        PinError = "";
        var pinned = !item.IsPinned;
        bool ok;
        try
        {
            ok = await _store.SetPinnedAsync(item.Id, pinned);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "變更釘選失敗");
            ok = false;
        }
        if (!ok)
        {
            PinError = Strings.History_PinFailed;
            return;
        }

        if (pinned)
            _pinnedIds.Add(item.Id);
        else
            _pinnedIds.Remove(item.Id);
        if (IsSearchMode)
        {
            item.IsPinned = pinned;
            return;
        }
        await RefreshAsync(_currentId);
    }

    /// <summary>某則對話剛建立研究本（FT-11）：清單裡有這一列就標上圖示，不重新載入。</summary>
    public void MarkHasContextNote(string conversationId)
    {
        foreach (var item in Items.Where(i => i.Id == conversationId))
            item.HasContextNote = true;
    }

    private void RebuildGroups()
    {
        _refreshing = true;   // 重建清單會清掉 ListBox 的選取，這不是使用者切換對話
        try
        {
            Groups.Clear();
            Rows.Clear();
            // 目前的對話就是清單的選取（不會因此開啟它）；目前是支線時選取支線列
            IEnumerable<ConversationListItem> listed = IsSearchMode ? Items : Items.Concat(BranchItems());
            _selected = listed.FirstOrDefault(i => i.IsCurrent);
            if (IsSearchMode)
            {
                if (Items.Count > 0)
                {
                    var title = Items.Count >= SearchLimit
                        ? string.Format(CultureInfo.CurrentCulture, Strings.History_ResultsCappedFormat, SearchLimit)
                        : string.Format(CultureInfo.CurrentCulture, Strings.History_ResultsFormat, Items.Count);
                    AddGroup(title, Items, withBranches: false);   // 搜尋模式不列支線
                }
            }
            else
            {
                var now = _time.GetUtcNow();
                var zone = _time.LocalTimeZone;
                var sprites = Items.Where(i => i.IsSprite).ToList();   // 小精靈的對話：沒有群組標題，固定在最上方
                if (sprites.Count > 0)
                    AddGroup(null, sprites, withBranches: true);
                // 已釘選：依釘選時間由新到舊（Items 的順序就是 ListPinnedAsync 的順序），不設上限
                var pinnedItems = Items.Where(i => !i.IsSprite && i.IsPinned).ToList();
                if (pinnedItems.Count > 0)
                    AddGroup(Strings.History_GroupPinned, pinnedItems, withBranches: true);
                foreach (var bucket in Enum.GetValues<HistoryBucket>())
                {
                    var members = Items.Where(i => !i.IsSprite && !i.IsPinned && _byId.TryGetValue(i.Id, out var c)
                                                  && HistoryGrouping.BucketOf(c.UpdatedAt, now, zone) == bucket).ToList();
                    if (members.Count > 0)
                        AddGroup(HistoryGrouping.TitleOf(bucket), members, withBranches: true);
                }
            }
        }
        finally
        {
            _refreshing = false;
        }
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowNoResults));
        OnPropertyChanged(nameof(NoResultsText));
        OnPropertyChanged(nameof(SelectedItem));   // 清單重建後把目前對話重新選回去
    }

    private void AddGroup(string? title, IReadOnlyList<ConversationListItem> members, bool withBranches)
    {
        var rows = withBranches ? members.SelectMany(m => WithBranches(m)).ToList() : members.ToList();
        Groups.Add(new HistoryGroup(title, rows));
        if (title is not null)
            Rows.Add(new HistoryGroupHeader(title));
        foreach (var row in rows)
            Rows.Add(row);
    }

    /// <summary>主線列，後面接它底下的支線（第一層依建立時間，第二層緊接在它的第一層後面）。</summary>
    private IEnumerable<ConversationListItem> WithBranches(ConversationListItem root)
    {
        yield return root;
        if (!_branchRows.ByParent.TryGetValue(root.Id, out var children))
            yield break;
        foreach (var child in children)
        {
            foreach (var row in WithBranches(child))
                yield return row;
        }
    }

    /// <summary>目前載入的全部支線列（選取與標題同步用）。</summary>
    private IEnumerable<ConversationListItem> BranchItems() => _branchRows.ByParent.Values.SelectMany(list => list);

    /// <summary>
    /// 這些主線底下的支線（兩層）轉成清單列，依上一層分組。讀不到標題的支線不列（它底下的第二層也跟著不列）。
    /// 沒有支線服務或沒有主線時是空的；讀取失敗記 log，清單照常顯示主線。
    /// </summary>
    private async Task<BranchRows> LoadBranchRowsAsync(IReadOnlyList<string> rootIds, string? currentId)
    {
        var byParent = new Dictionary<string, List<ConversationListItem>>(StringComparer.Ordinal);
        var conversations = new Dictionary<string, Conversation>(StringComparer.Ordinal);
        if (_branches is null || rootIds.Count == 0)
            return new BranchRows(byParent, conversations);
        try
        {
            // ListByRootsAsync 依 (root_id, created_at) 排序：同一個上一層的支線維持建立順序
            foreach (var branch in await _branches.ListByRootsAsync(rootIds))
            {
                var conversation = await _store.GetConversationAsync(branch.ConversationId);
                if (conversation is null)
                    continue;
                conversations[branch.ConversationId] = conversation;
                var item = new ConversationListItem(branch.ConversationId, conversation.Title, "", branch.ConversationId == currentId)
                {
                    Depth = branch.Depth,
                    BranchStatus = branch.Status,
                };
                if (!byParent.TryGetValue(branch.ParentId, out var children))
                    byParent[branch.ParentId] = children = [];
                children.Add(item);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "讀取支線失敗（歷史抽屜）");
            byParent.Clear();
            conversations.Clear();
        }
        return new BranchRows(byParent, conversations);
    }

    private void ApplyBranchRows(BranchRows rows)
    {
        foreach (var (id, conversation) in rows.Conversations)
            _byId[id] = conversation;   // 開啟支線時要用到它的對話
        _branchRows = rows;
    }

    /// <summary>載入的支線列：依上一層的 id 分組（順序就是清單順序），以及它們的對話。</summary>
    private sealed record BranchRows(Dictionary<string, List<ConversationListItem>> ByParent, Dictionary<string, Conversation> Conversations)
    {
        public static BranchRows Empty => new([], []);
    }

    private static ConversationCursor CursorOf(Conversation conversation) => new(conversation.UpdatedAt, conversation.Id);

    /// <summary>今天顯示 <c>HH:mm</c>，其他顯示 <c>M/d</c>。</summary>
    public string FormatTime(DateTimeOffset time)
    {
        var now = _time.GetLocalNow();
        var local = TimeZoneInfo.ConvertTime(time, _time.LocalTimeZone);
        return local.Date == now.Date
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("M/d", CultureInfo.InvariantCulture);
    }

    /// <summary>背景作業的例外寫進 log（fire-and-forget 的地方一律經過這裡）。</summary>
    private void Observe(Task task) =>
        task.ContinueWith(t => _logger.LogError(t.Exception, "歷史抽屜的背景作業失敗"),
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    partial void OnIsSearchingChanged(bool value) => RebuildGroups();

    /// <summary>每次開啟都重新載入第一頁（啟動後第一次開啟時清單還是空的，所以不能只靠切換或送出時的重新載入）。</summary>
    partial void OnIsOpenChanged(bool value)
    {
        if (!value)
            return;
        Observe(RefreshAsync(_host.CurrentConversationId));
        Observe(Runs.ReloadAsync());
    }
}
