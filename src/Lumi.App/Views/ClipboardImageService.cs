using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Lumi.App.Services;
using Lumi.App.ViewModels;
using Lumi.Core.Context;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lumi.App.Views;

/// <summary>
/// 讀取剪貼簿裡的圖片（貼上截圖）。先用 Avalonia 讀；Windows 上讀不到時（FX-22：PicPick 等截圖工具放的 DIB Avalonia 不收），
/// 改讀原始的 <c>PNG</c>／<c>CF_DIBV5</c>／<c>CF_DIB</c> 位元組自己解。都讀不到而剪貼簿上看起來有圖片時，記下格式名稱（不記內容）方便追查。
/// </summary>
public sealed class ClipboardImageService(ILogger<ClipboardImageService>? logger = null) : IClipboardImageService
{
    private static readonly DataFormat<byte[]>[] PngFormats =
        [DataFormat.CreateBytesPlatformFormat("PNG"), DataFormat.CreateBytesPlatformFormat("image/png")];

    private static readonly DataFormat<byte[]>[] DibFormats =
        [DataFormat.CreateBytesPlatformFormat("CF_DIBV5"), DataFormat.CreateBytesPlatformFormat("CF_DIB")];

    private readonly ILogger<ClipboardImageService> _logger = logger ?? NullLogger<ClipboardImageService>.Instance;

    public async Task<ClipboardImage?> TryGetImageAsync()
    {
        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window?.Clipboard is not { } clipboard)
            return null;

        if (await TryAvaloniaAsync(clipboard) is { } image)
            return image;
        if (!OperatingSystem.IsWindows())
            return null;

        foreach (var format in PngFormats)
        {
            if (await TryGetBytesAsync(clipboard, format) is { } png && ImageFormats.Detect(png) == "image/png")
                return new ClipboardImage(png, "image/png");
        }
        foreach (var format in DibFormats)
        {
            if (await TryGetBytesAsync(clipboard, format) is { } dib && DibToPng.Convert(dib) is { } converted)
                return new ClipboardImage(converted, "image/png");
        }

        await LogUnreadableImageAsync(clipboard);
        return null;
    }

    private async Task<ClipboardImage?> TryAvaloniaAsync(IClipboard clipboard)
    {
        try
        {
            using var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap is null)
                return null;

            // 剪貼簿給的是解碼後的點陣圖：統一編碼成 PNG（無損，貼上的通常是螢幕截圖）
            using var stream = new MemoryStream();
            bitmap.Save(stream, new PngBitmapEncoderOptions());
            var data = stream.ToArray();
            return ImageFormats.Detect(data) is { } mediaType ? new ClipboardImage(data, mediaType) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 內容解不開（格式不完整等）：交給後面自己解
            _logger.LogInformation("剪貼簿的圖片讀取失敗（{Type}），改讀原始格式", ex.GetType().Name);
            return null;
        }
    }

    private async Task<byte[]?> TryGetBytesAsync(IClipboard clipboard, DataFormat<byte[]> format)
    {
        try
        {
            return await clipboard.TryGetValueAsync(format);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogInformation("剪貼簿的 {Format} 讀取失敗（{Type}）", format.Identifier, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>剪貼簿上有像是圖片的格式卻讀不到：記下全部格式名稱，下次才知道要支援哪一種。只有文字時不記（一般的貼上）。</summary>
    private async Task LogUnreadableImageAsync(IClipboard clipboard)
    {
        try
        {
            var names = (await clipboard.GetDataFormatsAsync()).Select(f => f.Identifier).ToList();
            if (names.Any(LooksLikeImage))
                _logger.LogWarning("剪貼簿上有圖片但讀不到，格式：{Formats}", string.Join(", ", names));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogInformation("讀取剪貼簿格式清單失敗（{Type}）", ex.GetType().Name);
        }
    }

    internal static bool LooksLikeImage(string formatName) =>
        formatName.Contains("DIB", StringComparison.OrdinalIgnoreCase)
        || formatName.Contains("BITMAP", StringComparison.OrdinalIgnoreCase)
        || formatName.Contains("PNG", StringComparison.OrdinalIgnoreCase)
        || formatName.Contains("image", StringComparison.OrdinalIgnoreCase)
        || formatName.Contains("JFIF", StringComparison.OrdinalIgnoreCase)
        || formatName.Contains("JPEG", StringComparison.OrdinalIgnoreCase);
}
