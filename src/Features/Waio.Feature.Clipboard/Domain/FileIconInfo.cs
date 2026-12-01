namespace Waio.Feature.Clipboard.Domain;

/// <summary>
/// 文件条目的图标纯逻辑:缓存键(普通文件按扩展名共用,自带图标的程序/快捷方式按路径,文件夹共用)
/// 与按类型细分的回退字形(系统图标加载前或拿不到时显示)。
/// </summary>
internal static class FileIconInfo
{
    public static bool LooksLikeDirectory(string? path) =>
        !string.IsNullOrEmpty(path) && (path.EndsWith('\\') || path.EndsWith('/'));

    public static string CacheKey(string path, bool isDirectory)
    {
        if (isDirectory || LooksLikeDirectory(path))
        {
            return "folder";
        }

        var trimmed = path.TrimEnd('\\', '/');
        var ext = Path.GetExtension(trimmed).ToLowerInvariant();
        return HasPerFileIcon(ext) ? "path:" + trimmed.ToLowerInvariant() : "ext:" + ext;
    }

    public static bool HasPerFileIcon(string lowerExtension) =>
        lowerExtension is ".exe" or ".lnk" or ".ico" or ".url" or ".appref-ms" or ".scr" or "";

    /// <summary>按扩展名/目录给出的 Segoe Fluent Icons 回退字形。</summary>
    public static string FallbackGlyph(string? path, bool isDirectory = false)
    {
        if (isDirectory || LooksLikeDirectory(path))
        {
            return "\uE8B7"; // Folder
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return "\uE8A5"; // Document
        }

        var ext = Path.GetExtension(path.TrimEnd('\\', '/')).ToLowerInvariant();
        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".svg" or ".ico" or ".tif" or ".tiff" or ".heic" or ".avif" => "\uE91B",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm" or ".flv" or ".m4v" => "\uE8B2",
            ".mp3" or ".wav" or ".flac" or ".aac" or ".ogg" or ".m4a" or ".wma" or ".opus" => "\uE8D6",
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".bz2" or ".xz" or ".tgz" => "\uE7B8",
            ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".py" or ".go" or ".rs" or ".java" or ".kt"
                or ".c" or ".cpp" or ".h" or ".hpp" or ".json" or ".xml" or ".yaml" or ".yml" or ".toml"
                or ".md" or ".html" or ".htm" or ".css" or ".scss" or ".sql" or ".sh" or ".ps1" or ".xaml"
                or ".csproj" or ".sln" => "\uE943",
            ".exe" or ".msi" or ".bat" or ".cmd" or ".lnk" or ".appref-ms" => "\uE756",
            ".xls" or ".xlsx" or ".csv" => "\uE80A",
            ".ppt" or ".pptx" => "\uE8A1",
            _ => "\uE8A5",
        };
    }
}
