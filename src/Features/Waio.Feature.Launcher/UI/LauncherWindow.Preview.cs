using Microsoft.UI.Xaml;
using Waio.Feature.Launcher.Domain;
using Waio.Feature.Launcher.Infrastructure;
using Windows.Storage.Streams;

namespace Waio.Feature.Launcher.UI;

/// <summary>
/// 右侧预览框:上面是完整文件名、完整路径与元信息,下面是内容——
/// 纯文本(含自动嗅探)、Word/PPT/Excel/RTF、压缩包、文件夹、WinRT PDF 多页渲染、图片按物理像素解码,
/// .lnk 快捷方式自动跟随本机目标路径预览;其余显示系统类型名 + "没有预览"。见 ADR-0028 / ADR-0034。
/// 图像与 PDF 渲染拆在 <c>.Preview.Media.cs</c>。
/// </summary>
internal sealed partial class LauncherWindow
{
    /// <summary>选中项停留这么久才读内容:按住 ↓ 快速划过时不去逐个读文件。</summary>
    private static readonly TimeSpan PreviewDelay = TimeSpan.FromMilliseconds(70);

    private const int PreviewIconDip = 64;
    private const uint MaxPdfPages = 5;

    private readonly Func<string, Task<string?>> _resolveLink;
    private bool _previewVisible = true;
    private string? _previewKey;
    private int _previewVersion;
    private readonly List<IRandomAccessStream> _previewStreams = [];

    private void SetPreviewVisible(bool visible)
    {
        _previewVisible = visible;
        PreviewColumn.Width = visible ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        PreviewDividerColumn.Width = new GridLength(visible ? 1 : 0);
        PreviewPane.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            ClearPreview();
        }
    }

    /// <summary>选中项变了就换预览;同一项(重新搜索后又是它)不重读。</summary>
    private void UpdatePreview(LauncherItem? item)
    {
        var key = item is null ? null : item.Id + "\n" + item.Target;
        if (!_previewVisible || key == _previewKey)
        {
            return;
        }

        _previewKey = key;
        var version = ++_previewVersion;
        ResetPreviewBody();
        PreviewName.Text = item?.Title ?? "";
        PreviewPath.Text = item is null ? "" : PathLine(item);
        if (item is not null)
        {
            Fire(() => LoadPreviewAsync(item, version));
        }
    }

    private void ClearPreview()
    {
        _previewKey = null;
        _previewVersion++;
        PreviewName.Text = "";
        PreviewPath.Text = "";
        ResetPreviewBody();
    }

    private static string PathLine(LauncherItem item) => item.Kind switch
    {
        LauncherItemKind.File or LauncherItemKind.Folder => item.Path ?? item.Target,
        LauncherItemKind.Web => item.Target,
        _ => item.Path ?? item.Subtitle,
    };

    private void ResetPreviewBody()
    {
        PreviewMeta.Visibility = Visibility.Collapsed;
        PreviewMeta.Text = "";
        PreviewTextScroller.Visibility = Visibility.Collapsed;
        PreviewTextScroller.HorizontalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Disabled;
        PreviewText.TextWrapping = TextWrapping.Wrap;
        PreviewText.Text = "";
        PreviewCoverFrame.Visibility = Visibility.Collapsed;
        PreviewCoverImage.Source = null;
        PreviewPdfScroller.Visibility = Visibility.Collapsed;
        PreviewPdfPages.Children.Clear();
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewImage.Source = null;
        PreviewNone.Visibility = Visibility.Collapsed;
        PreviewIcon.Source = null;
        PreviewGlyph.Visibility = Visibility.Visible;
        foreach (var stream in _previewStreams)
        {
            stream.Dispose();
        }

        _previewStreams.Clear();
    }

    private async Task LoadPreviewAsync(LauncherItem item, int version)
    {
        await Task.Delay(PreviewDelay);
        if (version != _previewVersion)
        {
            return;
        }

        if (item.Kind is not (LauncherItemKind.File or LauncherItemKind.Folder) || item.Path is not { } path)
        {
            if (item.Kind != LauncherItemKind.MoreFiles)
            {
                await ShowNoPreviewAsync(item, item.Kind == LauncherItemKind.Web ? "网页搜索" : "应用", "", version);
            }

            return;
        }

        var effectivePath = path;
        var effectiveIsDir = item.Kind == LauncherItemKind.Folder;
        string? shortcutPrefix = null;

        if (!effectiveIsDir && path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var target = await _resolveLink(path);
            if (version != _previewVersion)
            {
                return;
            }

            if (target is not null)
            {
                var (exists, isDir) = await Task.Run(() =>
                {
                    var dir = Directory.Exists(target);
                    return (dir || File.Exists(target), dir);
                });
                if (version != _previewVersion)
                {
                    return;
                }

                if (!exists)
                {
                    await ShowNoPreviewAsync(item, $"快捷方式 → {target}", "快捷方式指向的目标不存在", version);
                    return;
                }

                effectivePath = target;
                effectiveIsDir = isDir;
                shortcutPrefix = $"快捷方式 → {target}";
            }
        }

        var data = await Task.Run(() => FilePreviewLoader.Load(effectivePath, effectiveIsDir));
        if (version != _previewVersion)
        {
            return;
        }

        var type = data.Size >= 0 ? $"{data.TypeName} · {PreviewRules.FormatSize(data.Size)}" : data.TypeName;
        var header = shortcutPrefix is null ? type : $"{shortcutPrefix}\n{type}";

        switch (data.Kind)
        {
            case PreviewKind.Text:
                ShowMeta(header);
                ShowTextBody(data.Text!.Length == 0 ? "(空文件)" : data.Text, horizontalScroll: false);
                break;
            case PreviewKind.Word or PreviewKind.PowerPoint or PreviewKind.Excel or PreviewKind.Rtf or PreviewKind.Archive or PreviewKind.Folder:
                ShowMeta(string.IsNullOrEmpty(data.MetaLine) ? header : $"{header} · {data.MetaLine}");
                if (data.CoverImage is { Length: > 0 })
                {
                    await ShowCoverImageAsync(data.CoverImage, version);
                }

                if (version == _previewVersion)
                {
                    var fallback = data.Kind == PreviewKind.Folder ? "(空文件夹)" : "(没有可读内容)";
                    ShowTextBody(string.IsNullOrEmpty(data.Text) ? fallback : data.Text, horizontalScroll: data.Kind == PreviewKind.Excel);
                }

                break;
            case PreviewKind.Image when await ShowImageAsync(effectivePath, version):
                ShowMeta(header);
                break;
            case PreviewKind.Image:
                await ShowNoPreviewAsync(item, header, "无法预览这张图片", version);
                break;
            case PreviewKind.Pdf when await ShowPdfAsync(effectivePath, header, version):
                break;
            case PreviewKind.Pdf:
                await ShowNoPreviewAsync(item, header, "无法预览此 PDF(可能受密码保护或已损坏)", version);
                break;
            default:
                await ShowNoPreviewAsync(item, header, "没有预览", version);
                break;
        }
    }

    private void ShowMeta(string text)
    {
        PreviewMeta.Text = text;
        PreviewMeta.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowTextBody(string text, bool horizontalScroll)
    {
        PreviewTextScroller.HorizontalScrollBarVisibility = horizontalScroll
            ? Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto
            : Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Disabled;
        PreviewText.TextWrapping = horizontalScroll ? TextWrapping.NoWrap : TextWrapping.Wrap;
        PreviewText.Text = text;
        PreviewTextScroller.ChangeView(0, 0, null, disableAnimation: true);
        PreviewTextScroller.Visibility = Visibility.Visible;
    }
}
