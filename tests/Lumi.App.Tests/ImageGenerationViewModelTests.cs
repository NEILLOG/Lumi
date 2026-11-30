using Lumi.App.Resources;
using Lumi.App.Tests.TestSupport;
using Lumi.App.ViewModels;
using Lumi.Core.Models;

namespace Lumi.App.Tests;

/// <summary>M22 22G：「圖片生成」表單的存檔、取消、尺寸選項與摘要。</summary>
public sealed class ImageGenerationViewModelTests
{
    /// <summary>
    /// 圖片生成只列 OpenAI 相容格式的連線（#36②）；<see cref="SettingsHost"/> 預設只有 Anthropic 連線，測試先加一個。
    /// </summary>
    private static async Task<ConnectionSettings> AddCompatibleConnectionAsync(SettingsHost host)
    {
        var connection = new ConnectionSettings("img-gw", "圖片閘道", ProviderFormat.OpenAICompatible, "https://gateway.example/v1");
        await host.Catalog.SaveConnectionAsync(connection, null);
        return connection;
    }

    [Fact]
    public void SizeOptions_MatchTheSupportedSizes_InOrder()
    {
        using var host = new SettingsHost();
        Assert.Equal(ImageGenerationSettings.Sizes, host.ImageGeneration.SizeOptions.Select(o => o.Size).ToList());
        Assert.Equal([Strings.ImageGen_SizeSquare, Strings.ImageGen_SizeLandscape, Strings.ImageGen_SizePortrait],
            host.ImageGeneration.SizeOptions.Select(o => o.Label).ToList());
    }

    [Fact]
    public async Task Open_LoadsTheSavedSettings_AndSizeDefaultsWhenMissing()
    {
        using var host = new SettingsHost();
        var connection = await AddCompatibleConnectionAsync(host);
        await host.Catalog.SetImageGenerationAsync(new ImageGenerationSettings(connection.Id, "gpt-image-1", "1536x1024"));
        var vm = host.ImageGeneration;

        await vm.OpenAsync();

        Assert.True(vm.HasEditor);
        Assert.Equal(connection.Id, vm.SelectedConnection?.Id);
        Assert.Equal("gpt-image-1", vm.ModelId);
        Assert.Equal("1536x1024", vm.SelectedSize?.Size);
        Assert.False(vm.IsDirty);
        Assert.True(vm.CanSave);   // 有連線與模型 ID 時可以存
    }

    [Fact]
    public async Task Cancel_RevertsTheDraftToTheSavedValues()
    {
        using var host = new SettingsHost();
        var connection = await AddCompatibleConnectionAsync(host);
        await host.Catalog.SetImageGenerationAsync(new ImageGenerationSettings(connection.Id, "gpt-image-1"));
        var vm = host.ImageGeneration;
        await vm.OpenAsync();

        vm.ModelId = "草稿";
        vm.SelectedSize = vm.SizeOptions[2];
        Assert.True(vm.IsDirty);

        await vm.RevertCommand.ExecuteAsync(null);

        Assert.False(vm.IsDirty);
        Assert.Equal("gpt-image-1", vm.ModelId);
        Assert.Equal("1024x1024", vm.SelectedSize?.Size);
        Assert.Equal("gpt-image-1", host.Catalog.Current.ImageGeneration.ModelId);   // 取消不寫入目錄
    }

    [Fact]
    public async Task EndpointWithoutAModelList_DoesNotMarkTheConnectionFailed_AndTheTypedIdStillSaves()
    {
        using var host = new SettingsHost();
        var connection = await AddCompatibleConnectionAsync(host);
        host.Tester.Result = ConnectionTestResult.Fail(new Lumi.Core.Chat.ChatFailure(Lumi.Core.Chat.ChatFailureKind.ModelNotFound, "找不到模型清單", false));
        var vm = host.ImageGeneration;
        await vm.OpenAsync();

        vm.SelectedConnection = vm.Connections[0];
        await vm.RefreshModelListCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Models_ListUnavailable, vm.ListStatusText);
        Assert.NotEqual(Lumi.App.Services.ConnectionStatus.Failed, host.Status.Get(connection.Id).Status);

        vm.ModelId = "my-image-model";
        Assert.False(vm.HasFieldErrors);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.False(vm.HasSaveError);
        Assert.Equal("my-image-model", host.Catalog.Current.ImageGeneration.ModelId);
    }

    [Fact]
    public async Task Save_IsOffWhileTheModelIdIsBlank_AndNeedsAConnection()
    {
        using var host = new SettingsHost();
        await AddCompatibleConnectionAsync(host);   // 圖片生成只列 OpenAI 相容的連線（#36②）
        var vm = host.ImageGeneration;
        await vm.OpenAsync();
        Assert.False(vm.CanSave);   // 還沒有連線
        Assert.True(vm.HasFieldErrors);

        vm.SelectedConnection = vm.Connections[0];
        Assert.False(vm.CanSave);   // 有連線、還沒有模型 ID
        Assert.True(vm.HasFieldErrors);

        vm.ModelId = "  gpt-image-1  ";
        Assert.True(vm.CanSave);
        Assert.False(vm.HasFieldErrors);

        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(new ImageGenerationSettings(vm.Connections[0].Id, "gpt-image-1"), host.Catalog.Current.ImageGeneration);
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public async Task Summary_ReadsConnectionAndModel_ThenNotConfigured_WhenTheConnectionIsGone()
    {
        using var host = new SettingsHost();
        var connection = await AddCompatibleConnectionAsync(host);
        Assert.Equal(Strings.ImageGen_NotConfigured, host.ImageGeneration.Summary);

        await host.Catalog.SetImageGenerationAsync(new ImageGenerationSettings(connection.Id, "gpt-image-1"));
        Assert.Equal(string.Format(Strings.ImageGen_SummaryFormat, connection.Name, "gpt-image-1"), host.ImageGeneration.Summary);

        await host.Catalog.DeleteConnectionAsync(connection.Id);
        Assert.Equal(Strings.ImageGen_NotConfigured, host.ImageGeneration.Summary);
        Assert.Null(host.Catalog.Current.ImageGeneration.ConnectionId);
    }

    [Fact]
    public async Task Connections_OnlyOpenAICompatible()
    {
        using var host = new SettingsHost();
        var anthropic = host.Catalog.Current.Connections.Single(c => c.Format == ProviderFormat.Anthropic);
        var compatible = await AddCompatibleConnectionAsync(host);

        var vm = host.ImageGeneration;
        await vm.OpenAsync();

        Assert.Equal([compatible.Id], vm.Connections.Select(c => c.Id).ToList());
        Assert.DoesNotContain(vm.Connections, c => c.Id == anthropic.Id);
    }

    [Fact]
    public async Task NoCompatibleConnection_ShowsNote()
    {
        using var host = new SettingsHost();
        var vm = host.ImageGeneration;
        await vm.OpenAsync();
        Assert.True(vm.HasNoCompatibleConnection);   // 預設只有 Anthropic 連線

        await AddCompatibleConnectionAsync(host);

        Assert.False(vm.HasNoCompatibleConnection);
    }
}
