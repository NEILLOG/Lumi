using Lumi.App.Resources;
using Lumi.App.Services;
using Lumi.App.Tests.TestSupport;
using Lumi.App.ViewModels;
using Lumi.Core.Chat;
using Lumi.Core.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lumi.App.Tests;

/// <summary>FT-09：問題卡等待中輸入框可以直接送出（先停止這一輪、問題卡改成已略過、再照常送出），其他確認卡等待中仍不能送出。</summary>
public class WorkbenchQuestionTests
{
    private sealed record Rig(WorkbenchViewModel Vm, FakeChatSession Session, InMemoryConversationStore Store, string ConversationId);

    private static Rig CreateRig()
    {
        var store = new InMemoryConversationStore();
        var conversation = store.CreateAsync("測試").GetAwaiter().GetResult();
        var session = new FakeChatSession { ConversationId = conversation.Id };
        var vm = new WorkbenchViewModel(null!, store, new FakeModelCatalog(), new FakeApiKeyPrompt(false), new FakeSettingsWindowService(),
            new ConnectionStatusCache(), new FakeClipboardService(), new SyncUiDispatcher(), new FakeTimeProvider(),
            NullLogger<WorkbenchViewModel>.Instance, session: session, attachments: new FakeAttachmentStore());
        return new Rig(vm, session, store, conversation.Id);
    }

    private static ToolCallStarted Started(string callId, string toolName) =>
        new(callId, toolName, toolName, ToolPermission.ReadOnly, null, "{}");

    private static ToolApprovalRequest QuestionRequest(string callId) =>
        new(callId, "ask_user", "問使用者", ToolPermission.ReadOnly,
            new ToolPreview(null, null, Question: new UserQuestionProposal(
            [
                new UserQuestion("選哪個？", null, [new UserQuestionOption("A", null), new UserQuestionOption("B", null)], false),
            ])), "{}");

    private static ToolApprovalRequest GenericRequest(string callId) =>
        new(callId, "write_file", "寫入檔案", ToolPermission.Write, new ToolPreview("a.txt", "寫入"), "{}");

    private static IEnumerable<ToolCardViewModel> Cards(WorkbenchViewModel vm) =>
        vm.Messages.OfType<ToolRunViewModel>().SelectMany(run => run.Cards);

    [Fact]
    public void WhileQuestionPending_CanSend()
    {
        var rig = CreateRig();
        var vm = rig.Vm;

        rig.Session.StartRun();
        rig.Session.Emit(Started("q1", "ask_user"));
        rig.Session.Emit(new ApprovalRequired(QuestionRequest("q1")));
        vm.InputText = "直接回答";

        Assert.True(vm.IsAwaitingAnswer);
        Assert.True(vm.SendCommand.CanExecute(null));
    }

    [Fact]
    public void WhileQuestionPending_SendButtonReplacesStop()
    {
        var rig = CreateRig();
        var vm = rig.Vm;

        rig.Session.StartRun();
        Assert.False(vm.ShowSendButton);
        Assert.True(vm.ShowStopButton);

        rig.Session.Emit(Started("q1", "ask_user"));
        rig.Session.Emit(new ApprovalRequired(QuestionRequest("q1")));

        Assert.True(vm.ShowSendButton);
        Assert.False(vm.ShowStopButton);
    }

    [Fact]
    public void WhileOtherApprovalPending_CannotSend()
    {
        var rig = CreateRig();
        var vm = rig.Vm;

        rig.Session.StartRun();
        rig.Session.Emit(Started("w1", "write_file"));
        rig.Session.Emit(new ApprovalRequired(GenericRequest("w1")));
        vm.InputText = "直接回答";

        Assert.False(vm.IsAwaitingAnswer);
        Assert.False(vm.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task Send_WhileQuestionPending_StopsMarksSkippedAndSends()
    {
        var rig = CreateRig();
        var vm = rig.Vm;

        rig.Session.StartRun();
        rig.Session.Emit(Started("q1", "ask_user"));
        rig.Session.Emit(new ApprovalRequired(QuestionRequest("q1")));
        vm.InputText = "直接回答";
        // 送出後工作台會從存檔重讀，所以先拿住卡片的參照
        var card = Assert.Single(Cards(vm));

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal(1, rig.Session.StopCount);
        Assert.Equal(["直接回答"], rig.Session.Sent);
        Assert.False(vm.IsAwaitingAnswer);
        Assert.True(card.IsDenied);
        Assert.False(card.ShowQuestionConfirm);
        Assert.Equal(Strings.Question_Skipped, card.Summary);
        Assert.Contains(vm.Messages.OfType<MessageViewModel>(), m => m.IsUser && m.Text == "直接回答");
    }
}
