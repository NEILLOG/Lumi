using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Lumi.App.Services;

/// <summary>
/// 把 Windows 剪貼簿的 DIB（<c>CF_DIB</c>／<c>CF_DIBV5</c>：BITMAPINFOHEADER 或 V4／V5 標頭＋調色盤＋像素，沒有 BMP 檔頭）轉成 PNG（FX-22）。
/// Avalonia 12 自己的解析會拒絕一些合法的寫法（高度是負數的「由上往下」DIB、V4／V5 標頭配 BI_BITFIELDS 時遮罩的位置），
/// 而且讀失敗不會改試別的格式，所以 PicPick 之類的截圖工具放的圖會讀不到；讀不到時 <see cref="Views.ClipboardImageService"/> 改用這裡自己解。
/// 支援 1／4／8 位元調色盤、16 位元（555 或遮罩）、24 位元、32 位元（BI_RGB 或遮罩）；不支援 RLE、JPEG／PNG 內嵌壓縮。
/// </summary>
public static class DibToPng
{
    private const int BiRgb = 0;
    private const int BiBitfields = 3;
    private const int BiAlphaBitfields = 6;
    private const int BitmapInfoHeaderSize = 40;

    /// <summary>超過就不處理（避免異常的標頭要求配置巨大的記憶體）：約 1 億像素，遠大於任何螢幕截圖。</summary>
    private const long MaxPixels = 100_000_000;

    /// <summary>解得開回 PNG 的位元組，否則 null。</summary>
    public static byte[]? Convert(ReadOnlySpan<byte> dib)
    {
        if (!TryDecode(dib, out var width, out var height, out var bgra, out var opaque))
            return null;

        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        Marshal.Copy(bgra, 0, bitmap.GetPixels(), bgra.Length);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data?.ToArray();
    }

    /// <summary>
    /// 解出由上往下排列的 BGRA 像素（每像素 4 位元組，alpha 未預乘）。<paramref name="opaque"/>：沒有有效的 alpha（全部 255）。
    /// 32 位元的 alpha 全是 0 時當成不透明（很多程式把第四個位元組留空）。
    /// </summary>
    internal static bool TryDecode(ReadOnlySpan<byte> dib, out int width, out int height, out byte[] bgra, out bool opaque)
    {
        width = height = 0;
        bgra = [];
        opaque = true;
        if (dib.Length < BitmapInfoHeaderSize)
            return false;

        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(dib);
        if (headerSize < BitmapInfoHeaderSize || headerSize > (uint)dib.Length)
            return false;
        var rawWidth = BinaryPrimitives.ReadInt32LittleEndian(dib[4..]);
        var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(dib[8..]);
        var planes = BinaryPrimitives.ReadUInt16LittleEndian(dib[12..]);
        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]);
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib[16..]);
        var colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib[32..]);

        // 高度是負數＝由上往下存（合法，Avalonia 不收）
        var topDown = rawHeight < 0;
        if (rawWidth <= 0 || rawHeight == 0 || rawHeight == int.MinValue || planes != 1)
            return false;
        var w = rawWidth;
        var h = Math.Abs(rawHeight);
        if ((long)w * h > MaxPixels)
            return false;
        if (bitCount is not (1 or 4 or 8 or 16 or 24 or 32))
            return false;

        var bitfields = compression is BiBitfields or BiAlphaBitfields;
        if (compression != BiRgb && !bitfields)
            return false;   // RLE、JPEG、PNG 內嵌：截圖工具不會用
        if (bitfields && bitCount is not (16 or 32))
            return false;

        // 遮罩：40 位元組的標頭時接在標頭後面（BI_BITFIELDS 3 個、BI_ALPHABITFIELDS 4 個）；V2 以上的標頭本身就含遮罩
        var offset = (long)headerSize;
        uint redMask, greenMask, blueMask, alphaMask = 0;
        if (bitfields)
        {
            var maskCount = compression == BiAlphaBitfields ? 4 : 3;
            ReadOnlySpan<byte> masks;
            if (headerSize >= 40 + maskCount * 4)
            {
                masks = dib[40..];
            }
            else
            {
                if (offset + maskCount * 4 > dib.Length)
                    return false;
                masks = dib[(int)offset..];
                offset += maskCount * 4;
            }
            redMask = BinaryPrimitives.ReadUInt32LittleEndian(masks);
            greenMask = BinaryPrimitives.ReadUInt32LittleEndian(masks[4..]);
            blueMask = BinaryPrimitives.ReadUInt32LittleEndian(masks[8..]);
            // alpha 遮罩：V3 以上的標頭在第 52 位元組；40 位元組標頭的 BI_ALPHABITFIELDS 是接在後面的第 4 個
            if (headerSize >= 56)
                alphaMask = BinaryPrimitives.ReadUInt32LittleEndian(dib[52..]);
            else if (maskCount == 4)
                alphaMask = BinaryPrimitives.ReadUInt32LittleEndian(masks[12..]);
        }
        else if (bitCount == 16)
        {
            (redMask, greenMask, blueMask) = (0x7C00, 0x03E0, 0x001F);   // BI_RGB 的 16 位元固定是 555
        }
        else
        {
            (redMask, greenMask, blueMask) = (0x00FF0000, 0x0000FF00, 0x000000FF);
            if (bitCount == 32)
                alphaMask = 0xFF000000;
        }

        // 調色盤：8 位元以下一定有；16 位元以上也可能有（biClrUsed，給顯示用的最佳化調色盤），要跳過
        var paletteCount = bitCount <= 8
            ? (colorsUsed == 0 || colorsUsed > 1u << bitCount ? 1 << bitCount : (int)colorsUsed)
            : (colorsUsed > 256 ? -1 : (int)colorsUsed);
        if (paletteCount < 0)
            return false;
        var paletteOffset = offset;
        offset += paletteCount * 4L;

        var stride = ((long)w * bitCount + 31) / 32 * 4;
        var pixelBytes = stride * h;
        // 有些程式在 V4／V5 標頭（已含遮罩）後面又多放一份 3 個遮罩：剩下的長度剛好多 12 時往後移
        if (bitfields && headerSize >= 52 && dib.Length - offset - pixelBytes == 12)
            offset += 12;
        if (offset + pixelBytes > dib.Length)
            return false;

        var palette = dib.Slice((int)paletteOffset, paletteCount * 4);
        var pixels = dib.Slice((int)offset, (int)pixelBytes);
        var output = new byte[(long)w * h * 4];
        var red = new Channel(redMask);
        var green = new Channel(greenMask);
        var blue = new Channel(blueMask);
        var alpha = new Channel(alphaMask);
        var anyAlpha = false;

        for (var row = 0; row < h; row++)
        {
            var source = pixels.Slice((int)(row * stride), (int)stride);
            var targetRow = topDown ? row : h - 1 - row;
            var target = output.AsSpan((int)((long)targetRow * w * 4), w * 4);
            for (var x = 0; x < w; x++)
            {
                byte b, g, r, a = 255;
                switch (bitCount)
                {
                    case 1 or 4 or 8:
                    {
                        var perByte = 8 / bitCount;
                        var shift = 8 - bitCount * (x % perByte + 1);
                        var index = (source[x / perByte] >> shift) & ((1 << bitCount) - 1);
                        if (index >= paletteCount)
                            (b, g, r) = (0, 0, 0);
                        else
                            (b, g, r) = (palette[index * 4], palette[index * 4 + 1], palette[index * 4 + 2]);
                        break;
                    }
                    case 24:
                        (b, g, r) = (source[x * 3], source[x * 3 + 1], source[x * 3 + 2]);
                        break;
                    default:
                    {
                        uint value = bitCount == 16
                            ? BinaryPrimitives.ReadUInt16LittleEndian(source[(x * 2)..])
                            : BinaryPrimitives.ReadUInt32LittleEndian(source[(x * 4)..]);
                        (b, g, r) = (blue.Read(value), green.Read(value), red.Read(value));
                        if (alpha.IsPresent)
                        {
                            a = alpha.Read(value);
                            anyAlpha |= a != 0;
                        }
                        break;
                    }
                }
                target[x * 4] = b;
                target[x * 4 + 1] = g;
                target[x * 4 + 2] = r;
                target[x * 4 + 3] = a;
            }
        }

        if (alpha.IsPresent)
        {
            if (!anyAlpha)
            {
                for (var i = 3; i < output.Length; i += 4)
                    output[i] = 255;   // alpha 全是 0：當成沒有 alpha，不然整張是透明的
            }
            else
            {
                for (var i = 3; i < output.Length && opaque; i += 4)
                    opaque = output[i] == 255;
            }
        }

        width = w;
        height = h;
        bgra = output;
        return true;
    }

    /// <summary>一個顏色遮罩：取出那幾個位元，放大到 0～255。</summary>
    private readonly struct Channel
    {
        private readonly uint _mask;
        private readonly int _shift;
        private readonly uint _max;

        public Channel(uint mask)
        {
            _mask = mask;
            _shift = mask == 0 ? 0 : System.Numerics.BitOperations.TrailingZeroCount(mask);
            _max = mask == 0 ? 0 : mask >> _shift;
        }

        public bool IsPresent => _mask != 0;

        public byte Read(uint value)
        {
            if (_max == 0)
                return 0;
            var raw = (value & _mask) >> _shift;
            return _max == 255 ? (byte)raw : (byte)((raw * 255 + _max / 2) / _max);
        }
    }
}
