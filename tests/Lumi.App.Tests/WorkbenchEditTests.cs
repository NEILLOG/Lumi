using Lumi.App.Resources;
using Lumi.App.Services;
using Lumi.App.Tests.TestSupport;
using Lumi.App.ViewModels;
using Lumi.Core.Chat;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lumi.App.Tests;

/// <summary>FT-04 包 C：工作台使用者訊息的原地編輯、停止列的「編輯」、重新送出前的確認（fx-batch5 D4～D6）。</summary>
public class WorkbenchEditTests
{
    private sealed record Rig(WorkbenchViewModel Vm, FakeChatSession Session, FakeConfirmService Confirm);

    private static Rig CreateRig()
    {
        var store = new InMemoryConversationStore();
        var conversation = store.CreateAsync("測試").GetAwaiter().GetResult();
        var session = new FakeChatSession { ConversationId = conversation.Id };
        var confirm = new FakeConfirmService();
        var vm = new WorkbenchViewModel(null!, store, new FakeModelCatalog(), new FakeApiKeyPrompt(false), new FakeSettingsWindowService(),
            new ConnectionStatusCache(), new FakeClipboardService(), new SyncUiDispatcher(), new FakeTimeProvider(),
            NullLogger<WorkbenchViewModel>.Instance, session: session, attachments: new FakeAttachmentStore(), confirm: confirm);
        return new Rig(vm, session, confirm);
    }

    private static MessageViewModel User(WorkbenchViewModel vm, string text)
    {
        var message = MessageViewModel.User(text);
        vm.Messages.Add(message);
        return message;
    }

    private static MessageViewModel Answer(WorkbenchViewModel vm, string text)
    {
        var message = MessageViewModel.StreamingAssistant();
        message.Text = text;
        message.IsStreaming = false;
        vm.Messages.Add(message);
        return message;
    }

    [Fact]
    public void CanEdit_UserMessageWithText()
    {
        var rig = CreateRig();
        var user = User(rig.Vm, "你好");

        Assert.True(rig.Vm.StartEditCommand.CanExecute(user));
        Assert.True(user.ShowUserActions);
    }

    [Fact]
    public void CannotEdit_WhileResponding()
    {
        var rig = CreateRig();
        var user = User(rig.Vm, "你好");

        rig.Session.StartRun();

        Assert.False(rig.Vm.StartEditCommand.CanExecute(user));
        Assert.Equal(Strings.Message_EditDisabledResponding, rig.Vm.EditTip);
        rig.Session.FinishRun();
    }

    [Fact]
    public void CannotEdit_AssistantMessage()
    {
        var rig = CreateRig();
        User(rig.Vm, "你好");
        var assistant = Answer(rig.Vm, "您好");

        Assert.False(rig.Vm.StartEditCommand.CanExecute(assistant));
        Assert.False(assistant.ShowUserActions);
    }

    [Fact]
    public void StartEdit_CopiesText_AndCancelsOtherEdit()
    {
        var rig = CreateRig();
        var first = User(rig.Vm, "第一句");
        var second = User(rig.Vm, "第二句");

        rig.Vm.StartEditCommand.Execute(first);
        first.EditText = "改過的第一句";
        rig.Vm.StartEditCommand.Execute(second);

        Assert.False(first.IsEditing);
        Assert.Equal("", first.EditText);
        Assert.True(second.IsEditing);
        Assert.Equal("第二句", second.EditText);
        Assert.False(second.ShowUserActions);
    }

    [Fact]
    public void CancelEdit_RestoresBubble()
    {
        var rig = CreateRig();
        var user = User(rig.Vm, "你好");
        rig.Vm.StartEditCommand.Execute(user);
        user.EditText = "改了";

        rig.Vm.CancelEditCommand.Execute(user);

        Assert.False(user.IsEditing);
        Assert.Equal("", user.EditText);
        Assert.Equal("你好", user.Text);
        Assert.True(user.ShowUserActions);
        Assert.Empty(rig.Session.Edits);
    }

    [Fact]
    public async Task Resend_LastMessage_DoesNotConfirm()
    {
        var rig = CreateRig();
        User(rig.Vm, "第一句");
        Answer(rig.Vm, "回答");
        var last = User(rig.Vm, "最後一句");
        rig.Vm.StartEditCommand.Execute(last);
        last.EditText = "改過";

        await rig.Vm.ResendEditedCommand.ExecuteAsync(last);

        Assert.Empty(rig.Confirm.Asked);
        Assert.Equal([(1, "改過")], rig.Session.Edits);
    }

    [Fact]
    public async Task Resend_WithFollowingMessages_AsksConfirm_AndCancelKeepsEditing()
    {
        var rig = CreateRig();
        var first = User(rig.Vm, "第一句");
        Answer(rig.Vm, "回答");
        rig.Vm.StartEditCommand.Execute(first);
        first.EditText = "改過";
        rig.Confirm.Answer = false;

        await rig.Vm.ResendEditedCommand.ExecuteAsync(first);

        Assert.Single(rig.Confirm.Asked);
        Assert.Empty(rig.Session.Edits);
        Assert.True(first.IsEditing);
        Assert.Equal("改過", first.EditText);
        Assert.Equal(2, rig.Vm.Messages.Count);   // 取消之後什麼都沒刪
    }

    [Fact]
    public async Task Resend_CallsSessionWithUserIndexAndTrimmedText()
    {
        var rig = CreateRig();
        User(rig.Vm, "第一句");
        Answer(rig.Vm, "回答");
        var second = User(rig.Vm, "第二句");
        Answer(rig.Vm, "回答二");
        rig.Vm.StartEditCommand.Execute(second);
        second.EditText = "  新的文字  ";
        rig.Confirm.Answer = true;

        await rig.Vm.ResendEditedCommand.ExecuteAsync(second);

        Assert.Equal([(1, "新的文字")], rig.Session.Edits);
    }

    [Fact]
    public async Task Resend_RemovesFollowingItems_AndAddsNewUserBubble()
    {
        var rig = CreateRig();
        User(rig.Vm, "第一句");
        Answer(rig.Vm, "回答");
        var second = User(rig.Vm, "第二句");
        Answer(rig.Vm, "回答二");
        rig.Vm.StartEditCommand.Execute(second);
        second.EditText = "新的第二句";
        rig.Confirm.Answer = true;

        // 送出時（RunStarted）畫面上已經是截斷後的樣子：之後才會從存檔重讀
        List<MessageViewModel>? atRunStart = null;
        rig.Session.RunStarted += (_, _) => atRunStart = rig.Vm.Messages.ToList();

        await rig.Vm.ResendEditedCommand.ExecuteAsync(second);

        Assert.NotNull(atRunStart);
        // 最後多出的是回應開始時的等待氣泡（OnRunStarted 加的）
        Assert.Equal(4, atRunStart!.Count);
        Assert.Equal("第一句", atRunStart[0].Text);
        Assert.Equal("回答", atRunStart[1].Text);
        Assert.True(atRunStart[2].IsUser);
        Assert.Equal("新的第二句", atRunStart[2].Text);
        Assert.False(atRunStart[2].IsEditing);
        Assert.True(atRunStart[3].IsStreaming);
    }

    [Fact]
    public async Task Resend_EmptyText_DoesNothing()
    {
        var rig = CreateRig();
        var user = User(rig.Vm, "你好");
        rig.Vm.StartEditCommand.Execute(user);
        user.EditText = "   ";

        await rig.Vm.ResendEditedCommand.ExecuteAsync(user);

        Assert.Empty(rig.Session.Edits);
        Assert.True(user.IsEditing);
        Assert.Single(rig.Vm.Messages);
    }

    [Fact]
    public void StoppedRow_EditStartsEditingLastUserMessage()
    {
        var rig = CreateRig();
        User(rig.Vm, "第一句");
        var last = User(rig.Vm, "最後一句");

        // 停止列的「編輯」沒有參數：用最後一則使用者訊息
        rig.Vm.StartEditCommand.Execute(null);

        Assert.True(last.IsEditing);
        Assert.Equal("最後一句", last.EditText);
        Assert.False(rig.Vm.Messages[0] is MessageViewModel { IsEditing: true });
    }
}
