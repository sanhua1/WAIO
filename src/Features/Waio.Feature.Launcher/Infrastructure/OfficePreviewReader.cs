using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Waio.Feature.Launcher.Domain;

namespace Waio.Feature.Launcher.Infrastructure;

internal sealed record StructuredPreview(string? MetaLine, string? Text, byte[]? CoverImage = null);

/// <summary>
/// 纯托管读取 Word(.docx)、PowerPoint(.pptx)、Excel(.xlsx/.xls/.xlsb) 与 RTF(.rtf) 的预览内容。
/// 全部以共享只读打开(正在被 Office 编辑的文件也能预览);XML 严格禁用 DTD 防 XXE / 实体炸弹。
/// </summary>
internal static partial class OfficePreviewReader
{
    private const int MaxTextChars = 24_000;
    private const int MaxCoverBytes = 2 * 1024 * 1024;
    private const int MaxSlides = 30;
    private const int MaxExcelCols = 12;

    private static readonly XmlReaderSettings SafeXml = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreWhitespace = true,
        MaxCharactersFromEntities = 0,
        MaxCharactersInDocument = 4_000_000,
    };

    static OfficePreviewReader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static StructuredPreview? ReadDocx(string path)
    {
        try
        {
            using var stream = OpenShared(path);
            if (IsEncryptedOfficePackage(stream))
            {
                return new StructuredPreview("受密码保护", "此 Word 文档已加密,无法预览内容。");
            }

            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            var cover = TryReadThumbnail(zip);
            var doc = zip.GetEntry("word/document.xml");
            if (doc is null)
            {
                return cover is null ? null : new StructuredPreview(null, "", cover);
            }

            using var xmlStream = doc.Open();
            using var reader = XmlReader.Create(xmlStream, SafeXml);
            var text = ParseWordDocument(reader);
            return new StructuredPreview(null, PreviewFormatters.Truncate(text), cover);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException)
        {
            return null;
        }
    }

    public static StructuredPreview? ReadPptx(string path)
    {
        try
        {
            using var stream = OpenShared(path);
            if (IsEncryptedOfficePackage(stream))
            {
                return new StructuredPreview("受密码保护", "此演示文稿已加密,无法预览内容。");
            }

            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            var cover = TryReadThumbnail(zip);
            var slides = zip.Entries
                .Select(e => (Entry: e, Number: SlideNumber(e.FullName)))
                .Where(x => x.Number > 0)
                .OrderBy(x => x.Number)
                .ToList();

            var sb = new StringBuilder();
            var shown = 0;
            foreach (var (entry, number) in slides)
            {
                if (shown >= MaxSlides || sb.Length >= MaxTextChars)
                {
                    break;
                }

                using var xmlStream = entry.Open();
                using var reader = XmlReader.Create(xmlStream, SafeXml);
                var slideText = ParseSlide(reader);
                shown++;
                if (string.IsNullOrWhiteSpace(slideText))
                {
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }

                sb.AppendLine($"── 第 {number} 页 ──");
                sb.AppendLine(slideText);
            }

            var meta = slides.Count > 0 ? $"共 {slides.Count} 页" : null;
            if (slides.Count > shown)
            {
                sb.AppendLine($"\n…(共 {slides.Count} 页,仅显示前 {shown} 页文字)");
            }

            var text = sb.Length > 0 ? PreviewFormatters.Truncate(sb.ToString().Trim()) : (slides.Count > 0 ? "(幻灯片无可读文字)" : "");
            return new StructuredPreview(meta, text, cover);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException)
        {
            return null;
        }
    }

    internal static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static bool IsEncryptedOfficePackage(Stream stream)
    {
        if (!stream.CanSeek || stream.Length < 4)
        {
            return false;
        }

        Span<byte> header = stackalloc byte[4];
        var read = stream.Read(header);
        stream.Position = 0;
        return read == 4 && header[0] == 0xD0 && header[1] == 0xCF && header[2] == 0x11 && header[3] == 0xE0;
    }

    private static byte[]? TryReadThumbnail(ZipArchive zip)
    {
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith("docProps/thumbnail.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var ext = Path.GetExtension(entry.FullName).ToLowerInvariant();
            if (ext is not (".jpeg" or ".jpg" or ".png" or ".gif" or ".bmp") || entry.Length is <= 0 or > MaxCoverBytes)
            {
                continue;
            }

            using var s = entry.Open();
            using var ms = new MemoryStream((int)entry.Length);
            s.CopyTo(ms);
            return ms.ToArray();
        }

        return null;
    }

    private static string ParseWordDocument(XmlReader reader)
    {
        var sb = new StringBuilder();
        while (reader.Read() && sb.Length < MaxTextChars)
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (reader.LocalName == "tbl")
            {
                var table = ReadWordTable(reader);
                if (table.Count > 0)
                {
                    if (sb.Length > 0)
                    {
                        sb.AppendLine();
                    }

                    sb.AppendLine(PreviewFormatters.FormatTable(table));
                    sb.AppendLine();
                }
            }
            else if (reader.LocalName == "p")
            {
                var line = ReadWordParagraph(reader);
                if (line.Length > 0)
                {
                    sb.AppendLine(line);
                }
            }
        }

        return sb.ToString().Trim();
    }

    private static string ReadWordParagraph(XmlReader reader)
    {
        if (reader.IsEmptyElement)
        {
            return "";
        }

        var depth = reader.Depth;
        var sb = new StringBuilder();
        while (reader.Read() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (reader.LocalName == "t")
            {
                sb.Append(reader.ReadElementContentAsString());
            }
            else if (reader.LocalName == "tab")
            {
                sb.Append('\t');
            }
            else if (reader.LocalName is "br" or "cr")
            {
                sb.AppendLine();
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static List<IReadOnlyList<string>> ReadWordTable(XmlReader reader)
    {
        var rows = new List<IReadOnlyList<string>>();
        if (reader.IsEmptyElement)
        {
            return rows;
        }

        var tableDepth = reader.Depth;
        while (reader.Read() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == tableDepth))
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "tr" && rows.Count < 40)
            {
                var row = ReadWordTableRow(reader);
                if (row.Count > 0)
                {
                    rows.Add(row);
                }
            }
        }

        return rows;
    }

    private static List<string> ReadWordTableRow(XmlReader reader)
    {
        var cells = new List<string>();
        if (reader.IsEmptyElement)
        {
            return cells;
        }

        var rowDepth = reader.Depth;
        while (reader.Read() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == rowDepth))
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "tc" && cells.Count < MaxExcelCols)
            {
                cells.Add(ReadWordTableCell(reader));
            }
        }

        return cells;
    }

    private static string ReadWordTableCell(XmlReader reader)
    {
        if (reader.IsEmptyElement)
        {
            return "";
        }

        var depth = reader.Depth;
        var parts = new List<string>();
        while (reader.Read() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "p")
            {
                var p = ReadWordParagraph(reader);
                if (p.Length > 0)
                {
                    parts.Add(p);
                }
            }
        }

        return string.Join(' ', parts);
    }

    private static int SlideNumber(string entryName)
    {
        const string prefix = "ppt/slides/slide";
        const string suffix = ".xml";
        if (!entryName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !entryName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return -1;
        }

        var mid = entryName.AsSpan(prefix.Length, entryName.Length - prefix.Length - suffix.Length);
        return int.TryParse(mid, CultureInfo.InvariantCulture, out var n) ? n : -1;
    }

    private static string ParseSlide(XmlReader reader)
    {
        var lines = new List<string>();
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "p" && !reader.IsEmptyElement)
            {
                var depth = reader.Depth;
                var sb = new StringBuilder();
                while (reader.Read() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "t")
                    {
                        sb.Append(reader.ReadElementContentAsString());
                    }
                    else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "br")
                    {
                        sb.Append(' ');
                    }
                }

                var text = sb.ToString().Trim();
                if (text.Length > 0)
                {
                    lines.Add(text);
                }
            }
        }

        return string.Join(Environment.NewLine, lines);
    }
}
