using System.Buffers.Binary;
using Lumi.App.Services;
using Lumi.App.Views;
using SkiaSharp;
using Xunit;

namespace Lumi.App.Tests;

/// <summary>
/// FX-22：Windows 剪貼簿 DIB 轉 PNG。DIB 都在測試裡現場組（2×2 像素：左上紅、右上綠、左下藍、右下白），
/// 涵蓋 Avalonia 12 不收的寫法（由上往下、V5 標頭配遮罩、遮罩後面又多一份）與一般寫法。
/// </summary>
public class DibToPngTests
{
    private static readonly (byte R, byte G, byte B)[,] Expected =
    {
        { (255, 0, 0), (0, 255, 0) },
        { (0, 0, 255), (255, 255, 255) },
    };

    /// <summary>組一個 DIB。<paramref name="topDown"/>：高度寫負數、第一列是最上面。</summary>
    private static byte[] Dib(int bitCount, bool topDown, int headerSize = 40, int compression = 0,
        uint[]? masksAfterHeader = null, uint[]? masksInHeader = null, bool extraMasksAfterV5 = false, Func<int, int, byte[]>? pixel = null)
    {
        const int width = 2, height = 2;
        var stride = (width * bitCount + 31) / 32 * 4;
        using var stream = new MemoryStream();
        var header = new byte[headerSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), topDown ? -height : height);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), (ushort)bitCount);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)compression);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), (uint)(stride * height));
        if (masksInHeader is not null)
        {
            for (var i = 0; i < masksInHeader.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40 + i * 4), masksInHeader[i]);
        }
        stream.Write(header);
        foreach (var mask in (masksAfterHeader ?? []).Concat(extraMasksAfterV5 ? masksInHeader!.Take(3) : []))
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, mask);
            stream.Write(bytes);
        }

        pixel ??= (x, y) => bitCount == 24
            ? [Expected[y, x].B, Expected[y, x].G, Expected[y, x].R]
            : [Expected[y, x].B, Expected[y, x].G, Expected[y, x].R, 0];
        for (var row = 0; row < height; row++)
        {
            var y = topDown ? row : height - 1 - row;   // 由下往上時，第一列是最下面
            var line = new byte[stride];
            var offset = 0;
            for (var x = 0; x < width; x++)
            {
                var bytes = pixel(x, y);
                bytes.CopyTo(line, offset);
                offset += bytes.Length;
            }
            stream.Write(line);
        }
        return stream.ToArray();
    }

    private static void AssertDecodesToExpected(byte[] dib)
    {
        var png = DibToPng.Convert(dib);
        Assert.NotNull(png);
        using var bitmap = SKBitmap.Decode(png);
        Assert.Equal(2, bitmap.Width);
        Assert.Equal(2, bitmap.Height);
        for (var y = 0; y < 2; y++)
        {
            for (var x = 0; x < 2; x++)
            {
                var color = bitmap.GetPixel(x, y);
                Assert.Equal(Expected[y, x], (color.Red, color.Green, color.Blue));
                Assert.Equal(255, color.Alpha);
            }
        }
    }

    [Theory]
    [InlineData(24, false)]
    [InlineData(24, true)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public void PlainRgb_BottomUpAndTopDown_DecodeTheSamePicture(int bitCount, bool topDown) =>
        AssertDecodesToExpected(Dib(bitCount, topDown));

    [Fact]
    public void Bitfields_With40ByteHeader_MasksFollowTheHeader() =>
        AssertDecodesToExpected(Dib(32, topDown: false, compression: 3, masksAfterHeader: [0x00FF0000, 0x0000FF00, 0x000000FF]));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bitfields_WithV5Header_MasksInsideTheHeader(bool topDown) =>
        AssertDecodesToExpected(Dib(32, topDown, headerSize: 124, compression: 3, masksInHeader: [0x00FF0000, 0x0000FF00, 0x000000FF, 0]));

    [Fact]
    public void Bitfields_WithV5Header_AndAnExtraCopyOfTheMasksAfterIt() =>
        AssertDecodesToExpected(Dib(32, topDown: false, headerSize: 124, compression: 3,
            masksInHeader: [0x00FF0000, 0x0000FF00, 0x000000FF, 0], extraMasksAfterV5: true));

    [Fact]
    public void ThirtyTwoBit_AlphaAllZero_IsTreatedAsOpaque()
    {
        Assert.True(DibToPng.TryDecode(Dib(32, topDown: true), out _, out _, out var bgra, out var opaque));
        Assert.True(opaque);
        Assert.All(Enumerable.Range(0, 4), i => Assert.Equal(255, bgra[i * 4 + 3]));
    }

    [Fact]
    public void ThirtyTwoBit_WithRealAlpha_KeepsIt()
    {
        var dib = Dib(32, topDown: true, headerSize: 124, compression: 3,
            masksInHeader: [0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000],
            pixel: (x, y) => [Expected[y, x].B, Expected[y, x].G, Expected[y, x].R, (byte)(x == 0 && y == 0 ? 128 : 255)]);

        Assert.True(DibToPng.TryDecode(dib, out _, out _, out var bgra, out var opaque));
        Assert.False(opaque);
        Assert.Equal(128, bgra[3]);
        Assert.Equal(255, bgra[7]);
    }

    [Fact]
    public void SixteenBit555_IsScaledToFullRange()
    {
        // 555：每色 5 位元，最大值 31 要放大成 255
        static ushort To555(byte r, byte g, byte b) => (ushort)((r >> 3) << 10 | (g >> 3) << 5 | (b >> 3));
        var dib = Dib(16, topDown: false, pixel: (x, y) =>
        {
            var value = To555(Expected[y, x].R, Expected[y, x].G, Expected[y, x].B);
            return [(byte)value, (byte)(value >> 8)];
        });
        AssertDecodesToExpected(dib);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 40, 0, 0, 0 })]
    public void TooShort_IsRejected(byte[] dib) => Assert.Null(DibToPng.Convert(dib));

    [Fact]
    public void PixelsMissing_IsRejected()
    {
        var dib = Dib(24, topDown: false);
        Assert.Null(DibToPng.Convert(dib.AsSpan(0, dib.Length - 4)));
    }

    [Fact]
    public void RleCompression_IsRejected()
    {
        var dib = Dib(24, topDown: false);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16), 1);   // BI_RLE8
        Assert.Null(DibToPng.Convert(dib));
    }

    [Fact]
    public void HugeDimensions_AreRejectedWithoutAllocating()
    {
        var dib = Dib(24, topDown: false);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 100_000);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 100_000);
        Assert.Null(DibToPng.Convert(dib));
    }

    [Theory]
    [InlineData("CF_DIB", true)]
    [InlineData("CF_DIBV5", true)]
    [InlineData("CF_BITMAP", true)]
    [InlineData("PNG", true)]
    [InlineData("image/png", true)]
    [InlineData("JFIF", true)]
    [InlineData("Text", false)]
    [InlineData("CF_UNICODETEXT", false)]
    [InlineData("HTML Format", false)]
    public void UnreadableImageLog_OnlyForImageLikeFormats(string name, bool expected) =>
        Assert.Equal(expected, ClipboardImageService.LooksLikeImage(name));
}
