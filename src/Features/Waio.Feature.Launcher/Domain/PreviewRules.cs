using System.Text;

namespace Waio.Feature.Launcher.Domain;

internal enum PreviewKind
{
    /// <summary>没有预览:只显示类型、大小和大图标。</summary>
    None,
    Text,
    Image,
    Pdf,
    Word,
    PowerPoint,
    Excel,
    Rtf,
    Archive,
    Folder,

    /// <summary>未知扩展名或无后缀文件:读开头少量字节嗅探,确认是文本再显示。</summary>
    ProbeText,
}

/// <summary>
/// 右侧预览框的规则(ADR-0028 / ADR-0034):
/// 纯托管解析文本(含自动嗅探)、图片、Word/PPT/Excel/RTF、压缩包、文件夹,PDF 走系统内置 WinRT API;
/// 不调用第三方 COM 预览处理程序(IPreviewHandler),保持管理员进程安全与切换秒开。
/// </summary>
internal static class PreviewRules
{
    /// <summary>文本最多读这么多字节(只看开头,够填满预览框;大日志不卡)。</summary>
    public const int MaxTextBytes = 64 * 1024;

    /// <summary>未知扩展名文件做文本嗅探时读取的字节数。</summary>
    public const int ProbeBytes = 8 * 1024;

    /// <summary>超过这个大小的图片不解码。</summary>
    public const long MaxImageBytes = 50L * 1024 * 1024;

    /// <summary>超过这个大小的 Office 文档不解析,防卡顿。</summary>
    public const long MaxOfficeBytes = 50L * 1024 * 1024;

    /// <summary>超过这个大小的 PDF 不渲染。</summary>
    public const long MaxPdfBytes = 100L * 1024 * 1024;

    /// <summary>超过这个大小的压缩包不扫描目录。</summary>
    public const long MaxArchiveBytes = 500L * 1024 * 1024;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".mdx", ".log", ".csv", ".tsv", ".json", ".jsonc", ".jsonl", ".xml", ".xaml", ".html", ".htm",
        ".css", ".scss", ".less", ".svg", ".ini", ".cfg", ".conf", ".config", ".toml", ".yaml", ".yml", ".properties", ".env",
        ".gitignore", ".gitattributes", ".editorconfig", ".dockerignore", ".npmrc", ".eslintrc", ".prettierrc",
        ".cs", ".csproj", ".props", ".targets", ".sln", ".slnx", ".vb", ".fs", ".fsproj", ".c", ".h", ".cpp", ".hpp", ".cc", ".cxx",
        ".java", ".kt", ".kts", ".gradle", ".groovy", ".scala", ".go", ".mod", ".sum", ".rs", ".py", ".pyw", ".pyi", ".rb", ".php",
        ".js", ".mjs", ".cjs", ".ts", ".mts", ".cts", ".tsx", ".jsx", ".vue", ".svelte", ".astro", ".swift", ".dart", ".lua",
        ".sql", ".graphql", ".gql", ".proto", ".tf", ".hcl", ".cmake", ".mk", ".nix", ".zig", ".r",
        ".sh", ".bash", ".zsh", ".fish", ".ps1", ".psm1", ".psd1", ".bat", ".cmd", ".reg", ".inf",
        ".srt", ".ass", ".vtt", ".lrc", ".tex", ".bib", ".rst", ".adoc", ".diff", ".patch", ".iss",
    };

    private static readonly HashSet<string> TextFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Dockerfile", "Makefile", "GNUmakefile", "CMakeLists.txt", "Vagrantfile", "Gemfile", "Rakefile", "Procfile",
        "LICENSE", "LICENCE", "NOTICE", "README", "CHANGELOG", "AUTHORS", "COPYING", "hosts",
    };

    /// <summary>WIC 能解码的常见图片(Windows 10/11 自带解码器)。</summary>
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".jfif", ".gif", ".bmp", ".dib", ".ico", ".tif", ".tiff", ".webp",
    };

    private static readonly HashSet<string> ExcelExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xlsx", ".xls", ".xlsb",
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz",
    };

    /// <summary>明确的二进制格式:跳过文本嗅探,直接无预览。</summary>
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".msi", ".msp", ".msu", ".ocx", ".drv", ".cpl", ".scr", ".com", ".lnk", ".cab",
        ".pdb", ".obj", ".lib", ".o", ".a", ".so", ".dylib", ".class", ".jar", ".war", ".pyc", ".pyd", ".wasm", ".nupkg",
        ".bin", ".dat", ".pak", ".iso", ".img", ".vhd", ".vhdx", ".vmdk", ".dmg", ".deb", ".rpm", ".apk", ".ipa",
        ".db", ".sqlite", ".sqlite3", ".mdb", ".accdb", ".ldf", ".mdf", ".evtx", ".etl", ".dmp", ".pch", ".ilk",
        ".doc", ".ppt", ".wps", ".et", ".dps", ".one", ".epub", ".mobi", ".azw3", ".chm",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".mpeg", ".mpg", ".3gp", ".rmvb",
        ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma", ".opus", ".mid", ".midi",
        ".ttf", ".otf", ".woff", ".woff2", ".eot", ".fon",
        ".psd", ".ai", ".indd", ".sketch", ".fig", ".blend", ".fbx", ".stl", ".3ds", ".heic", ".avif", ".raw", ".cr2", ".nef", ".dng",
    };

    private static readonly Lazy<Encoding> Gb18030 = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(54936);
    });

    public static PreviewKind KindOf(string path)
    {
        var extension = Path.GetExtension(path);
        if (ImageExtensions.Contains(extension))
        {
            return PreviewKind.Image;
        }

        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return PreviewKind.Pdf;
        }

        if (extension.Equals(".docx", StringComparison.OrdinalIgnoreCase))
        {
            return PreviewKind.Word;
        }

        if (extension.Equals(".pptx", StringComparison.OrdinalIgnoreCase))
        {
            return PreviewKind.PowerPoint;
        }

        if (ExcelExtensions.Contains(extension))
        {
            return PreviewKind.Excel;
        }

        if (extension.Equals(".rtf", StringComparison.OrdinalIgnoreCase))
        {
            return PreviewKind.Rtf;
        }

        if (ArchiveExtensions.Contains(extension))
        {
            return PreviewKind.Archive;
        }

        var fileName = Path.GetFileName(path);
        if (TextExtensions.Contains(extension) || TextExtensions.Contains(fileName) || TextFileNames.Contains(fileName))
        {
            return PreviewKind.Text;
        }

        if (BinaryExtensions.Contains(extension))
        {
            return PreviewKind.None;
        }

        return PreviewKind.ProbeText;
    }

    /// <summary>
    /// 判断样本字节是否像可读纯文本:有 UTF BOM 直接通过;排除常见二进制魔数与 NUL 字节,
    /// 并要求非常规控制字符占比低于 2%。
    /// </summary>
    public static bool LooksLikeText(ReadOnlySpan<byte> sample)
    {
        if (sample.IsEmpty)
        {
            return true;
        }

        if (sample.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])
            || sample.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])
            || sample.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return true;
        }

        if (HasBinarySignature(sample))
        {
            return false;
        }

        var suspicious = 0;
        for (var i = 0; i < sample.Length; i++)
        {
            var b = sample[i];
            if (b == 0)
            {
                return false;
            }

            if ((b < 0x20 && b is not (0x09 or 0x0A or 0x0D or 0x0C or 0x08 or 0x1B)) || b == 0x7F)
            {
                suspicious++;
            }
        }

        return suspicious * 50 <= sample.Length; // <= 2%
    }

    private static bool HasBinarySignature(ReadOnlySpan<byte> b) =>
        b.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x5A]) // MZ (PE)
        || b.StartsWith((ReadOnlySpan<byte>)[0x7F, 0x45, 0x4C, 0x46]) // ELF
        || b.StartsWith((ReadOnlySpan<byte>)[0x50, 0x4B, 0x03, 0x04]) // ZIP / OOXML
        || b.StartsWith((ReadOnlySpan<byte>)[0x25, 0x50, 0x44, 0x46, 0x2D]) // %PDF-
        || b.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]) // PNG
        || b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) // JPEG
        || b.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]) // 7z
        || b.StartsWith((ReadOnlySpan<byte>)[0x52, 0x61, 0x72, 0x21]) // RAR
        || b.StartsWith((ReadOnlySpan<byte>)[0x1F, 0x8B, 0x08]) // GZIP
        || b.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0]) // OLE2 (.doc/.xls/.ppt)
        || b.StartsWith("SQLite format 3\0"u8);

    /// <summary>
    /// 把文件开头的字节解成文字:有 BOM 按 BOM;否则先按 UTF-8 严格解,不合法再按 GB18030(中文 Windows 的老文件)。
    /// 含 NUL 的(且不是 UTF-16)当作二进制,返回 null。截断处如果切开了一个多字节字符,丢掉那半个字。
    /// </summary>
    public static string? Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return Lenient(new UTF8Encoding(false), bytes[3..]);
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            return Lenient(Encoding.Unicode, bytes[2..(2 + ((bytes.Length - 2) & ~1))]);
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return Lenient(Encoding.BigEndianUnicode, bytes[2..(2 + ((bytes.Length - 2) & ~1))]);
        }

        if (bytes.Contains((byte)0))
        {
            return null;
        }

        var utf8 = TrimPartialUtf8(bytes);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(utf8);
        }
        catch (DecoderFallbackException)
        {
            return Lenient(Gb18030.Value, bytes);
        }
    }

    /// <summary>末尾被截断的不完整 UTF-8 字符去掉(否则严格解码会误判成"不是 UTF-8")。</summary>
    internal static ReadOnlySpan<byte> TrimPartialUtf8(ReadOnlySpan<byte> bytes)
    {
        for (var back = 1; back <= Math.Min(3, bytes.Length); back++)
        {
            var b = bytes[^back];
            if ((b & 0xC0) == 0x80)
            {
                continue;
            }

            var need = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1;
            return need > back ? bytes[..^back] : bytes;
        }

        return bytes;
    }

    private static string Lenient(Encoding encoding, ReadOnlySpan<byte> bytes) => encoding.GetString(bytes).TrimEnd('\uFFFD');

    /// <summary>只允许跟随本机磁盘上的目标路径(排除网络 UNC 路径防断网卡顿,排除套娃 .lnk 防循环)。</summary>
    public static bool IsSafeShortcutTarget(string? target) =>
        target is { Length: >= 3 }
        && char.IsAsciiLetter(target[0])
        && target[1] == ':'
        && target[2] == '\\'
        && !target.Contains('"')
        && !target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);

    /// <summary>预览框里显示的大小:"12.3 KB"。</summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} 字节",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };
}
