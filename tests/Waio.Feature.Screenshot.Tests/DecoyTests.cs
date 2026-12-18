using Waio.Feature.Screenshot.Domain;
using Waio.Feature.Screenshot.Domain.Annotation;
using Waio.Feature.Screenshot.Infrastructure;
using Waio.Feature.Screenshot.Infrastructure.Rendering;

namespace Waio.Feature.Screenshot.Tests;

/// <summary>马赛克 / 模糊用诱饵图代替原图(ADR-0035):打码结果不能和原来写的内容有关。用 GPU(Win2D),不显示任何窗口。</summary>
public class DecoyTests
{
    private static readonly SampledColor White = new(255, 255, 255);
    private static readonly SampledColor Ink = new(20, 30, 40);

    /// <summary>白底 400×120,一行"字"(深色竖条);<paramref name="pattern"/> 决定哪些位置有笔画,模拟不同的文字内容。</summary>
    private static EffectSource MakeSource(Func<int, bool> pattern)
    {
        var image = PixelBuffer.Solid(400, 120, White);
        for (var y = 40; y < 70; y++)
        {
            for (var x = 20; x < 380; x++)
            {
                if (pattern(x))
                {
                    image.SetColor(x, y, Ink);
                }
            }
        }

        return new EffectSource(image, new PxPoint(0, 0), 1.5);
    }

    private static PixelBuffer Render(EffectSource source, AnnotationShape shape) =>
        AnnotationRenderer.RenderOutput([new Annotation(shape, AnnotationColors.Red, 0)], new PxRect(0, 0, 400, 120), source);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 内容不同但颜色相同_打码结果完全一样(bool mosaic)
    {
        using var sparse = MakeSource(x => x % 17 == 0);
        using var dense = MakeSource(x => x % 3 != 0);
        AnnotationShape shape = mosaic ? new MosaicShape(new RectD(10, 30, 380, 50), 12) : new BlurShape(new RectD(10, 30, 380, 50), 8);

        var a = Render(sparse, shape);
        var b = Render(dense, shape);

        Assert.Equal(a.Pixels, b.Pixels);
    }

    [Fact]
    public void 马赛克不是纯色块_诱饵文字画上去了()
    {
        using var source = MakeSource(_ => false); // 选区是纯白:文字色取反差色
        var output = Render(source, new MosaicShape(new RectD(10, 30, 380, 50), 6));

        var colors = new HashSet<SampledColor>();
        for (var x = 12; x < 388; x += 3)
        {
            colors.Add(output.ColorAt(x, 55)!.Value);
        }

        Assert.True(colors.Count > 3);
    }

    [Fact]
    public void 取色_背景取边缘最常见的颜色_文字取离背景最远的颜色()
    {
        using var source = MakeSource(x => x % 5 == 0);

        var palette = Decoy.Palette(source.Image, new PxRect(10, 30, 380, 50));

        Assert.Equal(new DecoyPalette(White, Ink), palette);
    }

    [Fact]
    public void 背景色跟随真实背景_左红右蓝()
    {
        var image = PixelBuffer.Solid(400, 120, new SampledColor(220, 40, 40));
        for (var y = 0; y < 120; y++)
        {
            for (var x = 200; x < 400; x++)
            {
                image.SetColor(x, y, new SampledColor(40, 60, 220));
            }
        }

        using var source = new EffectSource(image, new PxPoint(0, 0), 1.5);
        var output = Render(source, new MosaicShape(new RectD(0, 0, 400, 120), 12));

        var (left, right) = (Mean(output, 0, 150), Mean(output, 250, 400));
        Assert.True(left.Red > left.Blue + 60, $"左边应偏红:{left}");
        Assert.True(right.Blue > right.Red + 60, $"右边应偏蓝:{right}");
    }

    [Fact]
    public void 背景色分布_格子里笔画占少数时取背景而不是笔画()
    {
        var image = PixelBuffer.Solid(36, 36, White);
        for (var y = 10; y < 26; y++)
        {
            for (var x = 0; x < 36; x += 3)
            {
                image.SetColor(x, y, Ink);
            }
        }

        var (columns, rows, map) = Decoy.BackgroundMap(image, new PxRect(0, 0, 36, 36), 36);

        Assert.Equal((1, 1), (columns, rows));
        Assert.Equal([255, 255, 255, 255], map);
    }

    /// <summary>彩色背景上的马赛克和模糊。设置 WAIO_DECOY_SAMPLE=路径 时把样图写出来,方便人工查看。</summary>
    [Fact]
    public async Task 彩色背景样图()
    {
        var image = PixelBuffer.Solid(600, 240, White);
        for (var y = 0; y < 240; y++)
        {
            for (var x = 0; x < 600; x++)
            {
                var stroke = y % 40 is > 12 and < 30 && x % 7 < 2;
                image.SetColor(x, y, stroke ? new SampledColor(250, 250, 250) : new SampledColor((byte)(40 + x / 3), 60, (byte)(220 - x / 3)));
            }
        }

        using var source = new EffectSource(image, new PxPoint(0, 0), 1.5);
        var output = AnnotationRenderer.RenderOutput(
            [
                new Annotation(new MosaicShape(new RectD(0, 0, 600, 120), 9), AnnotationColors.Red, 0),
                new Annotation(new BlurShape(new RectD(0, 120, 600, 120), 6), AnnotationColors.Red, 0),
            ],
            new PxRect(0, 0, 600, 240),
            source);

        Assert.Equal(600, output.Width);
        if (Environment.GetEnvironmentVariable("WAIO_DECOY_SAMPLE") is { Length: > 0 } path)
        {
            await File.WriteAllBytesAsync(path, await ImageCodec.EncodePngAsync(output, 1.5));
        }
    }

    private static SampledColor Mean(PixelBuffer image, int x0, int x1)
    {
        long r = 0, g = 0, b = 0, n = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = x0; x < x1; x++, n++)
            {
                var c = image.ColorAt(x, y)!.Value;
                (r, g, b) = (r + c.Red, g + c.Green, b + c.Blue);
            }
        }

        return new SampledColor((byte)(r / n), (byte)(g / n), (byte)(b / n));
    }

    [Fact]
    public void 取色_纯色选区_文字取明暗反差色()
    {
        var dark = PixelBuffer.Solid(50, 20, new SampledColor(30, 30, 30));

        var palette = Decoy.Palette(dark, new PxRect(0, 0, 50, 20));

        Assert.Equal(new SampledColor(30, 30, 30), palette.Background);
        Assert.True(palette.Ink.Red > 150);
    }
}
