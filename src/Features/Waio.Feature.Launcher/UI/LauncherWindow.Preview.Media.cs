using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Waio.Feature.Launcher.Domain;
using Waio.Feature.Launcher.Infrastructure;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Waio.Feature.Launcher.UI;

/// <summary>右侧预览框的图像、封面图、WinRT PDF 多页渲染与无预览占位。</summary>
internal sealed partial class LauncherWindow
{
    private async Task ShowCoverImageAsync(byte[] bytes, int version)
    {
        try
        {
            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var image = new BitmapImage();
            await image.SetSourceAsync(stream);
            if (version != _previewVersion)
            {
                stream.Dispose();
                return;
            }

            _previewStreams.Add(stream);
            PreviewCoverImage.Source = image;
            PreviewCoverFrame.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "启动台文档封面图解码失败");
        }
    }

    /// <summary>用系统内置 WinRT PdfDocument 渲染 PDF 前几页为高清白底卡片。</summary>
    private async Task<bool> ShowPdfAsync(string path, string baseMeta, int version)
    {
        try
        {
            var bytes = await Task.Run(() =>
            {
                using var fs = OfficePreviewReader.OpenShared(path);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                return ms.ToArray();
            });
            if (version != _previewVersion)
            {
                return true;
            }

            using var docStream = new InMemoryRandomAccessStream();
            await docStream.WriteAsync(bytes.AsBuffer());
            docStream.Seek(0);
            var doc = await PdfDocument.LoadFromStreamAsync(docStream);
            if (version != _previewVersion)
            {
                return true;
            }

            var totalPages = doc.PageCount;
            if (totalPages == 0)
            {
                return false;
            }

            var renderCount = Math.Min(totalPages, MaxPdfPages);
            var pageNote = totalPages > renderCount ? $"共 {totalPages} 页(仅显示前 {renderCount} 页)" : $"共 {totalPages} 页";
            ShowMeta($"{baseMeta} · {pageNote}");
            PreviewPdfScroller.ChangeView(null, 0, null, disableAnimation: true);
            PreviewPdfScroller.Visibility = Visibility.Visible;

            var scale = Content?.XamlRoot?.RasterizationScale ?? 1.0;
            var widthDip = PreviewBody.ActualWidth > 40 ? PreviewBody.ActualWidth - 4 : 360;
            var targetPx = (uint)Math.Clamp(Math.Round(widthDip * scale), 320, 1600);
            var white = new SolidColorBrush(Colors.White);

            for (uint i = 0; i < renderCount; i++)
            {
                if (version != _previewVersion)
                {
                    return true;
                }

                using var page = doc.GetPage(i);
                var pageStream = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(pageStream, new PdfPageRenderOptions { DestinationWidth = targetPx });
                pageStream.Seek(0);
                var image = new BitmapImage();
                await image.SetSourceAsync(pageStream);
                if (version != _previewVersion)
                {
                    pageStream.Dispose();
                    return true;
                }

                _previewStreams.Add(pageStream);
                PreviewPdfPages.Children.Add(new Border
                {
                    Background = white,
                    CornerRadius = new CornerRadius(4),
                    Child = new Image { Source = image, Stretch = Stretch.Uniform },
                });
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            _logger.LogDebug(ex, "启动台预览 PDF 失败:{Path}", path);
            return false;
        }
    }

    /// <summary>
    /// 图片:先读尺寸,按预览框的物理像素大小解码(4K 屏上清楚,大图不占内存);小图不放大(按原始大小显示)。
    /// 整个文件读进内存再解码:不占着文件,GIF 动画也能播放。
    /// </summary>
    private async Task<bool> ShowImageAsync(string path, int version)
    {
        try
        {
            var bytes = await Task.Run(() =>
            {
                using var fs = OfficePreviewReader.OpenShared(path);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                return ms.ToArray();
            });
            if (version != _previewVersion)
            {
                return true;
            }

            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            int width = (int)decoder.OrientedPixelWidth, height = (int)decoder.OrientedPixelHeight;
            var scale = Content?.XamlRoot?.RasterizationScale ?? 1.0;
            var fit = Math.Min(1.0, Math.Min(PreviewBody.ActualWidth * scale / width, PreviewBody.ActualHeight * scale / height));

            stream.Seek(0);
            var image = new BitmapImage();
            if (fit is > 0 and < 1)
            {
                image.DecodePixelWidth = Math.Max(1, (int)Math.Round(width * fit));
            }

            await image.SetSourceAsync(stream);
            if (version != _previewVersion)
            {
                stream.Dispose();
                return true;
            }

            _previewStreams.Add(stream);
            PreviewImage.MaxWidth = width / scale;
            PreviewImage.MaxHeight = height / scale;
            PreviewImage.Source = image;
            PreviewImage.Visibility = Visibility.Visible;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            _logger.LogDebug(ex, "启动台预览图片失败:{Path}", path);
            return false;
        }
    }

    private async Task ShowNoPreviewAsync(LauncherItem item, string type, string note, int version)
    {
        PreviewGlyph.Glyph = LauncherRow.GlyphFor(item.Kind);
        PreviewType.Text = type;
        PreviewNoneText.Text = note;
        PreviewNoneText.Visibility = note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        PreviewNone.Visibility = Visibility.Visible;
        if (!item.HasShellIcon)
        {
            return;
        }

        var scale = Content?.XamlRoot?.RasterizationScale ?? 1.0;
        var pixels = await _loadIcon(item.Target, (int)Math.Round(PreviewIconDip * scale));
        if (pixels is not null && version == _previewVersion)
        {
            PreviewIcon.Source = await ToBitmapAsync(pixels);
            PreviewGlyph.Visibility = Visibility.Collapsed;
        }
    }

    private static async Task<WriteableBitmap> ToBitmapAsync(IconPixels pixels)
    {
        var bitmap = new WriteableBitmap(pixels.Width, pixels.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            await stream.WriteAsync(pixels.Bgra);
        }

        bitmap.Invalidate();
        return bitmap;
    }
}
