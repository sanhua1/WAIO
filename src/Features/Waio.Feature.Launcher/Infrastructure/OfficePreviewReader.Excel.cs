using System.Globalization;
using System.Text;
using ExcelDataReader;
using Waio.Feature.Launcher.Domain;

namespace Waio.Feature.Launcher.Infrastructure;

/// <summary>Excel(.xlsx/.xls/.xlsb)与 RTF(.rtf)的纯托管读取器。</summary>
internal static partial class OfficePreviewReader
{
    private const int MaxSheets = 3;
    private const int MaxExcelRows = 60;
    private const int MaxRtfBytes = 256 * 1024;

    public static StructuredPreview? ReadExcel(string path)
    {
        try
        {
            using var stream = OpenShared(path);
            using var reader = ExcelReaderFactory.CreateReader(stream);
            var sheetNames = new List<string>();
            var sb = new StringBuilder();
            var sheetIndex = 0;

            do
            {
                var name = string.IsNullOrWhiteSpace(reader.Name) ? $"Sheet{sheetIndex + 1}" : reader.Name;
                sheetNames.Add(name);
                if (sheetIndex < MaxSheets && sb.Length < MaxTextChars)
                {
                    var rows = ReadSheetRows(reader, out var moreRows, out var moreCols);
                    if (sb.Length > 0)
                    {
                        sb.AppendLine();
                        sb.AppendLine();
                    }

                    sb.AppendLine($"── {name} ──");
                    if (rows.Count == 0)
                    {
                        sb.Append("(空工作表)");
                    }
                    else
                    {
                        sb.Append(PreviewFormatters.FormatTable(rows));
                        if (moreRows || moreCols)
                        {
                            sb.AppendLine();
                            sb.Append($"…(表格较大,仅显示前 {rows.Count} 行 × {rows.Max(r => r.Count)} 列)");
                        }
                    }
                }

                sheetIndex++;
            }
            while (reader.NextResult());

            var meta = sheetNames.Count switch
            {
                0 => null,
                <= 4 => $"{sheetNames.Count} 个工作表: {string.Join("、", sheetNames)}",
                _ => $"{sheetNames.Count} 个工作表: {string.Join("、", sheetNames.Take(4))}…",
            };
            return new StructuredPreview(meta, PreviewFormatters.Truncate(sb.ToString().Trim()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            || ex.GetType().Namespace?.StartsWith("ExcelDataReader", StringComparison.Ordinal) == true)
        {
            if (ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("encrypt", StringComparison.OrdinalIgnoreCase))
            {
                return new StructuredPreview("受密码保护", "此表格已加密,无法预览内容。");
            }

            return null;
        }
    }

    public static StructuredPreview? ReadRtf(string path)
    {
        try
        {
            using var stream = OpenShared(path);
            var buffer = new byte[MaxRtfBytes];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var raw = Encoding.ASCII.GetString(buffer, 0, read);
            var text = PreviewFormatters.ExtractRtfText(raw, MaxTextChars);
            return new StructuredPreview(null, PreviewFormatters.Truncate(text));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static List<IReadOnlyList<string>> ReadSheetRows(IExcelDataReader reader, out bool moreRows, out bool moreCols)
    {
        var rows = new List<IReadOnlyList<string>>();
        moreRows = false;
        moreCols = false;
        var colLimit = Math.Min(reader.FieldCount, MaxExcelCols);
        if (reader.FieldCount > MaxExcelCols)
        {
            moreCols = true;
        }

        while (reader.Read())
        {
            var fieldCount = reader.FieldCount;
            if (fieldCount > MaxExcelCols)
            {
                moreCols = true;
            }

            var takeCols = Math.Min(fieldCount, Math.Max(colLimit, MaxExcelCols));
            if (rows.Count >= MaxExcelRows)
            {
                moreRows = true;
                break;
            }

            var cells = new string[takeCols];
            var anyNonEmpty = false;
            for (var c = 0; c < takeCols; c++)
            {
                var text = FormatCellValue(reader.GetValue(c));
                cells[c] = text;
                anyNonEmpty |= text.Length > 0;
            }

            if (anyNonEmpty)
            {
                rows.Add(cells);
            }
        }

        return rows;
    }

    private static string FormatCellValue(object? value) => value switch
    {
        null or DBNull => "",
        DateTime dt => dt.TimeOfDay == TimeSpan.Zero
            ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        double d => d.ToString("G12", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };
}
