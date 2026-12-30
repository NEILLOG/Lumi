using Lumi.App.Resources;
using Lumi.App.Tests.TestSupport;
using Lumi.App.ViewModels;
using Lumi.Core.Branches;
using Lumi.Core.Chat;

namespace Lumi.App.Tests;

/// <summary>
/// 9B：歷史抽屜的 ViewModel（不開視窗）：日期分組邊界、搜尋節流與取消、清除搜尋、分頁、改名驗證、刪除與確認、回應中停用。
/// </summary>
public class HistoryViewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);

    private sealed record Rig(HistoryViewModel Vm, StaticListStore Store, FakeHistoryHost Host, ManualTimeProvider Time, FakeConfirmService Confirm);

    private static Rig CreateRig(StaticListStore? store = null, HistoryOptions? options = null, bool responding = false,
        string? current = null, ManualTimeProvider? time = null, bool withDeletion = true)
    {
        store ??= new StaticListStore();
        time ??= new ManualTimeProvider(Now);
        var host = new FakeHistoryHost { IsResponding = responding, CurrentConversationId = current };
        var confirm = new FakeConfirmService();
        var vm = new HistoryViewModel(store, host, time, options,
            withDeletion ? HistoryTestSupport.Deletion(store) : null, confirm);
        return new Rig(vm, store, host, time, confirm);
    }

    private static string[] GroupTitles(HistoryViewModel vm) => vm.Groups.Select(g => g.Title ?? "").ToArray();

    // ---- 日期分組 ----

    [Fact]
    public void BucketOf_AtAndAroundMidnight_FollowsTheLocalDate()
    {
        var zone = HistoryTestSupport.Zone(8);
        var now = new DateTimeOffset(2026, 10, 21, 0, 0, 0, TimeSpan.FromHours(8));   // 剛過午夜：今天

        Assert.Equal(HistoryBucket.Today, HistoryGrouping.BucketOf(new DateTimeOffset(2026, 10, 21, 0, 0, 0, TimeSpan.FromHours(8)), now, zone));
        Assert.Equal(HistoryBucket.Yesterday, HistoryGrouping.BucketOf(new DateTimeOffset(2026, 10, 20, 23, 59, 59, TimeSpan.FromHours(8)), now, zone));
    }

    [Fact]
    public void BucketOf_UsesTheLocalZone_NotUtc()
    {
        // 本地（UTC+8）now 是 10/21 中午、更新於 10/21 凌晨 00:10：本地同一天＝今天；
        // 若誤用 UTC，now 是 10/21 04:00、更新是 10/20 16:10，會變成昨天
        var zone = HistoryTestSupport.Zone(8);
        var now = new DateTimeOffset(2026, 10, 21, 12, 0, 0, TimeSpan.FromHours(8));
        var updated = new DateTimeOffset(2026, 10, 21, 0, 10, 0, TimeSpan.FromHours(8));

        Assert.Equal(HistoryBucket.Today, HistoryGrouping.BucketOf(updated, now, zone));
        Assert.Equal(HistoryBucket.Yesterday, HistoryGrouping.BucketOf(updated, now, TimeZoneInfo.Utc));
    }

    [Fact]
    public void BucketOf_DayEdges_AreSevenAndThirtyDays()
    {
        var zone = TimeZoneInfo.Utc;
        var now = new DateTimeOffset(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);
        HistoryBucket At(int daysAgo) => HistoryGrouping.BucketOf(now.AddDays(-daysAgo), now, zone);

        Assert.Equal(HistoryBucket.Today, At(0));
        Assert.Equal(HistoryBucket.Yesterday, At(1));
        Assert.Equal(HistoryBucket.Last7Days, At(2));
        Assert.Equal(HistoryBucket.Last7Days, At(7));
        Assert.Equal(HistoryBucket.Last30Days, At(8));
        Assert.Equal(HistoryBucket.Last30Days, At(30));
        Assert.Equal(HistoryBucket.Older, At(31));
        Assert.Equal(HistoryBucket.Today, HistoryGrouping.BucketOf(now.AddHours(2), now, zone));   // 時鐘誤差：未來歸今天
    }

    [Fact]
    public async Task Groups_SplitByDate_InOrder_AndSkipEmptyGroups()
    {
        var store = new StaticListStore();
        store.Add("today", "今天的", Now.AddHours(-1));
        store.Add("yesterday", "昨天的", Now.AddDays(-1).AddHours(-1));
        store.Add("week", "一週內", Now.AddDays(-3));
        store.Add("month", "一個月內", Now.AddDays(-20));
        store.Add("old", "很久以前", Now.AddDays(-100));
        var rig = CreateRig(store);

        await rig.Vm.RefreshAsync(null);

        Assert.Equal(new[] { Strings.History_GroupToday, Strings.History_GroupYesterday, Strings.History_GroupLast7,
            Strings.History_GroupLast30, Strings.History_GroupOlder }, GroupTitles(rig.Vm));
        Assert.All(rig.Vm.Groups, g => Assert.Single(g.Items));
        // 列也跟著攤平：標題列在前、對話列在後
        Assert.IsType<HistoryGroupHeader>(rig.Vm.Rows[0]);
        Assert.Equal(10, rig.Vm.Rows.Count);
    }

    [Fact]
    public async Task Groups_WithOnlyOneBucket_ShowOnlyThatGroup()
    {
        var store = new StaticListStore();
        store.Add("a", "只有今天", Now.AddMinutes(-5));
        store.Add("b", "也是今天", Now.AddMinutes(-9));
        var rig = CreateRig(store);

        await rig.Vm.RefreshAsync(null);

        Assert.Equal(new[] { Strings.History_GroupToday }, GroupTitles(rig.Vm));
        Assert.Equal(2, rig.Vm.Groups[0].Items.Count);
    }

    // ---- 搜尋：節流、取消、不分組、清除 ----

    [Fact]
    public async Task Search_IsThrottled_UntilTheDebounceElapses()
    {
        var store = new StaticListStore();
        store.Add("r", "報告", Now);
        var rig = CreateRig(store);

        rig.Vm.SearchText = "報";
        Assert.True(rig.Vm.IsSearching);
        rig.Time.Advance(TimeSpan.FromMilliseconds(249));
        await Task.Delay(30);
        Assert.Empty(store.SearchedQueries);

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await SettingsHost.WaitUntil(() => !rig.Vm.IsSearching);
        Assert.Equal(new[] { "報" }, store.SearchedQueries);
    }

    [Fact]
    public async Task Search_TypingAgain_CancelsThePreviousQuery_AndAnOldResultNeverWins()
    {
        var store = new StaticListStore();
        var pending = new Dictionary<string, (TaskCompletionSource<IReadOnlyList<ConversationSearchHit>> Done, CancellationToken Token)>(StringComparer.Ordinal);
        store.SearchHook = (query, _, ct) =>
        {
            // 模擬不理會取消的儲存：舊查詢之後照樣完成，VM 必須自己丟掉
            var done = new TaskCompletionSource<IReadOnlyList<ConversationSearchHit>>();
            pending[query] = (done, ct);
            return done.Task;
        };
        var rig = CreateRig(store);
        var old = new Conversation("old", "舊結果", Now, Now);
        var newer = new Conversation("new", "新結果", Now, Now);

        rig.Vm.SearchText = "報";
        rig.Time.Advance(TimeSpan.FromMilliseconds(250));
        await SettingsHost.WaitUntil(() => pending.ContainsKey("報"));

        rig.Vm.SearchText = "報告";
        rig.Time.Advance(TimeSpan.FromMilliseconds(250));
        await SettingsHost.WaitUntil(() => pending.ContainsKey("報告"));

        Assert.True(pending["報"].Token.IsCancellationRequested);
        pending["報告"].Done.SetResult([new ConversationSearchHit(newer, "")]);
        await SettingsHost.WaitUntil(() => !rig.Vm.IsSearching);
        pending["報"].Done.SetResult([new ConversationSearchHit(old, "")]);   // 舊結果晚到
        await Task.Delay(30);

        Assert.Equal(new[] { "new" }, rig.Vm.Items.Select(i => i.Id).ToArray());
    }

    [Fact]
    public async Task Search_ResultsAreNotGrouped_ButShowACount()
    {
        var store = new StaticListStore();
        store.Add("1", "報告一", Now.AddDays(-40));
        store.Add("2", "報告二", Now.AddHours(-1));
        store.Add("3", "週報", Now.AddDays(-3));
        store.Add("4", "無關", Now);
        var rig = CreateRig(store);

        rig.Vm.SearchText = "報";
        rig.Time.Advance(TimeSpan.FromMilliseconds(250));
        await SettingsHost.WaitUntil(() => !rig.Vm.IsSearching);

        var group = Assert.Single(rig.Vm.Groups);
        Assert.Equal(string.Format(Strings.History_ResultsFormat, 3), group.Title);
        Assert.Equal(3, group.Items.Count);
        Assert.False(rig.Vm.IsEmpty);
        Assert.False(rig.Vm.HasMore);
    }

    [Fact]
    public async Task Search_AtTheLimit_SaysOnlyTheFirstFewAreShown()
    {
        var store = new StaticListStore();
        for (var i = 0; i < 4; i++)
            store.Add($"c{i}", $"報告{i}", Now.AddMinutes(-i));
        var rig = CreateRig(store, new HistoryOptions { SearchLimit = 3 });

        rig.Vm.SearchText = "報";
        rig.Time.Advance(TimeSpan.FromMilliseconds(250));
        await SettingsHost.WaitUntil(() => !rig.Vm.IsSearching);

        Assert.Equal(string.Format(Strings.History_ResultsCappedFormat, 3), rig.Vm.Groups[0].Title);
        Assert.Equal(3, rig.Vm.Items.Count);
    }

    [Fact]
    public async Task Search_WithNoMatch_ShowsTheNoResultsText()
    {
        var store = new StaticListStore();
        store.Add("1", "報告", Now);
        var rig = CreateRig(store);

        rig.Vm.SearchText = "  不存在  ";
        rig.Time.Advance(TimeSpan.FromMilliseconds(250));
        await SettingsHost.WaitUntil(() => !rig.Vm.IsSearching);

        Assert.Empty(rig.Vm.Groups);
        Assert.True(rig.Vm.ShowNoResults);
        Assert.False(rig.Vm.IsEmpty);
        Assert.Equal(string.Format(Strings.History_NoResultsFormat, "不存在"), rig.Vm.NoResultsText);
    }

    [Fact]
    public async Task Search_WhitespaceOnly_IsBrowseMode_AndNeverQueries()
    {
        var store = new StaticListStore();
        store.Add("1", "報告", Now);
        var rig = CreateRig(store);

        rig.Vm.SearchText = "   ";
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(30);

        Assert.False(rig.Vm.IsSearchMode);
        Assert.Empty(store.SearchedQueries);
    }

    [Fact]
    public async Task ClearingTheSearch_ReturnsToTheGroupedList()
    {
        var store = new StaticListStore();
        store.Add("1", "報告", Now);
        store.Add("2", "舊的", Now.AddDays(-60));
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);

        rig.Vm.SearchText = "報";
        rig.Time.Advance(TimeSpan.FromMilliseconds(250));
        await SettingsHost.WaitUntil(() => !rig.Vm.IsSearching && rig.Vm.Items.Count == 1);
        Assert.False(rig.Vm.Groups[0].Title is null);

        rig.Vm.SearchText = "";
        await SettingsHost.WaitUntil(() => rig.Vm.Items.Count == 2);

        Assert.False(rig.Vm.IsSearchMode);
        Assert.Equal(new[] { Strings.History_GroupToday, Strings.History_GroupOlder }, GroupTitles(rig.Vm));
        Assert.False(rig.Vm.ShowNoResults);
    }

    // ---- 分頁 ----

    [Fact]
    public async Task LoadMore_AppendsPages_WithoutDuplicates_AndStopsAtTheEnd()
    {
        var store = new StaticListStore();
        for (var i = 0; i < 120; i++)
            store.Add($"c{i:000}", $"對話 {i}", Now.AddMinutes(-i));
        var rig = CreateRig(store);

        await rig.Vm.RefreshAsync(null);
        Assert.Equal(50, rig.Vm.Items.Count);
        Assert.True(rig.Vm.HasMore);

        await rig.Vm.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(100, rig.Vm.Items.Count);
        Assert.True(rig.Vm.HasMore);

        await rig.Vm.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(120, rig.Vm.Items.Count);
        Assert.False(rig.Vm.HasMore);
        Assert.False(rig.Vm.LoadMoreCommand.CanExecute(null));
        Assert.Equal(120, rig.Vm.Items.Select(i => i.Id).Distinct().Count());
    }

    [Fact]
    public async Task LoadMore_CalledTwiceAtOnce_DoesNotDuplicate()
    {
        var store = new StaticListStore();
        for (var i = 0; i < 60; i++)
            store.Add($"c{i:000}", $"對話 {i}", Now.AddMinutes(-i));
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);

        var first = rig.Vm.LoadMoreCommand.ExecuteAsync(null);
        var second = rig.Vm.LoadMoreCommand.ExecuteAsync(null);
        await Task.WhenAll(first, second);

        Assert.Equal(60, rig.Vm.Items.Count);
        Assert.Equal(60, rig.Vm.Items.Select(i => i.Id).Distinct().Count());
    }

    [Fact]
    public async Task LoadMore_IsNotAvailableWhileSearching()
    {
        var store = new StaticListStore();
        for (var i = 0; i < 60; i++)
            store.Add($"c{i:000}", $"報告 {i}", Now.AddMinutes(-i));
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);
        Assert.True(rig.Vm.HasMore);

        rig.Vm.SearchText = "報";
        Assert.False(rig.Vm.LoadMoreCommand.CanExecute(null));
        Assert.False(rig.Vm.HasMore);
    }

    // ---- 改名 ----

    [Fact]
    public async Task Rename_TrimsTheTitle_PersistsIt_AndTellsTheWorkbench()
    {
        var store = new StaticListStore();
        store.Add("c1", "舊標題", Now);
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);
        var item = rig.Vm.Items[0];

        rig.Vm.RenameCommand.Execute(item);
        Assert.True(item.IsEditing);
        Assert.Equal("舊標題", item.EditText);
        item.EditText = "  新標題  ";
        await rig.Vm.CommitRenameCommand.ExecuteAsync(item);

        Assert.False(item.IsEditing);
        Assert.Equal("新標題", item.Title);
        Assert.Equal("新標題", store.Get("c1").Title);
        Assert.Equal(new[] { ("c1", "新標題") }, rig.Host.Renamed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("舊標題")]
    public async Task Rename_BlankOrUnchanged_IsTreatedAsCancel_AndWritesNothing(string input)
    {
        var store = new StaticListStore();
        store.Add("c1", "舊標題", Now);
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);
        var item = rig.Vm.Items[0];

        rig.Vm.RenameCommand.Execute(item);
        item.EditText = input;
        await rig.Vm.CommitRenameCommand.ExecuteAsync(item);

        Assert.False(item.IsEditing);
        Assert.Equal("舊標題", store.Get("c1").Title);
        Assert.Empty(rig.Host.Renamed);
    }

    [Fact]
    public async Task Rename_Escape_CancelsWithoutWriting()
    {
        var store = new StaticListStore();
        store.Add("c1", "舊標題", Now);
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);
        var item = rig.Vm.Items[0];

        rig.Vm.RenameCommand.Execute(item);
        item.EditText = "改了一半";
        rig.Vm.CancelRenameCommand.Execute(item);

        Assert.False(item.IsEditing);
        Assert.Equal("舊標題", item.Title);
        Assert.Equal("舊標題", store.Get("c1").Title);
    }

    [Fact]
    public async Task Rename_LongTitle_IsClippedTo60Characters()
    {
        var store = new StaticListStore();
        store.Add("c1", "舊", Now);
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);
        var item = rig.Vm.Items[0];

        rig.Vm.RenameCommand.Execute(item);
        item.EditText = new string('長', 75);
        await rig.Vm.CommitRenameCommand.ExecuteAsync(item);

        Assert.Equal(new string('長', 60), item.Title);
        Assert.Equal(new string('長', 60), store.Get("c1").Title);
    }

    [Theory]
    [InlineData("  標題  ", "標題")]
    [InlineData("", null)]
    [InlineData(" \t\r\n ", null)]
    [InlineData(null, null)]
    public void NormalizeTitle_TrimsAndRejectsBlank(string? input, string? expected) =>
        Assert.Equal(expected, HistoryViewModel.NormalizeTitle(input, 60));

    [Fact]
    public void NormalizeTitle_ClipsByCharacter_NotByUtf16Unit()
    {
        // 🇹🇼 是兩個字元，不能切開；每個 emoji 算一個字
        var input = string.Concat(Enumerable.Repeat("😀", 61));
        var clipped = HistoryViewModel.NormalizeTitle(input, 60);

        Assert.Equal(string.Concat(Enumerable.Repeat("😀", 60)), clipped);
    }

    [Fact]
    public async Task Rename_WhileResponding_IsAllowed()
    {
        var store = new StaticListStore();
        store.Add("c1", "舊", Now);
        var rig = CreateRig(store, responding: true, current: "c1");
        await rig.Vm.RefreshAsync("c1");
        var item = rig.Vm.Items[0];

        rig.Vm.RenameCommand.Execute(item);
        item.EditText = "回應中改的";
        await rig.Vm.CommitRenameCommand.ExecuteAsync(item);

        Assert.Equal("回應中改的", store.Get("c1").Title);
    }

    [Fact]
    public async Task Rename_OnlyOneRowIsEditedAtATime()
    {
        var store = new StaticListStore();
        store.Add("a", "甲", Now);
        store.Add("b", "乙", Now.AddMinutes(-1));
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);

        rig.Vm.RenameCommand.Execute(rig.Vm.Items[0]);
        rig.Vm.RenameCommand.Execute(rig.Vm.Items[1]);

        Assert.False(rig.Vm.Items[0].IsEditing);
        Assert.True(rig.Vm.Items[1].IsEditing);
    }

    // ---- 刪除 ----

    [Fact]
    public async Task Delete_AsksFirst_WithTheExplanation_ThenDeletesFromTheStore()
    {
        var store = new StaticListStore();
        store.Add("a", "要刪的", Now);
        store.Add("b", "留著", Now.AddMinutes(-1));
        var rig = CreateRig(store, current: "b");
        await rig.Vm.RefreshAsync("b");

        await rig.Vm.DeleteCommand.ExecuteAsync(rig.Vm.Items[0]);

        var asked = Assert.Single(rig.Confirm.Asked);
        Assert.Contains("要刪的", asked.Message);
        Assert.Contains("無法復原", asked.Message);
        Assert.Contains("檔案清單與圖片附件", asked.Message);
        Assert.Equal(Strings.Confirm_Delete, asked.ConfirmText);
        Assert.Equal(new[] { "b" }, store.All().Select(c => c.Id).ToArray());
        Assert.Equal(new[] { "b" }, rig.Vm.Items.Select(i => i.Id).ToArray());
        Assert.Equal(new[] { ("a", (string?)null) }, rig.Host.Deleted);
        Assert.Equal("b", rig.Host.CurrentConversationId);   // 刪的不是目前的對話，不切換
    }

    [Fact]
    public async Task Delete_Declined_KeepsEverything()
    {
        var store = new StaticListStore();
        store.Add("a", "留著", Now);
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);
        rig.Confirm.Answer = false;

        await rig.Vm.DeleteCommand.ExecuteAsync(rig.Vm.Items[0]);

        Assert.Single(store.All());
        Assert.Single(rig.Vm.Items);
        Assert.Empty(rig.Host.Deleted);
    }

    [Fact]
    public async Task Delete_TheCurrentConversation_PassesTheNextOneInTheList()
    {
        var store = new StaticListStore();
        store.Add("a", "目前的", Now);
        store.Add("b", "下一則", Now.AddMinutes(-1));
        store.Add("c", "再下一則", Now.AddMinutes(-2));
        var rig = CreateRig(store, current: "a");
        await rig.Vm.RefreshAsync("a");

        await rig.Vm.DeleteCommand.ExecuteAsync(rig.Vm.Items[0]);

        Assert.Equal(new[] { ("a", (string?)"b") }, rig.Host.Deleted);
        Assert.DoesNotContain(rig.Vm.Items, i => i.Id == "a");
    }

    [Fact]
    public async Task Delete_TheLastOne_PassesNoNext_SoTheWorkbenchOpensANewOne()
    {
        var store = new StaticListStore();
        store.Add("a", "唯一的", Now);
        var rig = CreateRig(store, current: "a");
        await rig.Vm.RefreshAsync("a");

        await rig.Vm.DeleteCommand.ExecuteAsync(rig.Vm.Items[0]);

        Assert.Equal(new[] { ("a", (string?)null) }, rig.Host.Deleted);
        Assert.Empty(rig.Vm.Items);
        Assert.True(rig.Vm.IsEmpty);
    }

    [Fact]
    public async Task Delete_IsBlocked_WhileResponding_WithAReason()
    {
        var store = new StaticListStore();
        store.Add("a", "回應中", Now);
        store.Add("b", "另一則", Now.AddMinutes(-1));
        var host = new FakeHistoryHost { IsResponding = true, CurrentConversationId = "a" };
        var vm = new HistoryViewModel(store, host, new ManualTimeProvider(Now), null, HistoryTestSupport.Deletion(store), new FakeConfirmService());
        await vm.RefreshAsync("a");

        Assert.False(vm.DeleteCommand.CanExecute(vm.Items[0]));
        Assert.False(vm.DeleteCommand.CanExecute(vm.Items[1]));   // 回應中就整體停用（清附件的時機）
        Assert.True(vm.Items[0].DeleteBlocked);
        Assert.Equal(Strings.History_DeleteBlocked, vm.Items[0].DeleteTip);

        host.IsResponding = false;
        vm.HostStateChanged();

        Assert.True(vm.DeleteCommand.CanExecute(vm.Items[0]));
        Assert.False(vm.Items[0].DeleteBlocked);
        Assert.Equal("", vm.Items[0].DeleteTip);
    }

    [Fact]
    public async Task Delete_WithoutTheService_IsNotAvailable()
    {
        var store = new StaticListStore();
        store.Add("a", "沒有刪除服務", Now);
        var rig = CreateRig(store, withDeletion: false);
        await rig.Vm.RefreshAsync(null);

        Assert.False(rig.Vm.DeleteCommand.CanExecute(rig.Vm.Items[0]));
    }

    // ---- 選取與目前對話 ----

    [Fact]
    public async Task SelectingAnItem_OpensIt_AndRefreshDoesNotOpenAnything()
    {
        var store = new StaticListStore();
        store.Add("a", "甲", Now);
        store.Add("b", "乙", Now.AddMinutes(-1));
        var rig = CreateRig(store, current: "a");
        await rig.Vm.RefreshAsync("a");
        Assert.Same(rig.Vm.Items[0], rig.Vm.SelectedItem);   // 目前的對話預先選取，不會開啟

        rig.Vm.SelectedItem = rig.Vm.Items[1];
        await Task.Delay(20);

        Assert.Equal(new[] { "b" }, rig.Host.Opened);
    }

    [Fact]
    public async Task Refresh_MarksOnlyTheCurrentConversation()
    {
        var store = new StaticListStore();
        store.Add("a", "甲", Now);
        store.Add("b", "乙", Now.AddMinutes(-1));
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync("b");

        Assert.False(rig.Vm.Items[0].IsCurrent);
        Assert.True(rig.Vm.Items[1].IsCurrent);
        Assert.Empty(rig.Host.Opened);   // 重新整理不會開啟任何對話
    }

    [Fact]
    public void Highlight_MarksEveryCaseInsensitiveHit()
    {
        var parts = ConversationListItem.Highlight("Report 週報 report", "REPORT");

        Assert.Equal(new[] { ("Report", true), (" 週報 ", false), ("report", true) },
            parts.Select(p => (p.Text, p.Hit)).ToArray());
    }

    [Fact]
    public void Highlight_WithoutAQuery_IsOnePlainPart()
    {
        var parts = ConversationListItem.Highlight("沒有查詢", "");
        Assert.Equal(new[] { ("沒有查詢", false) }, parts.Select(p => (p.Text, p.Hit)).ToArray());
    }

    // ---- 支線（M36）：掛在主線底下 ----

    private sealed record BranchRig(HistoryViewModel Vm, InMemoryConversationStore Store, InMemoryBranchStore Branches, FakeHistoryHost Host, ManualTimeProvider Time);

    private static BranchRig CreateBranchRig(HistoryOptions? options = null)
    {
        var store = new InMemoryConversationStore();
        var branches = new InMemoryBranchStore();
        var host = new FakeHistoryHost();
        var time = new ManualTimeProvider(Now);
        var vm = new HistoryViewModel(store, host, time, options, HistoryTestSupport.Deletion(store), new FakeConfirmService(), branches: branches);
        return new BranchRig(vm, store, branches, host, time);
    }

    /// <summary>建一則有訊息的主線（只有有訊息的對話才會列在清單裡）。</summary>
    private static async Task<Conversation> AddRootAsync(BranchRig rig, string title)
    {
        var conversation = await rig.Store.CreateAsync(title);
        await rig.Store.AppendMessageAsync(conversation.Id,
            new ChatMessage(ChatMessage.NewId(), ChatRole.User, [new Lumi.Core.Chat.TextBlock(title)], DateTimeOffset.UtcNow));
        return conversation;
    }

    /// <summary>建一條支線：支線那則對話加上支線列。建立時間由參數指定，排序才可預期。</summary>
    private static async Task<Conversation> AddBranchAsync(BranchRig rig, string title, string parentId, string rootId, int depth,
        DateTimeOffset createdAt, BranchStatus status = BranchStatus.Active)
    {
        var conversation = await rig.Store.CreateAsync(title, ConversationKind.Branch);
        await rig.Branches.AddAsync(new Branch(conversation.Id, parentId, rootId, depth, "fork-message", "分岔的回答",
            createdAt, null, status, null, null, createdAt, status == BranchStatus.Active ? null : createdAt));
        return conversation;
    }

    private static string[] ListedTitles(HistoryViewModel vm) => vm.Rows.OfType<ConversationListItem>().Select(i => i.Title).ToArray();

    private static ConversationListItem RowTitled(HistoryViewModel vm, string title) =>
        vm.Rows.OfType<ConversationListItem>().Single(i => i.Title == title);

    [Fact]
    public async Task Branches_follow_their_root()
    {
        var rig = CreateBranchRig();
        var a = await AddRootAsync(rig, "主線 A");
        await Task.Delay(3);
        var b = await AddRootAsync(rig, "主線 B");   // 比較新：排在前面
        await AddBranchAsync(rig, "A 的支線", a.Id, a.Id, 1, Now);
        await AddBranchAsync(rig, "B 的支線", b.Id, b.Id, 1, Now);
        await rig.Vm.RefreshAsync(null);

        Assert.Equal(new[] { "主線 B", "B 的支線", "主線 A", "A 的支線" }, ListedTitles(rig.Vm));
    }

    [Fact]
    public async Task Second_level_follows_first_level()
    {
        var rig = CreateBranchRig();
        var root = await AddRootAsync(rig, "主線");
        var first = await AddBranchAsync(rig, "第一層 甲", root.Id, root.Id, 1, Now);
        await AddBranchAsync(rig, "第一層 丙", root.Id, root.Id, 1, Now.AddMinutes(1));
        await AddBranchAsync(rig, "第二層 乙", first.Id, root.Id, 2, Now.AddMinutes(5));   // 雖然建立得最晚，仍緊接在甲後面
        await rig.Vm.RefreshAsync(null);

        Assert.Equal(new[] { "主線", "第一層 甲", "第二層 乙", "第一層 丙" }, ListedTitles(rig.Vm));
        Assert.Equal(2, RowTitled(rig.Vm, "第二層 乙").Depth);
        Assert.Equal(1, RowTitled(rig.Vm, "第一層 甲").Depth);
    }

    [Fact]
    public async Task Branch_rows_have_no_menu_and_time()
    {
        var rig = CreateBranchRig();
        var root = await AddRootAsync(rig, "主線");
        await AddBranchAsync(rig, "支線", root.Id, root.Id, 1, Now);
        await rig.Vm.RefreshAsync(null);
        var branch = RowTitled(rig.Vm, "支線");

        Assert.True(branch.IsBranch);
        Assert.Equal("", branch.TimeText);
        Assert.True(rig.Vm.DeleteCommand.CanExecute(RowTitled(rig.Vm, "主線")));   // 對照：主線列可以刪除
        Assert.False(rig.Vm.DeleteCommand.CanExecute(branch));
        rig.Vm.RenameCommand.Execute(branch);
        Assert.False(branch.IsEditing);
        Assert.Equal("支線", branch.Title);
    }

    [Fact]
    public async Task Search_mode_has_no_branches()
    {
        var rig = CreateBranchRig();
        var root = await AddRootAsync(rig, "報告主線");
        await AddBranchAsync(rig, "報告支線", root.Id, root.Id, 1, Now);
        await rig.Vm.RefreshAsync(null);
        Assert.Equal(new[] { "報告主線", "報告支線" }, ListedTitles(rig.Vm));   // 瀏覽時列出支線

        rig.Vm.SearchText = "報告";
        rig.Time.Advance(TimeSpan.FromMilliseconds(250));
        await SettingsHost.WaitUntil(() => !rig.Vm.IsSearching);

        Assert.Equal(new[] { "報告主線" }, ListedTitles(rig.Vm));
        Assert.DoesNotContain(rig.Vm.Rows.OfType<ConversationListItem>(), i => i.IsBranch);
    }

    [Fact]
    public async Task Paging_counts_roots_only()
    {
        var rig = CreateBranchRig(new HistoryOptions { PageSize = 2 });
        var r1 = await AddRootAsync(rig, "一");
        await Task.Delay(3);
        var r2 = await AddRootAsync(rig, "二");
        await Task.Delay(3);
        await AddRootAsync(rig, "三");
        await AddBranchAsync(rig, "一的支線", r1.Id, r1.Id, 1, Now);
        await AddBranchAsync(rig, "二的支線", r2.Id, r2.Id, 1, Now);
        await rig.Vm.RefreshAsync(null);

        // 第一頁兩筆主線（三、二）；支線不佔頁數，所以「二的支線」也列得出來
        Assert.Equal(2, rig.Vm.Items.Count);
        Assert.True(rig.Vm.HasMore);
        Assert.Contains("二的支線", ListedTitles(rig.Vm));

        await rig.Vm.LoadMoreCommand.ExecuteAsync(null);

        Assert.Equal(3, rig.Vm.Items.Count);
        Assert.False(rig.Vm.HasMore);
        Assert.Contains("一的支線", ListedTitles(rig.Vm));
    }

    [Fact]
    public async Task Abandoned_title_is_muted()
    {
        var rig = CreateBranchRig();
        var root = await AddRootAsync(rig, "主線");
        await AddBranchAsync(rig, "放棄的", root.Id, root.Id, 1, Now, BranchStatus.Abandoned);
        await AddBranchAsync(rig, "帶回的", root.Id, root.Id, 1, Now.AddMinutes(1), BranchStatus.Merged);
        await AddBranchAsync(rig, "進行中的", root.Id, root.Id, 1, Now.AddMinutes(2));
        await rig.Vm.RefreshAsync(null);

        Assert.True(RowTitled(rig.Vm, "放棄的").IsMutedTitle);
        Assert.Equal(Strings.Branch_StatusAbandoned, RowTitled(rig.Vm, "放棄的").StatusText);
        Assert.False(RowTitled(rig.Vm, "帶回的").IsMutedTitle);
        Assert.Equal(Strings.Branch_StatusMerged, RowTitled(rig.Vm, "帶回的").StatusText);
        Assert.False(RowTitled(rig.Vm, "進行中的").IsMutedTitle);
        Assert.Equal(Strings.Branch_StatusActive, RowTitled(rig.Vm, "進行中的").StatusText);
    }

    [Fact]
    public async Task Click_branch_opens_it()
    {
        var rig = CreateBranchRig();
        var root = await AddRootAsync(rig, "主線");
        var branch = await AddBranchAsync(rig, "支線", root.Id, root.Id, 1, Now);
        await rig.Vm.RefreshAsync(null);

        rig.Vm.SelectedItem = RowTitled(rig.Vm, "支線");

        Assert.Equal(new[] { branch.Id }, rig.Host.Opened);
    }

    // ---- FT-11：研究本圖示 ----

    [Fact]
    public async Task Item_ShowsContextNoteFlag_FromStore()
    {
        var store = new StaticListStore();
        store.Add("with", "有研究本", Now.AddHours(-1), hasContextNote: true);
        store.Add("without", "沒有", Now.AddHours(-2));
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);

        Assert.True(rig.Vm.Items.Single(i => i.Id == "with").HasContextNote);
        Assert.False(rig.Vm.Items.Single(i => i.Id == "without").HasContextNote);
    }

    [Fact]
    public async Task MarkHasContextNote_UpdatesExistingRow()
    {
        var store = new StaticListStore();
        store.Add("with", "有研究本", Now.AddHours(-1));
        store.Add("without", "沒有", Now.AddHours(-2));
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);

        rig.Vm.MarkHasContextNote("with");

        Assert.True(rig.Vm.Items.Single(i => i.Id == "with").HasContextNote);
        Assert.False(rig.Vm.Items.Single(i => i.Id == "without").HasContextNote);
    }

    // ---- 釘選（FT-10） ----

    [Fact]
    public async Task PinnedConversations_AppearInPinnedGroup_AboveDates()
    {
        var store = new StaticListStore();
        store.Add("old", "很久以前的釘選", Now.AddDays(-100));
        store.Add("today", "今天的對話", Now.AddMinutes(-5));
        store.PinClock = () => Now;
        await store.SetPinnedAsync("old", true);
        var rig = CreateRig(store);

        await rig.Vm.RefreshAsync(null);

        Assert.Equal(Strings.History_GroupPinned, GroupTitles(rig.Vm)[0]);
        Assert.Equal(new[] { "old" }, rig.Vm.Groups[0].Items.Select(i => i.Id));
        Assert.Equal(Strings.History_GroupToday, GroupTitles(rig.Vm)[1]);
        Assert.True(rig.Vm.Items.Single(i => i.Id == "old").IsPinned);
    }

    [Fact]
    public async Task PinnedConversation_NotRepeatedInDateGroup()
    {
        var store = new StaticListStore();
        store.Add("a", "釘選的", Now.AddMinutes(-5));
        store.Add("b", "沒釘選的", Now.AddMinutes(-9));
        await store.SetPinnedAsync("a", true);
        var rig = CreateRig(store);

        await rig.Vm.RefreshAsync(null);

        Assert.Equal(1, rig.Vm.Groups.SelectMany(g => g.Items).Count(i => i.Id == "a"));
        Assert.Equal(new[] { "b" }, rig.Vm.Groups.Last().Items.Select(i => i.Id));
    }

    [Fact]
    public async Task LoadMore_SkipsPinned()
    {
        var store = new StaticListStore();
        for (var i = 0; i < 120; i++)
            store.Add($"c{i:000}", $"對話 {i}", Now.AddMinutes(-i));
        await store.SetPinnedAsync("c060", true);   // 第二頁的對話釘選了：第一頁不列它，載入更多也不能再列一次
        var rig = CreateRig(store);

        await rig.Vm.RefreshAsync(null);
        await rig.Vm.LoadMoreCommand.ExecuteAsync(null);

        Assert.Equal(1, rig.Vm.Items.Count(i => i.Id == "c060"));
        Assert.Equal(100, rig.Vm.Items.Count);
        Assert.Equal(100, rig.Vm.Items.Select(i => i.Id).Distinct().Count());
    }

    [Fact]
    public async Task TogglePin_PinsAndRefreshes()
    {
        var store = new StaticListStore();
        store.Add("a", "今天", Now.AddMinutes(-5));
        store.Add("b", "昨天", Now.AddDays(-1).AddMinutes(-5));
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);

        await rig.Vm.TogglePinCommand.ExecuteAsync(rig.Vm.Items.Single(i => i.Id == "b"));

        Assert.Equal(Strings.History_GroupPinned, GroupTitles(rig.Vm)[0]);
        Assert.Equal(new[] { "b" }, rig.Vm.Groups[0].Items.Select(i => i.Id));
        Assert.True(rig.Vm.Items.Single(i => i.Id == "b").IsPinned);
        Assert.Equal(string.Empty, rig.Vm.PinError);
    }

    [Fact]
    public async Task TogglePin_Unpins()
    {
        var store = new StaticListStore();
        store.Add("a", "今天", Now.AddMinutes(-5));
        store.Add("b", "昨天", Now.AddDays(-1).AddMinutes(-5));
        await store.SetPinnedAsync("b", true);
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);

        await rig.Vm.TogglePinCommand.ExecuteAsync(rig.Vm.Items.Single(i => i.Id == "b"));

        Assert.DoesNotContain(Strings.History_GroupPinned, GroupTitles(rig.Vm));
        Assert.False(rig.Vm.Items.Single(i => i.Id == "b").IsPinned);
    }

    [Fact]
    public async Task SearchMode_KeepsOrder_AndShowsPinFlag()
    {
        var store = new StaticListStore();
        store.Add("a", "報告甲", Now.AddHours(-1));
        store.Add("b", "報告乙", Now.AddHours(-2));
        await store.SetPinnedAsync("b", true);
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);

        rig.Vm.SearchText = "報";
        rig.Time.Advance(TimeSpan.FromMilliseconds(250));
        await SettingsHost.WaitUntil(() => !rig.Vm.IsSearching);

        // 搜尋不把釘選的排前面：照更新時間的順序，只有圖釘不同
        Assert.Equal(new[] { "a", "b" }, rig.Vm.Items.Select(i => i.Id));
        Assert.False(rig.Vm.Items.Single(i => i.Id == "a").IsPinned);
        Assert.True(rig.Vm.Items.Single(i => i.Id == "b").IsPinned);
        Assert.DoesNotContain(Strings.History_GroupPinned, GroupTitles(rig.Vm));
    }

    [Fact]
    public void SpriteConversation_CannotBePinned()
    {
        var rig = CreateRig();
        var sprite = new ConversationListItem("sprite", "小精靈", "", false) { IsSprite = true };
        var branch = new ConversationListItem("branch", "支線", "", false) { Depth = 1 };

        Assert.False(rig.Vm.TogglePinCommand.CanExecute(sprite));
        Assert.False(rig.Vm.TogglePinCommand.CanExecute(branch));
        Assert.False(rig.Vm.TogglePinCommand.CanExecute(null));
    }

    [Fact]
    public async Task TogglePin_Failure_ShowsError()
    {
        var store = new StaticListStore();
        store.Add("a", "今天", Now.AddMinutes(-5));
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);
        store.FailPin = true;

        await rig.Vm.TogglePinCommand.ExecuteAsync(rig.Vm.Items.Single());

        Assert.Equal(Strings.History_PinFailed, rig.Vm.PinError);
        Assert.True(rig.Vm.HasPinError);
        Assert.False(rig.Vm.Items.Single().IsPinned);
        Assert.Equal(new[] { "a" }, rig.Vm.Groups.Single().Items.Select(i => i.Id));
    }

    [Fact]
    public async Task MarkHasContextNote_UnknownId_IsIgnored()
    {
        var store = new StaticListStore();
        store.Add("a", "對話", Now.AddHours(-1));
        var rig = CreateRig(store);
        await rig.Vm.RefreshAsync(null);

        rig.Vm.MarkHasContextNote("不存在");

        Assert.False(rig.Vm.Items.Single().HasContextNote);
    }
}
