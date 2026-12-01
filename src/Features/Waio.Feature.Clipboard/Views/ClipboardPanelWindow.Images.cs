using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Waio.Feature.Clipboard.Domain;
using Waio.Feature.Clipboard.Infrastructure;
using Windows.Storage.Streams;

namespace Waio.Feature.Clipboard.Views;

/// <summary>
/// 媒体加载:图片缩略图、文件类型系统图标(行进入可视区域时按需加载并缓存)和预览大图。
/// 图片数据可能有几十 MB(DIB 不压缩),文件图标涉及 Shell COM,所以全部在后台加载。
/// </summary>
internal sealed partial class ClipboardPanelWindow
{
    /// <summary>缩略图解码高度(逻辑像素,和行里的图标框一致;按显示器缩放自动换算)。</summary>
    private const int ThumbnailDip = 28;

    /// <summary>文件图标显示大小(逻辑像素)。</summary>
    private const int FileIconDip = 24;

    /// <summary>缓存上限:超过就整个清掉重来,防止长时间使用后占用越来越多内存。</summary>
    private const int ThumbnailCacheLimit = 200;

    private const int FileIconCacheLimit = 200;

    private readonly Dictionary<long, ImageSource> _thumbnails = [];
    private readonly HashSet<long> _loadingThumbnails = [];

    private readonly Dictionary<string, ImageSource> _fileIcons = [];
    private readonly HashSet<string> _loadingFileIcons = [];
    private readonly HashSet<string> _noFileIcon = [];
    private readonly HashSet<string> _directoryPaths = new(StringComparer.OrdinalIgnoreCase);

    private void ApplyCachedMedia(ClipRow row)
    {
        if (row.HasImage && _thumbnails.TryGetValue(row.Item.Id, out var thumb))
        {
            row.Thumbnail = thumb;
            return;
        }

        if (row.NeedsFileIcon && row.Item.FirstFile is { } path)
        {
            var key = CacheKeyFor(path);
            if (_fileIcons.TryGetValue(key, out var icon))
            {
                row.FileIcon = icon;
            }
        }
    }

    // 列表虚拟化:只有真正要显示的行才会走到这里,滚到哪加载到哪
    private void OnElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Index < 0 || args.Index >= Rows.Count)
        {
            return;
        }

        var row = Rows[args.Index];
        if (row is { HasImage: true, Thumbnail: null })
        {
            _ = LoadThumbnailAsync(row.Item.Id);
        }
        else if (row is { NeedsFileIcon: true, FileIcon: null })
        {
            _ = LoadFileIconAsync(row.Item);
        }
    }

    private string CacheKeyFor(string path) =>
        FileIconInfo.CacheKey(path, _directoryPaths.Contains(path));

    private async Task LoadFileIconAsync(ClipItem item)
    {
        if (_presenter is null)
        {
            return;
        }

        var path = item.FirstFile ?? await _presenter.LoadFirstFileAsync(item.Id);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var key = CacheKeyFor(path);
        if (_fileIcons.TryGetValue(key, out var existing))
        {
            ApplyFileIconToRows(item.Id, path, key, existing);
            return;
        }

        if (_noFileIcon.Contains(key) || !_loadingFileIcons.Add(key))
        {
            return;
        }

        try
        {
            var scale = Content?.XamlRoot?.RasterizationScale ?? 1.0;
            var size = (int)Math.Round(FileIconDip * scale);
            var result = await _loadFileIcon(path, size);
            if (result.IsDirectory)
            {
                _directoryPaths.Add(path);
            }

            if (result.Pixels is null)
            {
                _noFileIcon.Add(result.CacheKey);
                return;
            }

            if (!_fileIcons.TryGetValue(result.CacheKey, out var bitmap))
            {
                bitmap = await ToBitmapAsync(result.Pixels);
                if (_fileIcons.Count >= FileIconCacheLimit)
                {
                    _fileIcons.Clear();
                }

                _fileIcons[result.CacheKey] = bitmap;
            }

            ApplyFileIconToRows(item.Id, path, result.CacheKey, bitmap);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "加载文件图标失败(条目 {Id})", item.Id);
        }
        finally
        {
            _loadingFileIcons.Remove(key);
        }
    }

    private void ApplyFileIconToRows(long targetId, string targetPath, string resolvedKey, ImageSource icon)
    {
        foreach (var row in Rows)
        {
            if (!row.NeedsFileIcon)
            {
                continue;
            }

            if (row.Item.Id == targetId
                || (row.Item.FirstFile is { } file
                    && (string.Equals(file, targetPath, StringComparison.OrdinalIgnoreCase)
                        || CacheKeyFor(file) == resolvedKey)))
            {
                row.FileIcon = icon;
            }
        }
    }

    private async Task LoadThumbnailAsync(long id)
    {
        if (_presenter is null || !_loadingThumbnails.Add(id))
        {
            return;
        }

        try
        {
            var dib = await _presenter.LoadImageAsync(id);
            var bmp = dib is null ? null : await Task.Run(() => DibImage.ToBmp(dib));
            if (bmp is null)
            {
                return; // 没有图片数据或格式不支持:保留类型图标
            }

            var image = await DecodeAsync(bmp, ThumbnailDip);
            if (_thumbnails.Count >= ThumbnailCacheLimit)
            {
                _thumbnails.Clear();
            }

            _thumbnails[id] = image;

            // 加载期间列表可能已重建(新的行对象),按 id 找当前的行
            foreach (var row in Rows)
            {
                if (row.Item.Id == id)
                {
                    row.Thumbnail = image;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载剪贴板缩略图失败(条目 {Id})", id);
        }
        finally
        {
            _loadingThumbnails.Remove(id);
        }
    }

    private async Task ShowPreviewImageAsync(long id, byte[] dib)
    {
        try
        {
            var bmp = await Task.Run(() => DibImage.ToBmp(dib));
            if (bmp is null)
            {
                StatusText.Text += "(无法显示这种图片格式)";
                return;
            }

            var image = await DecodeAsync(bmp, decodeHeightDip: 0);
            if (_presenter?.PreviewingId != id)
            {
                return; // 解码期间预览已关闭或换了条目
            }

            PreviewImage.Source = image;
            PreviewImageFrame.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "显示图片预览失败");
        }
    }

    /// <param name="decodeHeightDip">按这个高度解码(省内存);0 = 原尺寸。</param>
    private static async Task<BitmapImage> DecodeAsync(byte[] bmp, int decodeHeightDip)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bmp.AsBuffer());
        stream.Seek(0);
        var image = new BitmapImage();
        if (decodeHeightDip > 0)
        {
            image.DecodePixelType = DecodePixelType.Logical;
            image.DecodePixelHeight = decodeHeightDip;
        }

        await image.SetSourceAsync(stream);
        return image;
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
