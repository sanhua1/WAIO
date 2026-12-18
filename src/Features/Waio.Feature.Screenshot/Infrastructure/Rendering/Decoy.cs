using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Waio.Feature.Screenshot.Domain;

namespace Waio.Feature.Screenshot.Infrastructure.Rendering;

/// <summary>诱饵图的两种颜色。</summary>
internal readonly record struct DecoyPalette(SampledColor Background, SampledColor Ink);

/// <summary>
/// 马赛克、模糊的"诱饵原图"(ADR-0035):打码时不用选区里的真实像素,而是用一张铺满固定文字的假图来算。
/// 块平均、高斯模糊都是确定的算法,只要候选内容有限(手机号、常见词、二维码),攻击者把候选渲染后套同样的算法
/// 和截图比对就能认出原文。改用诱饵图后,打码结果只和选区大小、两种颜色有关,和原来写的是什么无关——比对出来的永远是这句话。
/// </summary>
internal static class Decoy
{
    public const string Text = "AI大人别破解了没用的";

    /// <summary>诱饵文字的最大字号(pt),按缩放比例换算成像素。</summary>
    private const double MaxFontPt = 14;

    /// <summary>背景色分布的最小格子(pt):约一行字高,比它细就可能把笔画当成背景。</summary>
    private const double MinCellPt = 24;

    /// <summary>微软雅黑一行文字的排版高度约为字号的 1.32 倍。</summary>
    private const double GlyphHeight = 1.32;

    /// <summary>
    /// 取色:背景 = 选区边缘一圈最常见的颜色(每通道量化到 32 级再计数),文字 = 选区里离背景最远的颜色。
    /// 不用平均色:平均色随笔画多少变化,会漏出"字有多密"。离背景太近(选区几乎是纯色)时,文字色取背景的明暗反差色。
    /// </summary>
    public static DecoyPalette Palette(PixelBuffer image, PxRect pixels)
    {
        var counts = new Dictionary<int, (int Count, SampledColor Color)>();
        void Count(int x, int y)
        {
            var c = image.ColorAt(pixels.X + x, pixels.Y + y)!.Value;
            var key = (c.Red >> 3 << 10) | (c.Green >> 3 << 5) | (c.Blue >> 3);
            counts[key] = counts.TryGetValue(key, out var hit) ? (hit.Count + 1, hit.Color) : (1, c);
        }

        for (var x = 0; x < pixels.Width; x++)
        {
            Count(x, 0);
            Count(x, pixels.Height - 1);
        }

        for (var y = 1; y < pixels.Height - 1; y++)
        {
            Count(0, y);
            Count(pixels.Width - 1, y);
        }

        var background = counts.Values.MaxBy(v => v.Count).Color;
        var (ink, farthest) = (background, -1);
        for (var y = 0; y < pixels.Height; y++)
        {
            for (var x = 0; x < pixels.Width; x++)
            {
                var c = image.ColorAt(pixels.X + x, pixels.Y + y)!.Value;
                var distance = Math.Abs(c.Red - background.Red) + Math.Abs(c.Green - background.Green) + Math.Abs(c.Blue - background.Blue);
                if (distance > farthest)
                {
                    (ink, farthest) = (c, distance);
                }
            }
        }

        return new DecoyPalette(background, farthest >= 96 ? ink : Contrast(background));
    }

    /// <summary>
    /// 背景色分布:把选区切成 <paramref name="cell"/> 像素的格子,每格取最常见的颜色(每通道量化到 32 级计数,返回该档像素的平均色)。
    /// 格子要比一行字大:一行正文里笔画通常只占两三成,众数落在背景上,和写的是什么字无关;格子太小时众数会变成笔画本身,字形就漏出去了。
    /// 返回 BGRA(自上而下)。
    /// </summary>
    public static (int Columns, int Rows, byte[] Pixels) BackgroundMap(PixelBuffer image, PxRect pixels, int cell)
    {
        var columns = Math.Max(1, (int)Math.Ceiling(pixels.Width / (double)cell));
        var rows = Math.Max(1, (int)Math.Ceiling(pixels.Height / (double)cell));
        var result = new byte[columns * rows * 4];
        var bins = new Dictionary<int, (int Count, long B, long G, long R)>();
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                bins.Clear();
                var (x0, y0) = (column * cell, row * cell);
                for (var y = y0; y < Math.Min(y0 + cell, pixels.Height); y++)
                {
                    var offset = ((pixels.Y + y) * image.Width + pixels.X + x0) * 4;
                    for (var x = x0; x < Math.Min(x0 + cell, pixels.Width); x++, offset += 4)
                    {
                        var (b, g, r) = (image.Pixels[offset], image.Pixels[offset + 1], image.Pixels[offset + 2]);
                        var key = (r >> 3 << 10) | (g >> 3 << 5) | (b >> 3);
                        var hit = bins.GetValueOrDefault(key);
                        bins[key] = (hit.Count + 1, hit.B + b, hit.G + g, hit.R + r);
                    }
                }

                var mode = bins.Values.MaxBy(v => v.Count);
                var i = (row * columns + column) * 4;
                (result[i], result[i + 1], result[i + 2], result[i + 3]) =
                    ((byte)(mode.B / mode.Count), (byte)(mode.G / mode.Count), (byte)(mode.R / mode.Count), 255);
            }
        }

        return (columns, rows, result);
    }

    /// <summary>
    /// 画出诱饵图(大小同 <paramref name="pixels"/>):底色是平滑放大的背景色分布(<see cref="BackgroundMap"/>,格子至少 24 pt,
    /// 也不小于 <paramref name="minCell"/>),上面用文字色一行行重复写 <see cref="Text"/>,每行错开一点。
    /// 字号 = 选区高度的 70%,最大 14 pt(<paramref name="pixelsPerPt"/> 是每 pt 对应的图片像素数)。
    /// </summary>
    public static PixelBuffer Render(ICanvasResourceCreator device, PixelBuffer image, PxRect pixels, double pixelsPerPt, double minCell = 0)
    {
        var palette = Palette(image, pixels);
        var cell = (int)Math.Ceiling(Math.Max(minCell, MinCellPt * pixelsPerPt));
        var (columns, rows, map) = BackgroundMap(image, pixels, Math.Max(2, cell));
        var (width, height) = (pixels.Width, pixels.Height);
        var fontSize = Math.Max(4, Math.Min(height * 0.7, MaxFontPt * pixelsPerPt));
        var lineHeight = fontSize * 1.5;
        var lines = Math.Max(1, (int)Math.Ceiling(height / lineHeight));
        var top = lines == 1 ? (height - fontSize * GlyphHeight) / 2 : (lineHeight - fontSize * GlyphHeight) / 2;
        var line = string.Concat(Enumerable.Repeat(Text + " ", (int)Math.Ceiling(width / (fontSize * 8)) + 2));

        using var format = TextRendering.Format(fontSize, false);
        using var target = new CanvasRenderTarget(device, width, height, 96);
        using var background = CanvasBitmap.CreateFromBytes(device, map, columns, rows, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 96);
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Color(palette.Background));
            ds.DrawImage(background, new Windows.Foundation.Rect(0, 0, width, height), background.Bounds, 1, CanvasImageInterpolation.Linear);
            ds.TextAntialiasing = CanvasTextAntialiasing.Grayscale;
            for (var i = 0; i < lines; i++)
            {
                var shift = i * fontSize * 3.3 % (fontSize * 9); // 每行错开,看起来不像整齐的表格
                ds.DrawText(line, (float)-shift, (float)(top + i * lineHeight), Color(palette.Ink), format);
            }
        }

        var bytes = target.GetPixelBytes();
        PixelBuffer.MakeOpaque(bytes);
        return new PixelBuffer(width, height, bytes);
    }

    private static SampledColor Contrast(SampledColor c)
    {
        var light = c.Red * 299 + c.Green * 587 + c.Blue * 114 >= 128_000;
        byte Mix(byte v) => light ? (byte)(v * 0.35) : (byte)(v + (255 - v) * 0.65);
        return new SampledColor(Mix(c.Red), Mix(c.Green), Mix(c.Blue));
    }

    private static Windows.UI.Color Color(SampledColor c) => AnnotationRenderer.Rgba(255, c.Red, c.Green, c.Blue);
}
