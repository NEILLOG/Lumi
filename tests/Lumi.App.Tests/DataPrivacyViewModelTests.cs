using CommunityToolkit.Mvvm.Input;
using Lumi.App.Resources;
using Lumi.App.Services;
using Lumi.App.Tests.TestSupport;
using Lumi.App.ViewModels;
using Lumi.Core.Chat;

namespace Lumi.App.Tests;

/// <summary>M20 20C：「資料與隱私」的 ViewModel——開啟與複製、錯誤訊息、大小計算、大小文字、「怎麼控制」的導覽。</summary>
public sealed class DataPrivacyViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lumi-privacy-" + Guid.NewGuid().ToString("N"));

    public DataPrivacyViewModelTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static DataLocation FolderLocation(string id, string path) => new(id, id, "desc", path, IsFile: false);

    private static DataLocation FileLocation(string id, string path) => new(id, id, "desc", path, IsFile: true);

    private static DataLocation NoPathLocation(string id) => new(id, id, "desc", null, IsFile: false);

    private DataPrivacyViewModel NewViewModel(FakeDataLocationProvider provider, FakeFolderOpener folders, FakeClipboardService clipboard) =>
        new(provider, folders, clipboard);

    [Fact]
    public async Task OpenFile_OpensItsParentFolder()
    {
        var folders = new FakeFolderOpener();
        var vm = NewViewModel(new FakeDataLocationProvider(FileLocation("database", Path.Combine(_root, "lumi.db"))), folders, new FakeClipboardService());

        await ((IAsyncRelayCommand)vm.Locations[0].OpenCommand).ExecuteAsync(null);

        Assert.Single(folders.Opened);
        Assert.Equal(_root, folders.Opened[0]);
        Assert.False(vm.MessageIsError);
    }

    [Fact]
    public async Task OpenFolder_OpensItself()
    {
        var folders = new FakeFolderOpener();
        var vm = NewViewModel(new FakeDataLocationProvider(FolderLocation("attachments", _root)), folders, new FakeClipboardService());

        await ((IAsyncRelayCommand)vm.Locations[0].OpenCommand).ExecuteAsync(null);

        Assert.Single(folders.Opened);
        Assert.Equal(_root, folders.Opened[0]);
    }

    [Fact]
    public async Task Copy_PutsThePathOnTheClipboard_AndSaysSo()
    {
        var clipboard = new FakeClipboardService();
        var vm = NewViewModel(new FakeDataLocationProvider(FolderLocation("data", _root)), new FakeFolderOpener(), clipboard);

        await ((IAsyncRelayCommand)vm.Locations[0].CopyCommand).ExecuteAsync(null);

        Assert.Single(clipboard.Texts);
        Assert.Equal(_root, clipboard.Texts[0]);
        Assert.Equal(Strings.Privacy_Copied, vm.Message);
        Assert.True(vm.HasMessage);
        Assert.False(vm.MessageIsError);
    }

    [Fact]
    public async Task OpenFailure_ShowsTheErrorMessage()
    {
        var vm = NewViewModel(new FakeDataLocationProvider(FolderLocation("data", _root)), new FakeFolderOpener(succeeds: false), new FakeClipboardService());

        await ((IAsyncRelayCommand)vm.Locations[0].OpenCommand).ExecuteAsync(null);

        Assert.Equal(Strings.Privacy_OpenFailed, vm.Message);
        Assert.True(vm.MessageIsError);
    }

    [Fact]
    public void LocationWithoutPath_CannotOpenOrCopy()
    {
        var vm = NewViewModel(new FakeDataLocationProvider(NoPathLocation("secrets")), new FakeFolderOpener(), new FakeClipboardService());

        var item = vm.Locations[0];

        Assert.False(item.HasPath);
        Assert.Equal("", item.PathText);
        Assert.False(item.OpenCommand.CanExecute(null));
        Assert.False(item.CopyCommand.CanExecute(null));
    }

    [Fact]
    public async Task RefreshSizes_SumsTheFilesInAFolder()
    {
        var folder = Path.Combine(_root, "attachments");
        Directory.CreateDirectory(Path.Combine(folder, "nested"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "a.bin"), new byte[1000]);
        await File.WriteAllBytesAsync(Path.Combine(folder, "nested", "b.bin"), new byte[2000]);
        var vm = NewViewModel(new FakeDataLocationProvider(FolderLocation("attachments", folder)), new FakeFolderOpener(), new FakeClipboardService());

        await vm.RefreshSizesAsync();

        var item = vm.Locations[0];
        Assert.Equal(string.Format(Strings.Privacy_SizeFormat, "2.9 KB"), item.SizeText);   // 3000 位元組
        Assert.False(item.NotCreated);
    }

    [Fact]
    public async Task RefreshSizes_MissingPath_IsNotCreated()
    {
        var missing = Path.Combine(_root, "not-yet");
        var vm = NewViewModel(new FakeDataLocationProvider(FolderLocation("logs", missing), FileLocation("database", Path.Combine(_root, "lumi.db"))),
            new FakeFolderOpener(), new FakeClipboardService());

        await vm.RefreshSizesAsync();

        Assert.True(vm.Locations[0].NotCreated);
        Assert.Null(vm.Locations[0].SizeText);
        Assert.True(vm.Locations[1].NotCreated);
    }

    [Fact]
    public async Task RefreshSizes_File_UsesItsLength()
    {
        var file = Path.Combine(_root, "lumi.db");
        await File.WriteAllBytesAsync(file, new byte[5 * 1024 * 1024]);
        var vm = NewViewModel(new FakeDataLocationProvider(FileLocation("database", file)), new FakeFolderOpener(), new FakeClipboardService());

        await vm.RefreshSizesAsync();

        Assert.Equal(string.Format(Strings.Privacy_SizeFormat, "5 MB"), vm.Locations[0].SizeText);
        Assert.False(vm.Locations[0].NotCreated);
    }

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(1023L, "1023 B")]
    [InlineData(1024L, "1 KB")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(5L * 1024 * 1024, "5 MB")]
    [InlineData(3L * 1024 * 1024 * 1024, "3 GB")]
    public void FormatSize_Boundaries(long bytes, string expected) =>
        Assert.Equal(expected, DataPrivacyViewModel.FormatSize(bytes));

    [Fact]
    public void GoTo_KnownSection_RaisesNavigateRequested()
    {
        var vm = NewViewModel(new FakeDataLocationProvider(), new FakeFolderOpener(), new FakeClipboardService());
        SettingsSection? requested = null;
        vm.NavigateRequested += section => requested = section;

        vm.GoToCommand.Execute("Memory");

        Assert.Equal(SettingsSection.Memory, requested);
    }

    [Fact]
    public void GoTo_UnknownText_DoesNothing()
    {
        var vm = NewViewModel(new FakeDataLocationProvider(), new FakeFolderOpener(), new FakeClipboardService());
        var raised = false;
        vm.NavigateRequested += _ => raised = true;

        vm.GoToCommand.Execute("不存在的分類");

        Assert.False(raised);
    }

    // ---- 危險區域：全部刪除對話（#23）----

    private sealed class ResetHostStub : IConversationResetHost
    {
        public bool IsResponding { get; set; }

        public int NotifiedCount { get; private set; }

        public Task AllConversationsDeletedAsync()
        {
            NotifiedCount++;
            return Task.CompletedTask;
        }
    }

    private sealed record DeleteAllRig(
        DataPrivacyViewModel Vm, InMemoryConversationStore Store, FakeConfirmService Confirm, FakeScheduledRunService Runs,
        ResetHostStub Host);

    private DeleteAllRig NewDeleteAllRig(bool responding = false)
    {
        var store = new InMemoryConversationStore();
        var sprite = new SpriteConversationService(store);
        var runs = new FakeScheduledRunService();
        var host = new ResetHostStub { IsResponding = responding };
        var service = new DeleteAllConversationsService(store, HistoryTestSupport.Deletion(store), sprite, runs, () => host, new FakeContextNoteWindowService());
        var confirm = new FakeConfirmService();
        var vm = new DataPrivacyViewModel(new FakeDataLocationProvider(), new FakeFolderOpener(), new FakeClipboardService(), service, confirm);
        return new DeleteAllRig(vm, store, confirm, runs, host);
    }

    private static async Task<Conversation> SeedChatAsync(InMemoryConversationStore store, string title)
    {
        var conversation = await store.CreateAsync(title);
        await store.AppendMessageAsync(conversation.Id, new ChatMessage(ChatMessage.NewId(), ChatRole.User, [new TextBlock("內容")], DateTimeOffset.UtcNow));
        return conversation;
    }

    [Fact]
    public void CanDeleteAll_IsFalse_WithoutTheServiceOrTheConfirm()
    {
        var plain = NewViewModel(new FakeDataLocationProvider(), new FakeFolderOpener(), new FakeClipboardService());
        Assert.False(plain.CanDeleteAll);

        var store = new InMemoryConversationStore();
        var service = new DeleteAllConversationsService(store, HistoryTestSupport.Deletion(store), new SpriteConversationService(store),
            new FakeScheduledRunService(), () => new ResetHostStub());
        var withoutConfirm = new DataPrivacyViewModel(new FakeDataLocationProvider(), new FakeFolderOpener(), new FakeClipboardService(), service);
        Assert.False(withoutConfirm.CanDeleteAll);
    }

    [Fact]
    public void CanDeleteAll_IsTrue_WhenWired()
    {
        var rig = NewDeleteAllRig();

        Assert.True(rig.Vm.CanDeleteAll);
        Assert.Equal(Strings.Privacy_DeleteAllButton, rig.Vm.DeleteAllButtonText);
    }

    [Fact]
    public async Task DeleteAll_WhenResponding_ShowsTheReason_AndDoesNotAsk()
    {
        var rig = NewDeleteAllRig(responding: true);
        await SeedChatAsync(rig.Store, "一般對話");

        await rig.Vm.DeleteAllCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Privacy_DeleteAllBlockedResponding, rig.Vm.DeleteAllMessage);
        Assert.True(rig.Vm.DeleteAllMessageIsError);
        Assert.True(rig.Vm.HasDeleteAllMessage);
        Assert.Empty(rig.Confirm.Asked);
        Assert.Single(await rig.Store.ListInventoryAsync());
    }

    [Fact]
    public async Task DeleteAll_WhenScheduleRunning_ShowsTheReason_AndDoesNotAsk()
    {
        var rig = NewDeleteAllRig();
        rig.Runs.HasActiveRuns = true;
        await SeedChatAsync(rig.Store, "一般對話");

        await rig.Vm.DeleteAllCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Privacy_DeleteAllBlockedSchedule, rig.Vm.DeleteAllMessage);
        Assert.True(rig.Vm.DeleteAllMessageIsError);
        Assert.Empty(rig.Confirm.Asked);
    }

    [Fact]
    public async Task DeleteAll_WithNothingToDelete_SaysSo_AndDoesNotAsk()
    {
        var rig = NewDeleteAllRig();

        await rig.Vm.DeleteAllCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Privacy_DeleteAllNothing, rig.Vm.DeleteAllMessage);
        Assert.False(rig.Vm.DeleteAllMessageIsError);
        Assert.Empty(rig.Confirm.Asked);
        Assert.Equal(0, rig.Host.NotifiedCount);
    }

    [Fact]
    public async Task DeleteAll_WhenCancelled_DeletesNothing()
    {
        var rig = NewDeleteAllRig();
        await SeedChatAsync(rig.Store, "一般對話");
        rig.Confirm.Answer = false;

        await rig.Vm.DeleteAllCommand.ExecuteAsync(null);

        Assert.Single(rig.Confirm.Asked);
        Assert.Single(await rig.Store.ListInventoryAsync());
        Assert.Equal(0, rig.Host.NotifiedCount);
        Assert.False(rig.Vm.HasDeleteAllMessage);
    }

    [Fact]
    public async Task DeleteAll_Confirmed_DeletesAndShowsTheCount()
    {
        var rig = NewDeleteAllRig();
        await SeedChatAsync(rig.Store, "第一則");
        await SeedChatAsync(rig.Store, "第二則");

        await rig.Vm.DeleteAllCommand.ExecuteAsync(null);

        Assert.Empty(await rig.Store.ListInventoryAsync());
        Assert.Equal(string.Format(Strings.Privacy_DeleteAllDoneFormat, 2), rig.Vm.DeleteAllMessage);
        Assert.False(rig.Vm.DeleteAllMessageIsError);
        Assert.Equal(1, rig.Host.NotifiedCount);
        Assert.False(rig.Vm.IsDeletingAll);
        Assert.Equal(Strings.Privacy_DeleteAllButton, rig.Confirm.Asked[0].ConfirmText);
        Assert.Contains(string.Format(Strings.Privacy_DeleteAllConfirmFormat, 2), rig.Confirm.Asked[0].Message);
        Assert.Contains(Strings.Privacy_DeleteAllConfirmKeep, rig.Confirm.Asked[0].Message);
        Assert.DoesNotContain(string.Format(Strings.Privacy_DeleteAllConfirmNotesFormat, 1), rig.Confirm.Asked[0].Message);
    }

    [Fact]
    public async Task DeleteAll_DoneCount_MatchesTheConfirm_IgnoringBlankConversations()
    {
        var rig = NewDeleteAllRig();
        await SeedChatAsync(rig.Store, "第一則");
        await SeedChatAsync(rig.Store, "第二則");
        await rig.Store.CreateAsync("空白的新對話");

        await rig.Vm.DeleteAllCommand.ExecuteAsync(null);

        Assert.Empty(await rig.Store.ListInventoryAsync());
        Assert.Contains(string.Format(Strings.Privacy_DeleteAllConfirmFormat, 2), rig.Confirm.Asked[0].Message);
        Assert.Equal(string.Format(Strings.Privacy_DeleteAllDoneFormat, 2), rig.Vm.DeleteAllMessage);
    }

    [Fact]
    public async Task DeleteAll_OnlySpriteHasMessages_UsesTheSpriteOnlyConfirm()
    {
        var rig = NewDeleteAllRig();
        var sprite = await new SpriteConversationService(rig.Store).GetOrCreateAsync(Strings.Sprite_ConversationTitle);
        await rig.Store.AppendMessageAsync(sprite.Id, new ChatMessage(ChatMessage.NewId(), ChatRole.User, [new TextBlock("嗨")], DateTimeOffset.UtcNow));

        await rig.Vm.DeleteAllCommand.ExecuteAsync(null);

        var message = rig.Confirm.Asked[0].Message;
        Assert.StartsWith(Strings.Privacy_DeleteAllConfirmSpriteOnly, message);
        Assert.DoesNotContain(string.Format(Strings.Privacy_DeleteAllConfirmFormat, 0), message);
        Assert.Empty(await rig.Store.GetMessagesAsync(sprite.Id));
    }

    [Fact]
    public async Task DeleteAll_ConfirmTextMentionsNotes_WhenThereAreContextNotes()
    {
        var rig = NewDeleteAllRig();
        var chat = await SeedChatAsync(rig.Store, "有研究本");
        rig.Store.NoteConversationIds.Add(chat.Id);

        await rig.Vm.DeleteAllCommand.ExecuteAsync(null);

        Assert.Contains(string.Format(Strings.Privacy_DeleteAllConfirmNotesFormat, 1), rig.Confirm.Asked[0].Message);
    }

    [Fact]
    public async Task DeleteAll_StartedRespondingWhileConfirming_DeletesNothing()
    {
        var rig = NewDeleteAllRig();
        await SeedChatAsync(rig.Store, "一般對話");
        rig.Confirm.BeforeAnswer = () => rig.Host.IsResponding = true;

        await rig.Vm.DeleteAllCommand.ExecuteAsync(null);

        Assert.Single(rig.Confirm.Asked);
        Assert.Single(await rig.Store.ListInventoryAsync());
        Assert.Equal(0, rig.Host.NotifiedCount);
        Assert.Equal(Strings.Privacy_DeleteAllBlockedResponding, rig.Vm.DeleteAllMessage);
        Assert.True(rig.Vm.DeleteAllMessageIsError);
    }
}

/// <summary>位置清單的假實作：測試直接給定的項目。</summary>
internal sealed class FakeDataLocationProvider(params DataLocation[] locations) : IDataLocationProvider
{
    public IReadOnlyList<DataLocation> GetLocations() => locations;
}
