using System.Text;
using SharpCompress.Archives;
using Waio.Feature.Launcher.Domain;

namespace Waio.Feature.Launcher.Infrastructure;

/// <summary>
/// 纯托管读取压缩包(.zip/.7z/.rar/.tar/.gz/.bz2/.xz)目录头与文件夹子项清单。
/// 压缩包只读元数据、绝不解压内容,防压缩炸弹且毫秒级响应。
/// </summary>
internal static class ArchiveAndFolderPreviewReader
{
    private const int MaxArchiveDisplay = 100;
    private const int MaxArchiveScan = 5000;
    private const int MaxFolderDisplay = 80;
    private const int MaxFolderScan = 2000;

    public static StructuredPreview? ReadArchive(string path)
    {
        try
        {
            using var stream = OfficePreviewReader.OpenShared(path);
            using var archive = ArchiveFactory.Open(stream);
            var lines = new List<string>(MaxArchiveDisplay);
            var fileCount = 0;
            var dirCount = 0;
            var scanned = 0;
            long totalSize = 0;
            var scanTruncated = false;

            foreach (var entry in archive.Entries)
            {
                scanned++;
                if (scanned > MaxArchiveScan)
                {
                    scanTruncated = true;
                    break;
                }

                if (entry.IsDirectory)
                {
                    dirCount++;
                }
                else
                {
                    fileCount++;
                    if (entry.Size > 0)
                    {
                        totalSize += entry.Size;
                    }
                }

                if (lines.Count < MaxArchiveDisplay)
                {
                    var key = (entry.Key ?? "").TrimEnd('/', '\\');
                    if (key.Length == 0)
                    {
                        continue;
                    }

                    lines.Add(entry.IsDirectory
                        ? $"{key}/"
                        : $"{key}  ({PreviewRules.FormatSize(Math.Max(0, entry.Size))})");
                }
            }

            var countText = scanTruncated ? $"超过 {MaxArchiveScan} 项" : $"{fileCount} 个文件" + (dirCount > 0 ? $" · {dirCount} 个文件夹" : "");
            var meta = totalSize > 0 ? $"{countText} · 解压后 {PreviewRules.FormatSize(totalSize)}" : countText;
            var sb = new StringBuilder();
            foreach (var line in lines)
            {
                sb.AppendLine(line);
            }

            if (fileCount + dirCount > lines.Count || scanTruncated)
            {
                sb.Append($"…(仅显示前 {lines.Count} 项)");
            }

            var text = sb.Length > 0 ? sb.ToString().TrimEnd() : "(空压缩包)";
            return new StructuredPreview(meta, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            || ex.GetType().Namespace?.StartsWith("SharpCompress", StringComparison.Ordinal) == true)
        {
            if (ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("crypt", StringComparison.OrdinalIgnoreCase))
            {
                return new StructuredPreview("受密码保护", "此压缩包目录已加密,无法预览列表。");
            }

            return null;
        }
    }

    public static StructuredPreview? ReadFolder(string path)
    {
        try
        {
            var dir = new DirectoryInfo(path);
            if (!dir.Exists)
            {
                return null;
            }

            var folders = new List<string>();
            var files = new List<(string Name, long Size)>();
            var total = 0;
            var truncated = false;

            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                total++;
                if (total > MaxFolderScan)
                {
                    truncated = true;
                    break;
                }

                if (entry is DirectoryInfo)
                {
                    if (folders.Count < MaxFolderDisplay)
                    {
                        folders.Add(entry.Name);
                    }
                }
                else if (entry is FileInfo fi && files.Count < MaxFolderDisplay)
                {
                    long len = -1;
                    try
                    {
                        len = fi.Length;
                    }
                    catch (IOException)
                    {
                    }

                    files.Add((fi.Name, len));
                }
            }

            folders.Sort(StringComparer.OrdinalIgnoreCase);
            files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

            var sb = new StringBuilder();
            var shown = 0;
            foreach (var name in folders)
            {
                if (shown >= MaxFolderDisplay)
                {
                    break;
                }

                sb.AppendLine($"{name}/");
                shown++;
            }

            foreach (var (name, len) in files)
            {
                if (shown >= MaxFolderDisplay)
                {
                    break;
                }

                sb.AppendLine(len >= 0 ? $"{name}  ({PreviewRules.FormatSize(len)})" : name);
                shown++;
            }

            var meta = truncated ? $"超过 {MaxFolderScan} 项" : $"共 {total} 项";
            if (total > shown || truncated)
            {
                sb.Append($"…(仅显示前 {shown} 项)");
            }

            var text = total == 0 ? "(空文件夹)" : sb.ToString().TrimEnd();
            return new StructuredPreview(meta, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
