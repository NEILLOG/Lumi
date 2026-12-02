using Lumi.App.Tests.TestSupport;
using Lumi.App.ViewModels;
using Lumi.Core.Browser;
using Lumi.Core.Mcp;
using Lumi.Core.Models;
using Lumi.Core.Secrets;
using Lumi.Core.Speech;
using Lumi.Core.Web;

namespace Lumi.App.Tests;

/// <summary>
/// 設定頁「一般」的淺色／深色、顯示 token 用量、顯示模型名稱（#13）：快速切換時，晚到的舊 <c>Changed</c> 事件不能跳回舊值。
/// 寫入可以排隊（模擬寫檔比操作慢）；這裡的假目錄只為這三項排隊，其他成員不支援（和 <see cref="FakeModelCatalog"/> 一樣）。
/// </summary>
public class GeneralThemeSelectionTests
{
    /// <summary>事件先排隊，由測試決定何時送達（模擬 UI 執行緒還沒處理到）。</summary>
    private sealed class QueuedDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _actions = new();

        public void Post(Action action) => _actions.Enqueue(action);

        public void Flush()
        {
            while (_actions.TryDequeue(out var action))
                action();
        }
    }

    /// <summary>
    /// 只為淺色／深色、顯示 token 用量、顯示模型名稱排隊寫入；設成 <see cref="HoldWrites"/> 時寫入先排隊，
    /// 由 <see cref="CompleteNextWrite"/> 一筆一筆完成（順序同正式實作：先更新設定、發出 <see cref="Changed"/>，然後才結束那次呼叫）。
    /// </summary>
    private sealed class HoldingCatalog : IModelCatalog
    {
        private readonly Queue<(Func<AppSettings, AppSettings> Apply, TaskCompletionSource Done)> _held = new();

        public AppSettings Current { get; set; } = AppSettings.Empty;

        public string? LoadProblem => null;

        public event EventHandler<AppSettings>? Changed;

        public bool HoldWrites { get; set; }

        /// <summary>目前的設定目錄通知（測試用）：別處改了設定時呼叫。</summary>
        public void Raise() => Changed?.Invoke(this, Current);

        public void CompleteNextWrite()
        {
            var (apply, done) = _held.Dequeue();
            Current = apply(Current);
            Raise();
            done.SetResult();
        }

        private Task Write(Func<AppSettings, AppSettings> apply)
        {
            if (HoldWrites)
            {
                var done = new TaskCompletionSource();
                _held.Enqueue((apply, done));
                return done.Task;
            }
            Current = apply(Current);
            Raise();
            return Task.CompletedTask;
        }

        public Task SetThemeAsync(ThemePreference theme, CancellationToken ct = default) =>
            Write(s => s with { Theme = theme });

        public Task SetShowTokenUsageAsync(bool show, CancellationToken ct = default) =>
            Write(s => s with { Display = s.Display with { ShowTokenUsage = show } });

        public Task SetShowModelNameAsync(bool show, CancellationToken ct = default) =>
            Write(s => s with { Display = s.Display with { ShowModelName = show } });

        // 以下成員這些測試用不到
        public Task SaveConnectionAsync(ConnectionSettings connection, SecretValue? newApiKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> HasApiKeyAsync(string connectionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ClearApiKeyAsync(string connectionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteConnectionAsync(string connectionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SaveModelAsync(ModelSettings model, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteModelAsync(string modelSettingsId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetWorkbenchModelAsync(string modelSettingsId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetSpriteModelAsync(string modelSettingsId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetThemeIdAsync(string themeId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetPersonaAsync(PersonaSettings persona, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetSpriteAsync(SpriteSettings sprite, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetWorkbenchWindowAsync(WindowSettings window, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetSpeechAsync(SpeechSettings settings, SecretValue? newToken, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> HasSpeechTokenAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task ClearSpeechTokenAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetNotesFolderAsync(string folder, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetMemoryEnabledAsync(bool enabled, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetToolsAsync(ToolSettings tools, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SaveMcpServerAsync(McpServerSettings server, McpServerSecrets? newSecrets, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteMcpServerAsync(string serverId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<McpServerSecrets> GetMcpSecretsAsync(string serverId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetNetworkAsync(NetworkSettings settings, SecretValue? newProxyPassword, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetBrowserAsync(BrowserSettings settings, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> HasProxyPasswordAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public ResolvedModel? Resolve(string? modelSettingsId) => throw new NotSupportedException();
    }

    [Fact]
    public void RapidThemeSwitch_LateOldEvent_DoesNotRevert()
    {
        var catalog = new HoldingCatalog { HoldWrites = true };
        var dispatcher = new QueuedDispatcher();
        var vm = new GeneralViewModel(catalog, dispatcher);

        vm.SelectedTheme = ThemeOption.All.First(o => o.Preference == ThemePreference.Light);
        vm.SelectedTheme = ThemeOption.All.First(o => o.Preference == ThemePreference.Dark);

        // Light 寫完、事件送達時，Dark 還在寫
        catalog.CompleteNextWrite();
        dispatcher.Flush();
        Assert.Equal(ThemePreference.Dark, vm.SelectedTheme.Preference);

        catalog.CompleteNextWrite();
        dispatcher.Flush();
        Assert.Equal(ThemePreference.Dark, vm.SelectedTheme.Preference);
        Assert.Equal(ThemePreference.Dark, catalog.Current.Theme);
    }

    [Fact]
    public void RapidShowTokenUsageToggle_LateOldEvent_DoesNotRevert()
    {
        var catalog = new HoldingCatalog { HoldWrites = true };
        var dispatcher = new QueuedDispatcher();
        var vm = new GeneralViewModel(catalog, dispatcher);

        vm.ShowTokenUsage = true;
        vm.ShowTokenUsage = false;

        // 開的事件送達時，關的還在寫
        catalog.CompleteNextWrite();
        dispatcher.Flush();
        Assert.False(vm.ShowTokenUsage);

        catalog.CompleteNextWrite();
        dispatcher.Flush();
        Assert.False(vm.ShowTokenUsage);
        Assert.False(catalog.Current.Display.ShowTokenUsage);
    }

    [Fact]
    public void RapidShowModelNameToggle_LateOldEvent_DoesNotRevert()
    {
        var catalog = new HoldingCatalog { HoldWrites = true };
        var dispatcher = new QueuedDispatcher();
        var vm = new GeneralViewModel(catalog, dispatcher);

        vm.ShowModelName = true;
        vm.ShowModelName = false;

        catalog.CompleteNextWrite();
        dispatcher.Flush();
        Assert.False(vm.ShowModelName);

        catalog.CompleteNextWrite();
        dispatcher.Flush();
        Assert.False(vm.ShowModelName);
        Assert.False(catalog.Current.Display.ShowModelName);
    }

    [Fact]
    public void ExternalThemeChange_UpdatesSelection()
    {
        var catalog = new HoldingCatalog();
        var dispatcher = new QueuedDispatcher();
        var vm = new GeneralViewModel(catalog, dispatcher);

        catalog.Current = catalog.Current with { Theme = ThemePreference.Dark };
        catalog.Raise();
        dispatcher.Flush();

        Assert.Equal(ThemePreference.Dark, vm.SelectedTheme.Preference);
    }
}
