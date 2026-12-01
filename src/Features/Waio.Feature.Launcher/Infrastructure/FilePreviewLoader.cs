using System.Runtime.InteropServices;
using Waio.Feature.Launcher.Domain;

namespace Waio.Feature.Launcher.Infrastructure;

/// <summary>预览框要显示的数据(在后台线程读好,UI 线程只负责显示)。</summary>
/// <param name="TypeName">系统的文件类型名("文本文档""PNG 文件")。</param>
/// <param name="Text">文本或结构化预览内容;不适用或读不出来为 null。</param>
/// <param name="MetaLine">可选的附加摘要(如"共 12 页""3 个工作表""共 28 项")。</param>
/// <param name="CoverImage">可选的文档内嵌封面缩略图字节(如 .docx / .pptx 的 docProps/thumbnail)。</param>
internal sealed record FilePreviewData(
    PreviewKind Kind,
    string TypeName,
    long Size,
    string? Text,
    string? MetaLine = null,
    byte[]? CoverImage = null);

/// <summary>读预览用的数据:类型、大小、纯文本/自动嗅探、Office 文档、压缩包与文件夹清单。全部共享只读打开。</summary>
internal static class FilePreviewLoader
{
    /// <summary>文本最多显示这么多行(TextBlock 太长会卡)。</summary>
    private const int MaxLines = 400;

    public static FilePreviewData Load(string path, bool isDirectory)
    {
        var typeName = TypeName(path, isDirectory);
        if (isDirectory)
        {
            var folder = ArchiveAndFolderPreviewReader.ReadFolder(path);
            return folder is null
                ? new FilePreviewData(PreviewKind.None, typeName, -1, null)
                : new FilePreviewData(PreviewKind.Folder, typeName, -1, folder.Text, folder.MetaLine);
        }

        var size = TryLength(path);
        var kind = PreviewRules.KindOf(path);
        return kind switch
        {
            PreviewKind.Image => new FilePreviewData(size <= PreviewRules.MaxImageBytes ? PreviewKind.Image : PreviewKind.None, typeName, size, null),
            PreviewKind.Pdf => new FilePreviewData(size <= PreviewRules.MaxPdfBytes ? PreviewKind.Pdf : PreviewKind.None, typeName, size, null),
            PreviewKind.Text => LoadText(path, typeName, size, probe: false),
            PreviewKind.ProbeText => LoadText(path, typeName, size, probe: true),
            PreviewKind.Word => LoadStructured(path, PreviewKind.Word, typeName, size, PreviewRules.MaxOfficeBytes, OfficePreviewReader.ReadDocx),
            PreviewKind.PowerPoint => LoadStructured(path, PreviewKind.PowerPoint, typeName, size, PreviewRules.MaxOfficeBytes, OfficePreviewReader.ReadPptx),
            PreviewKind.Excel => LoadStructured(path, PreviewKind.Excel, typeName, size, PreviewRules.MaxOfficeBytes, OfficePreviewReader.ReadExcel),
            PreviewKind.Rtf => LoadStructured(path, PreviewKind.Rtf, typeName, size, PreviewRules.MaxOfficeBytes, OfficePreviewReader.ReadRtf),
            PreviewKind.Archive => LoadStructured(path, PreviewKind.Archive, typeName, size, PreviewRules.MaxArchiveBytes, ArchiveAndFolderPreviewReader.ReadArchive),
            _ => new FilePreviewData(PreviewKind.None, typeName, size, null),
        };
    }

    private static FilePreviewData LoadStructured(
        string path, PreviewKind kind, string typeName, long size, long maxBytes, Func<string, StructuredPreview?> read)
    {
        if (size < 0 || size > maxBytes)
        {
            return new FilePreviewData(PreviewKind.None, typeName, size, null);
        }

        var result = read(path);
        return result is null
            ? new FilePreviewData(PreviewKind.None, typeName, size, null)
            : new FilePreviewData(kind, typeName, size, result.Text, result.MetaLine, result.CoverImage);
    }

    private static FilePreviewData LoadText(string path, string typeName, long size, bool probe)
    {
        var text = ReadText(path, probe);
        return text is null
            ? new FilePreviewData(PreviewKind.None, typeName, size, null)
            : new FilePreviewData(PreviewKind.Text, typeName, size, text);
    }

    private static long TryLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    private static string? ReadText(string path, bool probe)
    {
        try
        {
            using var stream = OfficePreviewReader.OpenShared(path);
            var buffer = new byte[PreviewRules.MaxTextBytes];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var sampleLen = Math.Min(read, PreviewRules.ProbeBytes);
            if (probe && !PreviewRules.LooksLikeText(buffer.AsSpan(0, sampleLen)))
            {
                return null;
            }

            return PreviewRules.Decode(buffer.AsSpan(0, read)) is { } text ? PreviewFormatters.Truncate(text, MaxLines) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>系统的文件类型名(按扩展名查注册表,不碰磁盘);查不到用"XXX 文件"。</summary>
    private static string TypeName(string path, bool isDirectory)
    {
        var info = default(ShFileInfo);
        var attributes = isDirectory ? FileAttributeDirectory : FileAttributeNormal;
        if (SHGetFileInfoW(path, attributes, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiTypeName | ShgfiUseFileAttributes) != 0
            && !string.IsNullOrWhiteSpace(info.TypeName))
        {
            return info.TypeName;
        }

        if (isDirectory)
        {
            return "文件夹";
        }

        var extension = Path.GetExtension(path).TrimStart('.');
        return extension.Length == 0 ? "文件" : $"{extension.ToUpperInvariant()} 文件";
    }

    private const uint ShgfiTypeName = 0x400, ShgfiUseFileAttributes = 0x10;
    private const uint FileAttributeDirectory = 0x10, FileAttributeNormal = 0x80;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public nint Icon;
        public int Index;
        public uint Attributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfoW(string path, uint attributes, ref ShFileInfo info, uint size, uint flags);
}
