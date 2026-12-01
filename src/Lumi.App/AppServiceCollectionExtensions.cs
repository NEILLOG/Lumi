using Lumi.App.Services;
using Lumi.App.Sprites;
using Lumi.App.ViewModels;
using Lumi.App.Views;
using Lumi.Core.Chat;
using Lumi.Core.Context;
using Lumi.Core.Reminders;
using Lumi.Core.Tools;
using Lumi.Core.Usage;
using Lumi.Infrastructure;
using Lumi.Web;
using Lumi.Sprites.Abstractions;
using Lumi.Sprites.Assets;
using Lumi.Sprites.Orb;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Lumi.App;

public static class AppServiceCollectionExtensions
{
    public static IServiceCollection AddLumiApp(this IServiceCollection services)
    {
        services.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfirmService, ConfirmService>();
        services.AddSingleton<IRenameService, RenameService>();   // 工作台「⋯」›重新命名對話
        services.AddSingleton<IClipboardService, ClipboardService>();
        services.AddSingleton<IUrlLauncher, ProcessUrlLauncher>();   // 更新提醒的「前往下載」：用預設瀏覽器開啟
        services.AddSingleton<UpdateNoticeViewModel>();              // 工作台頂端的新版提醒
        services.AddSingleton<ConnectionStatusCache>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<UnhandledExceptionLogger>();   // 全域未處理例外寫進 log（M9 9C）

        // 設定視窗只會有一個：由 SettingsWindowService 開啟、關閉後丟掉，下次開啟重新建立（狀態一律從目錄重讀）
        services.AddSingleton<ISettingsWindowService, SettingsWindowService>();
        services.AddSingleton<Func<SettingsWindow>>(sp => () => sp.GetRequiredService<SettingsWindow>());
        services.AddTransient<SettingsWindow>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<ConnectionsViewModel>();
        services.AddTransient<ModelsViewModel>();
        services.AddTransient<ImageGenerationViewModel>();   // 「圖片生成」固定列（M22 22G）
        services.AddTransient<PersonaViewModel>();
        services.AddTransient<McpServersViewModel>();   // MCP 伺服器（M16 16F）
        services.AddTransient<ToolsViewModel>();    // 工具清單（M15 15D）
        services.AddTransient<MemoryViewModel>();   // 記憶（M14 14D）
        services.AddTransient<SkillsViewModel>();   // 技能（M29）
        services.AddTransient<RemindersViewModel>();   // 設定頁「提醒排程」（M20）
        services.AddTransient<DataPrivacyViewModel>();
        // 用量與費用（M23）：價目表（內建快照＋使用者資料夾的更新版）、設定頁、預算提醒、圖片縮小
        services.AddLumiPriceTable(LumiPaths.DataDirectory);
        services.AddSingleton<IImageDownscaler, SkiaImageDownscaler>();
        services.AddTransient<UsageSettingsViewModel>(sp => new UsageSettingsViewModel(
            sp.GetRequiredService<IUsageStore>(), sp.GetRequiredService<IUsageHintLog>(), sp.GetRequiredService<Lumi.Core.Models.IModelCatalog>(),
            sp.GetRequiredService<IConversationStore>(), sp.GetRequiredService<IFilePickerService>(), sp.GetRequiredService<TimeProvider>(),
            // 點「花最多的對話」：先回到工作台，再開那則對話。視窗與工作台用到才取得，避免建構時的循環相依
            openConversation: async id =>
            {
                var conversation = await sp.GetRequiredService<IConversationStore>().GetConversationAsync(id);
                if (conversation is null || !await sp.GetRequiredService<ISettingsWindowService>().ReturnToWorkbench())
                    return;
                await sp.GetRequiredService<WorkbenchViewModel>().OpenConversationAsync(conversation);
            },
            logger: sp.GetRequiredService<ILogger<UsageSettingsViewModel>>()));
        services.AddSingleton<ISpriteNotice, SpriteNotice>();
        services.AddSingleton<UsageHintCoordinator>();   // 使用習慣提示（輸入框上方提示列、換模型確認區）
        services.AddSingleton<BudgetAlertCoordinator>(sp => new BudgetAlertCoordinator(
            sp.GetRequiredService<IChatSession>(), sp.GetRequiredService<BudgetMonitor>(),
            sp.GetRequiredService<WorkbenchViewModel>().BudgetAlert, sp.GetRequiredService<ISpriteNotice>(), sp.GetRequiredService<IUiDispatcher>()));
        services.AddTransient<HomeViewModel>();   // 設定首頁的狀態總覽（M20）   // 設定頁「資料與隱私」（M20）
        services.AddSingleton<IDataLocationProvider, DataLocationProvider>();
        services.AddTransient<GeneralViewModel>();
        services.AddTransient<SpriteSettingsViewModel>();
        services.AddTransient<SpeechViewModel>();
        services.AddTransient<NetworkViewModel>();
        services.AddTransient<BrowserSettingsViewModel>();   // 瀏覽器設定（M18 18I）   // 網路與 Proxy（M17 17G）

        // 權限確認：取代 Core 預設的「一律拒絕」；對話迴圈等在 IToolApprovalService，卡片上的按鈕走 IToolApprovalResponder
        services.AddSingleton<ToolApprovalService>();
        services.AddSingleton<IToolApprovalResponder>(sp => sp.GetRequiredService<ToolApprovalService>());

        // 排程跑 prompt（M24）：執行器同時是佇列（dispatcher）、UI 介面與權限分流用的 host。
        // 有兩個循環相依，所以都延後取得：對話迴圈 → 權限分流 → 執行器（host）；提醒服務 → 執行器（dispatcher）→ 對話 → 工具 → 提醒服務；執行器拿的 IReminderService 同理
        services.AddSingleton(new ScheduledRunOptions());
        services.AddSingleton<ScheduledRunService>(sp => new ScheduledRunService(
            sp.GetRequiredService<IScheduledRunStore>(),
            sp.GetRequiredService<IScheduledItemStore>(),
            sp.GetRequiredService<ConversationService>(),
            sp.GetRequiredService<IConversationStore>(),
            sp.GetRequiredService<IConversationContextStore>(),
            sp.GetRequiredService<ConversationDeletionService>(),
            sp.GetRequiredService<INotificationSink>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ScheduledRunOptions>(),
            () => sp.GetRequiredService<IReminderService>(),
            sp.GetRequiredService<ILogger<ScheduledRunService>>()));
        services.AddSingleton<IScheduledRunService>(sp => sp.GetRequiredService<ScheduledRunService>());
        services.AddSingleton<IScheduledRunDispatcher>(sp => new LazyScheduledRunDispatcher(() => sp.GetRequiredService<ScheduledRunService>()));
        services.AddSingleton<IScheduledRunHost>(sp => new LazyScheduledRunHost(() => sp.GetRequiredService<ScheduledRunService>()));
        services.Replace(ServiceDescriptor.Singleton<IToolApprovalService>(sp => new RoutingToolApprovalService(
            sp.GetRequiredService<ToolApprovalService>(),
            sp.GetRequiredService<IScheduledRunHost>(),
            sp.GetRequiredService<IToolCatalog>(),
            sp.GetRequiredService<ILogger<RoutingToolApprovalService>>())));
        services.AddHostedService<ScheduledRunHostedService>();

        services.AddHostedService<AttachmentCleanupService>();
        services.AddHostedService<MemoryCleanupService>();        // 啟動時清掉到期超過 30 天的記憶（M14）
        services.AddHostedService<SearchTextBackfillService>();   // 舊訊息的搜尋文字，背景補一次
        services.AddHostedService<McpHostedService>();            // 背景連上已啟用的 MCP 伺服器（M16）
        services.AddHostedService<ReminderHostedService>();       // 提醒的背景迴圈（M10 10D）：到點觸發、錯過的檢查、睡眠喚醒
        // 提醒的送達（M10 10E）：取代 Core 的 NullNotificationSink；工作台的通知列與小精靈的提醒卡片綁同一個執行個體。
        // 視窗與協調者用委派延遲取得，避免「工具 → 提醒服務 → 通知 → 協調者 → 對話 → 工具」的循環相依
        services.AddSingleton<NotificationCenter>(sp => new NotificationCenter(
            sp.GetRequiredService<IUiDispatcher>(),
            () => sp.GetRequiredService<IWindowHost>(),
            () => sp.GetRequiredService<IAppModeCoordinator>(),
            () => sp.GetRequiredService<IScheduledRunViewer>(),   // 通知的「查看」（M24）；工作台實作晚於這裡建立，所以也要延遲取得
            sp.GetRequiredService<ILogger<NotificationCenter>>()));
        services.Replace(ServiceDescriptor.Singleton<INotificationSink>(sp => sp.GetRequiredService<NotificationCenter>()));

        // 輸入框上方的上下文列：選擇器與剪貼簿圖片由畫面層實作
        services.AddSingleton<IFilePickerService, FilePickerService>();
        services.AddSingleton<IClipboardImageService, ClipboardImageService>();
        services.AddSingleton<ContextBarViewModel>();
        // 語音輸入（M6 6D）：工作台與小精靈共用同一個控制器；App 結束時由容器釋放（會取消錄音）
        services.AddSingleton<IVoiceInputController, VoiceInputController>();

        services.AddSingleton<IApiKeyPrompt, SettingsApiKeyPrompt>();
        // 小精靈的殼（M7）與內建的光球角色；殼的數字都在 SpriteShellOptions
        services.AddSingleton(new SpriteShellOptions());
        services.AddSprite<OrbSpriteFactory>();
        // 素材型角色（M8）：角色資料夾在使用者資料夾下的 sprites/，啟動時掃描一次，設定頁可以重新載入
        services.AddLumiAssetSprites(o => o.Directory = Path.Combine(LumiPaths.DataDirectory, "sprites"));
        services.AddSingleton<IFolderOpener, ProcessFolderOpener>();
        services.AddSingleton<SpriteStateMapper>();
        services.AddSingleton<SpriteBubbleViewModel>();
        services.AddSingleton<SpriteWindow>();
        services.AddSingleton<SpriteConversationController>();
        services.AddSingleton<TrayService>();
        // 模式與視窗：兩種模式互斥，規則集中在協調者；真的視窗由 WindowHost 延遲取得
        services.AddSingleton<IWindowHost, WindowHost>();
        services.AddSingleton<SpriteConversationSwitcher>();   // 切模式時切對話：小精靈用自己的專屬對話（M22）
        services.AddSingleton<IAppModeCoordinator, AppModeCoordinator>();
        // 角色語氣（prompt 第 4 層）：取代 Core 預設的「沒有語氣」
        services.Replace(ServiceDescriptor.Singleton<Lumi.Core.Prompts.ISpriteVoiceProvider, SpriteVoiceProvider>());

        services.AddSingleton<WorkbenchViewModel>();
        services.AddSingleton<IScheduledRunViewer>(sp => sp.GetRequiredService<WorkbenchViewModel>());   // 打開排程紀錄（M24）
        services.AddSingleton<IConversationResetHost>(sp => sp.GetRequiredService<WorkbenchViewModel>());   // 全部刪除對話（#23）後回到工作台
        // 全部刪除對話（#23）：工作台實作晚於這裡建立，宿主用委派取得（同上）
        services.AddSingleton(sp => new DeleteAllConversationsService(sp.GetRequiredService<IConversationStore>(), sp.GetRequiredService<ConversationDeletionService>(),
            sp.GetRequiredService<SpriteConversationService>(), sp.GetRequiredService<IScheduledRunService>(), () => sp.GetRequiredService<IConversationResetHost>(),
            sp.GetService<IContextNoteWindowService>(), sp.GetRequiredService<ILogger<DeleteAllConversationsService>>()));
        // 歷史抽屜「排程」分頁（M24 24E）。檢視器用委派取得：工作台會建立歷史抽屜，直接注入會循環相依
        services.AddSingleton(sp => new ScheduledRunsViewModel(sp.GetRequiredService<IScheduledRunStore>(), sp.GetRequiredService<ReminderService>(),
            sp.GetRequiredService<IScheduledRunService>(), () => sp.GetRequiredService<IScheduledRunViewer>(), sp.GetRequiredService<ISettingsWindowService>(),
            sp.GetRequiredService<IConfirmService>(), sp.GetRequiredService<IUiDispatcher>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ScheduledRunOptions>(), sp.GetRequiredService<ILogger<ScheduledRunsViewModel>>()));
        // 研究本（M35）：視窗只有一個（服務負責開關），每次開視窗重新建立 ViewModel；協調者在啟動時建立一次
        services.AddTransient<ContextNoteEditorViewModel>();
        services.AddTransient<ContextNoteHistoryViewModel>();
        services.AddTransient<ContextNoteViewModel>();
        services.AddTransient<ContextNoteWindow>();
        services.AddSingleton<IContextNoteWindowService>(sp => new ContextNoteWindowService(() => sp.GetRequiredService<ContextNoteWindow>(),
            sp.GetRequiredService<IWindowHost>(), sp.GetRequiredService<Lumi.Core.ContextNotes.IContextNoteService>(),
            sp.GetRequiredService<IConversationStore>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IContextNoteStartPrompt, ContextNoteStartPrompt>();
        services.AddSingleton<IBranchMergePrompt, BranchMergePrompt>();   // 支線的帶回對話框（M36）
        services.AddSingleton<ContextNoteCoordinator>();
        services.AddTransient<WorkbenchSpritePresenter>();
        services.AddTransient<WorkbenchWindow>();
        return services;
    }
}
