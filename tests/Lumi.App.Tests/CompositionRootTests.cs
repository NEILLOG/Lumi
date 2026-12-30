using Lumi.Browser;
using Lumi.Mcp;
using Lumi.App.ViewModels;
using Lumi.Core;
using Lumi.Core.Chat;
using Lumi.Core.Context;
using Lumi.Core.Models;
using Lumi.Core.Tools;
using Lumi.Documents;
using Lumi.Infrastructure;
using Lumi.Infrastructure.Persistence;
using Lumi.Infrastructure.Settings;
using Lumi.Platform;
using Lumi.Providers;
using Lumi.Speech;
using Lumi.Tools;
using Lumi.Web;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Lumi.App.Tests;

/// <summary>
/// 用和 Program 相同的方式組 DI（不開視窗），確認每個服務都解析得到，
/// 而且第一次啟動會建立設定檔、搬家出 M1 的 Anthropic 連線。資料都放暫存資料夾。
/// </summary>
public sealed class CompositionRootTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lumi-composition-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private IHost BuildHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddLumiCore();
        builder.Services.AddLumiPlatform(o =>
        {
            o.KeychainService = "io.github.neillog.lumi.tests";
            o.DpapiFilePath = Path.Combine(_directory, "secrets.json");
        });
        builder.Services.AddLumiWeb();
        builder.Services.AddLumiProviders();
        builder.Services.AddLumiSpeech();
        builder.Services.AddLumiInfrastructure(o => o.DatabasePath = Path.Combine(_directory, "lumi.db"));
        builder.Services.Configure<Lumi.Infrastructure.Attachments.AttachmentOptions>(o => o.Directory = Path.Combine(_directory, "attachments"));
        builder.Services.Configure<ModelCatalogOptions>(o => o.SettingsPath = Path.Combine(_directory, "settings.json"));
        builder.Services.AddLumiTools();
        builder.Services.AddLumiDocuments();
        builder.Services.AddLumiMcp();
        builder.Services.AddLumiBrowser(o => o.ProfileRoot = Path.Combine(_directory, "browser"));
        builder.Services.AddLumiApp();
        // 角色資料夾：測試用暫存資料夾，不要碰到使用者真正的 sprites/
        builder.Services.Replace(ServiceDescriptor.Singleton(new Lumi.Sprites.Assets.AssetSpriteOptions { Directory = Path.Combine(_directory, "sprites") }));
        return builder.Build();
    }

    /// <summary>畫面也要拿到附件儲存：沒接上時 MCP 圖片會全部變成「檔案已移動或刪除」。</summary>
    [Fact]
    public async Task Workbench_ShowsAnMcpImage_FromTheAttachmentFolder()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(), "Lumi.Platform 只支援 Windows 與 macOS");
        using var host = BuildHost();
        var services = host.Services;
        var store = services.GetRequiredService<IConversationStore>();
        var fileName = await services.GetRequiredService<IAttachmentStore>().SaveAsync(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, "image/png");
        var conversation = await store.CreateAsync("MCP 圖片");
        var now = DateTimeOffset.UtcNow;
        await store.AppendMessageAsync(conversation.Id, new ChatMessage(ChatMessage.NewId(), ChatRole.Assistant, [new ToolUseBlock("m1", "mcp__computer__get_app_state", "{}")], now));
        await store.AppendMessageAsync(conversation.Id, new ChatMessage(ChatMessage.NewId(), ChatRole.Tool,
            [new ToolResultBlock("m1", "結果", false, "取得畫面", null, "完成", 0, ToolApproval.AllowedOnce, [new ImageBlock(fileName, "image/png", "MCP 圖片 1.png")])], now));
        await store.AppendMessageAsync(conversation.Id, new ChatMessage(ChatMessage.NewId(), ChatRole.Assistant, [new TextBlock("畫面上是 Finder。")], now));

        var workbench = services.GetRequiredService<WorkbenchViewModel>();
        await workbench.OpenConversationAsync(conversation);

        var image = Assert.IsType<ImageAttachmentViewModel>(Assert.Single(workbench.Messages[^1].ReplyAttachments));
        Assert.True(image.ShowsImage);
    }

    [Fact]
    public async Task AllServicesResolve_AndFirstRunStartsEmpty()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(), "Lumi.Platform 只支援 Windows 與 macOS");
        using var host = BuildHost();
        var services = host.Services;

        var catalog = services.GetRequiredService<IModelCatalog>();
        Assert.IsType<RoutingChatProvider>(services.GetRequiredService<IChatProvider>());
        Assert.IsType<RoutingConnectionTester>(services.GetRequiredService<IConnectionTester>());
        Assert.NotNull(services.GetRequiredService<ConversationService>());
        // 9A：刪除對話的入口（資料庫、權限記憶、附件清理都要能解析）
        Assert.NotNull(services.GetRequiredService<ConversationDeletionService>());
        // M23：用量與費用——紀錄器、預算監看、價目表、圖片縮小、設定頁與預算提醒都要解析得到
        Assert.Equal("SqliteUsageStore", services.GetRequiredService<Lumi.Core.Usage.IUsageStore>().GetType().Name);
        Assert.NotNull(services.GetRequiredService<Lumi.Core.Usage.IUsageRecorder>());
        Assert.NotNull(services.GetRequiredService<Lumi.Core.Usage.BudgetMonitor>());
        Assert.Equal("SqliteUsageHintLog", services.GetRequiredService<Lumi.Core.Usage.IUsageHintLog>().GetType().Name);
        Assert.NotEmpty(services.GetRequiredService<Lumi.Core.Usage.IPriceTableSource>().Current.Entries);   // 內建快照
        Assert.NotNull(services.GetRequiredService<Lumi.Core.Usage.IImageDownscaler>());
        Assert.NotNull(services.GetRequiredService<UsageSettingsViewModel>());
        Assert.NotNull(services.GetRequiredService<Lumi.App.Services.UsageHintCoordinator>());
        Assert.NotNull(services.GetRequiredService<Lumi.App.Services.BudgetAlertCoordinator>());
        // 權限確認：App 的實作取代 Core 預設的「一律拒絕」；對話迴圈拿到的是排程分流服務（M24），它包著 App 的實作，按鈕用的是被包住的那一個
        Assert.IsType<Lumi.Core.Tools.RoutingToolApprovalService>(services.GetRequiredService<IToolApprovalService>());
        Assert.IsType<Lumi.App.Services.ToolApprovalService>(services.GetRequiredService<IToolApprovalResponder>());
        Assert.Same(services.GetRequiredService<Lumi.App.Services.ToolApprovalService>(), services.GetRequiredService<IToolApprovalResponder>());
        // 檔案工具（需要使用者加入範圍）與寫入類檔案工具預設開（M10 移除示範工具後，只剩正式工具）
        Assert.Equal(["add_note", "app_help", "ask_user", "browser_back", "browser_click", "browser_close", "browser_download", "browser_extract", "browser_open", "browser_press", "browser_screenshot", "browser_scroll", "browser_select", "browser_snapshot", "browser_type", "browser_upload", "browser_wait_for_user", "calculate", "cancel_reminder", "conversation_search", "copy_file", "create_folder", "create_reminder", "create_scheduled_prompt", "download_file", "edit_image", "generate_image", "get_current_time", "http_request", "http_send", "list_dir", "list_reminders", "memory_delete", "memory_save", "memory_update", "move_file", "net_check", "outlook_calendar_list", "outlook_calendar_save", "outlook_mail_draft", "outlook_mail_read", "outlook_mail_save_attachment", "outlook_mail_search", "outlook_mail_send", "outlook_mail_send_to_self", "outlook_meeting_draft", "overwrite_file", "read_conversation", "read_document", "read_file", "read_notes", "read_skill", "rss_read", "run_command", "save_skill", "search", "set_reminder_enabled", "show_details", "start_timer", "suggest_context_note", "web_crawl", "web_fetch", "web_links", "write_file"],
            services.GetRequiredService<IToolRegistry>().GetAll().Select(t => t.Descriptor.Name));
        // 長期記憶（M14）：SQLite 版取代 Core 預設的記憶體版；第 5 層、清理服務都要能解析
        Assert.IsType<Lumi.Infrastructure.Persistence.SqliteMemoryStore>(services.GetRequiredService<Lumi.Core.Memory.IMemoryStore>());

        // 研究本（M35）：SQLite 與檔案版、正式的服務與書記；對話服務注入的是同一個儲存
        var noteStore = services.GetRequiredService<Lumi.Core.ContextNotes.IContextNoteStore>();
        Assert.IsType<Lumi.Infrastructure.ContextNotes.SqliteContextNoteStore>(noteStore);
        Assert.IsType<Lumi.Infrastructure.ContextNotes.FileContextNoteFiles>(services.GetRequiredService<Lumi.Core.ContextNotes.IContextNoteFiles>());
        Assert.IsType<Lumi.Core.ContextNotes.ContextNoteService>(services.GetRequiredService<Lumi.Core.ContextNotes.IContextNoteService>());
        Assert.IsType<Lumi.Core.ContextNotes.ContextNoteScribe>(services.GetRequiredService<Lumi.Core.ContextNotes.IContextNoteScribe>());
        Assert.IsType<Lumi.App.Views.ContextNoteWindowService>(services.GetRequiredService<IContextNoteWindowService>());
        Assert.IsType<Lumi.App.Views.ContextNoteStartPrompt>(services.GetRequiredService<IContextNoteStartPrompt>());
        Assert.NotNull(services.GetRequiredService<Lumi.App.Services.ContextNoteCoordinator>());
        Assert.NotNull(services.GetRequiredService<ContextNoteViewModel>());
        Assert.Same(noteStore, typeof(ConversationService).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(f => f.FieldType == typeof(Lumi.Core.ContextNotes.IContextNoteStore)).GetValue(services.GetRequiredService<ConversationService>()));

        // 支線（M36）：SQLite 版的儲存、正式的服務與整理摘要、帶回對話框；對話服務注入的是同一個儲存
        var branchStore = services.GetRequiredService<Lumi.Core.Branches.IBranchStore>();
        Assert.IsType<Lumi.Infrastructure.Branches.SqliteBranchStore>(branchStore);
        Assert.IsType<Lumi.Core.Branches.BranchService>(services.GetRequiredService<Lumi.Core.Branches.IBranchService>());
        Assert.IsType<Lumi.Core.Branches.BranchSummarizer>(services.GetRequiredService<Lumi.Core.Branches.IBranchSummarizer>());
        Assert.IsType<Lumi.App.Views.BranchMergePrompt>(services.GetRequiredService<IBranchMergePrompt>());
        Assert.Same(branchStore, typeof(ConversationService).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(f => f.FieldType == typeof(Lumi.Core.Branches.IBranchStore)).GetValue(services.GetRequiredService<ConversationService>()));
        Assert.Contains(services.GetServices<Lumi.Core.Prompts.IPromptLayer>(), l => l is Lumi.Core.Prompts.MemoryPromptLayer);
        // ConversationService 的 memoryStore 是可選參數：沒被注入就會靜默失效（第 5 層永遠沒有記憶），所以直接檢查欄位
        var injected = typeof(ConversationService).GetField("_memoryStore", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(services.GetRequiredService<ConversationService>());
        Assert.Same(services.GetRequiredService<Lumi.Core.Memory.IMemoryStore>(), injected);
        Assert.Contains(services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s is Lumi.App.Services.MemoryCleanupService);
        // M15／M16：工具目錄、MCP 管理員、背景啟動。ConversationService 的 toolCatalog 是可選參數，沒被注入會退回自己建的一份，所以直接檢查欄位
        var toolCatalog = services.GetRequiredService<Lumi.Core.Tools.IToolCatalog>();
        Assert.IsType<Lumi.Core.Tools.ToolCatalog>(toolCatalog);
        Assert.Same(toolCatalog, typeof(ConversationService).GetField("_toolCatalog", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(services.GetRequiredService<ConversationService>()));
        Assert.IsType<Lumi.Mcp.McpServerManager>(services.GetRequiredService<Lumi.Core.Mcp.IMcpToolSource>());
        Assert.IsType<Lumi.Infrastructure.Persistence.SqliteMcpToolCache>(services.GetRequiredService<Lumi.Core.Mcp.IMcpToolCache>());
        Assert.NotNull(services.GetRequiredService<Lumi.Core.Platform.IShellEnvironment>());
        Assert.Contains(services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s is Lumi.App.Services.McpHostedService);
        // M17：網路基礎。IWebProxy 是 LumiWebProxy（Proxy 資訊與 HttpClient 共用同一個）、網路工具用的服務都能解析
        Assert.IsType<Lumi.Web.Proxy.LumiWebProxy>(services.GetRequiredService<System.Net.IWebProxy>());
        Assert.Same(services.GetRequiredService<System.Net.IWebProxy>(), services.GetRequiredService<Lumi.Core.Web.INetworkProxyInfo>());
        Assert.NotNull(services.GetRequiredService<Lumi.Core.Web.IWebClient>());
        Assert.NotNull(services.GetRequiredService<Lumi.Core.Web.IWebContentExtractor>());
        Assert.NotNull(services.GetRequiredService<Lumi.Core.Web.IFeedReader>());
        Assert.NotNull(services.GetRequiredService<Lumi.Core.Web.INetworkDiagnostics>());
        Assert.NotNull(services.GetRequiredService<Lumi.Core.Web.INetworkTester>());
        Assert.NotNull(services.GetRequiredService<NetworkViewModel>());
        Assert.Contains(services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s is Lumi.Web.Proxy.ProxyHostedService);
        // M18：瀏覽器。Core 的 NullBrowserSessions 被取代；Playwright 的工作階段是單例，刪除對話與對話迴圈用的是同一個。
        // 這兩個可選參數沒被注入會靜默失效（圖片被丟掉、刪除對話時不關瀏覽器），所以直接檢查欄位（M14 的教訓）
        Assert.IsType<PlaywrightBrowserSessions>(services.GetRequiredService<Lumi.Core.Browser.IBrowserSessions>());
        Assert.IsType<BrowserLocator>(services.GetRequiredService<Lumi.Core.Browser.IBrowserLocator>());
        Assert.Same(services.GetRequiredService<Lumi.Core.Browser.IBrowserSessions>(), typeof(ConversationDeletionService)
            .GetField("_browser", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(services.GetRequiredService<ConversationDeletionService>()));
        Assert.NotNull(typeof(ConversationService).GetField("_attachments", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(services.GetRequiredService<ConversationService>()));
        Assert.Contains(services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s is BrowserHostedService);
        // 更新檢查與開機自動啟動：Core 的 NullUpdateChecker 被 GitHub 版取代；工作台的提醒與設定頁拿到的是同一組服務
        // （可選參數沒注入會靜默失效：沒有提醒、設定頁的按鈕不能用，所以直接檢查）
        Assert.Equal("GitHubReleaseUpdateChecker", services.GetRequiredService<Lumi.Core.Updates.IUpdateChecker>().GetType().Name);
        Assert.Same(services.GetRequiredService<Lumi.Core.Updates.IUpdateService>(), services.GetRequiredService<Lumi.Core.Updates.IUpdateService>());
        Assert.Same(services.GetRequiredService<UpdateNoticeViewModel>(), services.GetRequiredService<WorkbenchViewModel>().Update);
        Assert.NotNull(services.GetRequiredService<Lumi.Core.Platform.ILaunchAtLogin>());
        var startup = services.GetRequiredService<GeneralViewModel>().Startup;
        Assert.True(startup.CanCheck);
        Assert.Equal(services.GetRequiredService<Lumi.Core.Platform.ILaunchAtLogin>().IsSupported, startup.LaunchSupported);
        // 筆記資料夾：設定實作取代 Core 的預設；INoteStore 由 Lumi.Tools 提供
        Assert.IsType<Lumi.Infrastructure.Settings.SettingsNoteFolderProvider>(services.GetRequiredService<Lumi.Core.Notes.INoteFolderProvider>());
        Assert.Equal("NoteStore", services.GetRequiredService<Lumi.Core.Notes.INoteStore>().GetType().Name);   // 內部類別，只比對名稱
        // M5：四個 prompt 層、M14 的第 5 層（記憶）、M24 的第 6 層（排程說明）都組進去了
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], services.GetServices<Lumi.Core.Prompts.IPromptLayer>().Select(l => l.Order).Order());
        Assert.IsType<Lumi.Core.Prompts.PromptComposer>(services.GetRequiredService<Lumi.Core.Prompts.IPromptComposer>());
        // M24：排程執行器是同一個執行個體，權限確認經過分流服務
        var scheduledRuns = services.GetRequiredService<Lumi.Core.Reminders.ScheduledRunService>();
        Assert.Same(scheduledRuns, services.GetRequiredService<Lumi.Core.Reminders.IScheduledRunService>());
        Assert.IsType<Lumi.Core.Reminders.LazyScheduledRunDispatcher>(services.GetRequiredService<Lumi.Core.Reminders.IScheduledRunDispatcher>());
        Assert.IsType<Lumi.Core.Tools.RoutingToolApprovalService>(services.GetRequiredService<Lumi.Core.Tools.IToolApprovalService>());
        Assert.Null(services.GetRequiredService<Lumi.Core.Reminders.IScheduledRunHost>().FindByConversation("none"));
        Assert.NotNull(services.GetRequiredService<WorkbenchViewModel>().History.Runs);   // 歷史抽屜的「排程」分頁有接上
        // #23 全部刪除對話：宿主是工作台（延遲取得不循環），設定頁的資料與隱私拿得到刪除服務與確認
        Assert.Same(services.GetRequiredService<WorkbenchViewModel>(), services.GetRequiredService<IConversationResetHost>());
        Assert.NotNull(services.GetRequiredService<Lumi.App.Services.DeleteAllConversationsService>());
        Assert.True(services.GetRequiredService<DataPrivacyViewModel>().CanDeleteAll);
        Assert.IsType<FileScopeFactory>(services.GetRequiredService<IFileScopeFactory>());
        Assert.Same(services.GetRequiredService<IConversationStore>(), services.GetRequiredService<IConversationContextStore>());
        // 4B：送出時的快照建構器、圖片附件存放與孤兒清理
        Assert.IsType<ContextAttachmentBuilder>(services.GetRequiredService<IContextAttachmentBuilder>());
        Assert.IsType<Lumi.Infrastructure.Attachments.FileAttachmentStore>(services.GetRequiredService<IAttachmentStore>());
        Assert.Same(services.GetRequiredService<IConversationStore>(), services.GetRequiredService<IAttachmentReferences>());
        Assert.Contains(services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), h => h is Lumi.App.Services.AttachmentCleanupService);
        // M7 7A：目前的對話與回應流程是單例，工作台（以及之後的小精靈）共用同一個
        var session = services.GetRequiredService<IChatSession>();
        Assert.Same(session, services.GetRequiredService<IChatSession>());
        // M7 7D：兩種模式互斥的規則集中在協調者，工作台與協調者共用同一個；角色語氣讀目前角色
        var modes = services.GetRequiredService<Lumi.App.Services.IAppModeCoordinator>();
        Assert.Same(modes, services.GetRequiredService<Lumi.App.Services.IAppModeCoordinator>());
        Assert.IsType<Lumi.App.Views.WindowHost>(services.GetRequiredService<Lumi.App.Services.IWindowHost>());
        // M22 22J：小精靈專屬對話——切換規則與 id 管理都是單例（工作台、歷史清單、切換器共用同一份 id 快取）
        Assert.Same(services.GetRequiredService<Lumi.App.Services.SpriteConversationSwitcher>(), services.GetRequiredService<Lumi.App.Services.SpriteConversationSwitcher>());
        Assert.Same(services.GetRequiredService<SpriteConversationService>(), services.GetRequiredService<SpriteConversationService>());
        // UD-1：設定視窗的「回到對話」要用協調者開工作台；設定視窗服務與設定 ViewModel 能解析（沒有循環相依）
        Assert.IsType<Lumi.App.Views.SettingsWindowService>(services.GetRequiredService<Lumi.App.ViewModels.ISettingsWindowService>());
        Assert.NotNull(services.GetRequiredService<Lumi.App.ViewModels.SettingsViewModel>());
        Assert.IsType<Lumi.App.Sprites.SpriteVoiceProvider>(services.GetRequiredService<Lumi.Core.Prompts.ISpriteVoiceProvider>());
        Assert.Equal([Lumi.Sprites.Orb.OrbSpriteFactory.SpriteId], services.GetRequiredService<Lumi.Sprites.Abstractions.ISpriteCatalog>().All.Select(f => f.Manifest.Id));
        // M8：角色目錄可以重新載入（素材型角色），而且和殼、設定頁共用同一份
        var library = services.GetRequiredService<Lumi.Sprites.Assets.IReloadableSpriteCatalog>();
        Assert.Same(library, services.GetRequiredService<Lumi.Sprites.Abstractions.ISpriteCatalog>());
        Assert.Equal(Path.Combine(_directory, "sprites"), library.Directory);
        await library.ReloadAsync();   // 資料夾還不存在：視為空，不是錯誤
        Assert.Equal([Lumi.Sprites.Orb.OrbSpriteFactory.SpriteId], library.All.Select(f => f.Manifest.Id));
        Assert.Empty(library.Issues);
        Assert.IsType<Lumi.App.Services.ProcessFolderOpener>(services.GetRequiredService<IFolderOpener>());
        var vm = services.GetRequiredService<WorkbenchViewModel>();
        Assert.True(vm.HasModeCoordinator);

        await vm.InitializeAsync();

        Assert.NotNull(session.ConversationId);   // 工作台初始化走的是共用的會話，不是自己建一個

        Assert.True(File.Exists(Path.Combine(_directory, "settings.json")));
        // 22B：第一次啟動沒有 Claude 預設，工作台顯示「沒有模型」，首頁會引導去設定
        Assert.Empty(catalog.Current.Connections);
        Assert.Null(catalog.Resolve(catalog.Current.WorkbenchModelId));
        Assert.Equal(Lumi.App.Resources.Strings.Workbench_NoModel, vm.ModelName);
        Assert.NotNull(await services.GetRequiredService<IConversationStore>().GetLatestAsync());
    }
}
