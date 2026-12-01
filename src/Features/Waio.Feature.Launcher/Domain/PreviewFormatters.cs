using System.Globalization;
using System.Text;

namespace Waio.Feature.Launcher.Domain;

/// <summary>
/// 预览内容的纯格式化逻辑:等宽表格对齐(中英文宽窄对齐)、RTF 纯文本提取、行数与字数截断。
/// </summary>
internal static class PreviewFormatters
{
    private static readonly Lazy<Encoding> Gb18030 = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(54936);
    });

    /// <summary>把二维单元格格式化成等宽对齐表格(首行下方加横线);全角字符按 2 列算宽度。</summary>
    public static string FormatTable(IReadOnlyList<IReadOnlyList<string>> rows, int maxCellWidth = 26)
    {
        if (rows.Count == 0)
        {
            return "";
        }

        var colCount = rows.Max(r => r.Count);
        if (colCount == 0)
        {
            return "";
        }

        var normalized = new List<string[]>(rows.Count);
        var widths = new int[colCount];
        foreach (var row in rows)
        {
            var cells = new string[colCount];
            for (var c = 0; c < colCount; c++)
            {
                var cell = c < row.Count ? CleanCell(row[c], maxCellWidth) : "";
                cells[c] = cell;
                widths[c] = Math.Max(widths[c], DisplayWidth(cell));
            }

            normalized.Add(cells);
        }

        var sb = new StringBuilder();
        for (var r = 0; r < normalized.Count; r++)
        {
            if (r > 0)
            {
                sb.AppendLine();
            }

            AppendRow(sb, normalized[r], widths);
            if (r == 0 && normalized.Count > 1)
            {
                sb.AppendLine();
                for (var c = 0; c < colCount; c++)
                {
                    if (c > 0)
                    {
                        sb.Append("─┼─");
                    }

                    sb.Append(new string('─', Math.Max(1, widths[c])));
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>从 RTF 源码提取可读纯文本:跳过字体表/颜色表等元数据组,解码 \uN 和 \'xx 字符。</summary>
    public static string ExtractRtfText(string rtf, int maxChars = 24_000)
    {
        var sb = new StringBuilder();
        var skipDepth = 0;
        var depth = 0;
        var hexBytes = new List<byte>();
        var i = 0;

        void FlushHex()
        {
            if (hexBytes.Count == 0)
            {
                return;
            }

            if (skipDepth == 0)
            {
                sb.Append(Gb18030.Value.GetString([.. hexBytes]));
            }

            hexBytes.Clear();
        }

        while (i < rtf.Length && sb.Length < maxChars)
        {
            var ch = rtf[i];
            if (ch == '{')
            {
                FlushHex();
                depth++;
                if (skipDepth == 0 && IsSkippableGroup(rtf, i + 1))
                {
                    skipDepth = depth;
                }

                i++;
                continue;
            }

            if (ch == '}')
            {
                FlushHex();
                if (skipDepth == depth)
                {
                    skipDepth = 0;
                }

                depth = Math.Max(0, depth - 1);
                i++;
                continue;
            }

            if (ch is '\r' or '\n')
            {
                i++;
                continue;
            }

            if (ch != '\\')
            {
                FlushHex();
                if (skipDepth == 0)
                {
                    sb.Append(ch);
                }

                i++;
                continue;
            }

            i++;
            if (i >= rtf.Length)
            {
                break;
            }

            var next = rtf[i];
            if (next is '\\' or '{' or '}')
            {
                FlushHex();
                if (skipDepth == 0)
                {
                    sb.Append(next);
                }

                i++;
                continue;
            }

            if (next == '\'')
            {
                if (i + 2 < rtf.Length && byte.TryParse(rtf.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                {
                    hexBytes.Add(b);
                    i += 3;
                }
                else
                {
                    i++;
                }

                continue;
            }

            FlushHex();
            if (next == '~')
            {
                if (skipDepth == 0)
                {
                    sb.Append(' ');
                }

                i++;
                continue;
            }

            if (!char.IsAsciiLetter(next))
            {
                i++;
                continue;
            }

            var start = i;
            while (i < rtf.Length && char.IsAsciiLetter(rtf[i]))
            {
                i++;
            }

            var word = rtf[start..i];
            var numStart = i;
            if (i < rtf.Length && rtf[i] == '-')
            {
                i++;
            }

            while (i < rtf.Length && char.IsAsciiDigit(rtf[i]))
            {
                i++;
            }

            var hasParam = i > numStart && !(i == numStart + 1 && rtf[numStart] == '-');
            var param = hasParam && int.TryParse(rtf.AsSpan(numStart, i - numStart), CultureInfo.InvariantCulture, out var p) ? p : 0;
            if (i < rtf.Length && rtf[i] == ' ')
            {
                i++;
            }

            if (skipDepth > 0)
            {
                continue;
            }

            if (word is "par" or "line")
            {
                sb.AppendLine();
            }
            else if (word == "tab")
            {
                sb.Append('\t');
            }
            else if (word == "u" && hasParam)
            {
                var code = param < 0 ? param + 65536 : param;
                if (code is >= 0 and <= 0xFFFF)
                {
                    sb.Append((char)code);
                }

                // \uN 后紧跟一个替身字符(常见为 '?' 或 \'xx),跳过它
                if (i < rtf.Length)
                {
                    if (rtf[i] == '\\' && i + 3 < rtf.Length && rtf[i + 1] == '\'')
                    {
                        i += 4;
                    }
                    else if (rtf[i] is not ('{' or '}' or '\\'))
                    {
                        i++;
                    }
                }
            }
        }

        FlushHex();
        return sb.ToString().Trim();
    }

    public static string Truncate(string text, int maxLines = 400, int maxChars = 24_000)
    {
        if (text.Length > maxChars)
        {
            text = text[..maxChars] + "\n…(内容较长,仅显示开头)";
        }

        var index = -1;
        for (var line = 0; line < maxLines; line++)
        {
            index = text.IndexOf('\n', index + 1);
            if (index < 0)
            {
                return text;
            }
        }

        return text[..index] + "\n…(内容较长,仅显示前 " + maxLines + " 行)";
    }

    private static bool IsSkippableGroup(string rtf, int index)
    {
        while (index < rtf.Length && rtf[index] is ' ' or '\r' or '\n')
        {
            index++;
        }

        if (index + 1 >= rtf.Length || rtf[index] != '\\')
        {
            return false;
        }

        if (rtf[index + 1] == '*')
        {
            return true;
        }

        var start = index + 1;
        var end = start;
        while (end < rtf.Length && char.IsAsciiLetter(rtf[end]))
        {
            end++;
        }

        var word = rtf[start..end];
        return word is "fonttbl" or "colortbl" or "stylesheet" or "info" or "pict" or "object"
            or "header" or "footer" or "headerl" or "headerr" or "footerl" or "footerr" or "listtable" or "listoverridetable";
    }

    private static string CleanCell(string value, int maxWidth)
    {
        var single = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (DisplayWidth(single) <= maxWidth)
        {
            return single;
        }

        var sb = new StringBuilder();
        var w = 0;
        foreach (var ch in single)
        {
            var cw = CharWidth(ch);
            if (w + cw > maxWidth - 1)
            {
                break;
            }

            sb.Append(ch);
            w += cw;
        }

        sb.Append('…');
        return sb.ToString();
    }

    private static void AppendRow(StringBuilder sb, string[] cells, int[] widths)
    {
        for (var c = 0; c < cells.Length; c++)
        {
            if (c > 0)
            {
                sb.Append(" │ ");
            }

            sb.Append(cells[c]);
            var pad = widths[c] - DisplayWidth(cells[c]);
            if (c < cells.Length - 1 && pad > 0)
            {
                sb.Append(' ', pad);
            }
        }
    }

    private static int DisplayWidth(string text)
    {
        var width = 0;
        foreach (var ch in text)
        {
            width += CharWidth(ch);
        }

        return width;
    }

    private static int CharWidth(char ch) =>
        ch is >= '\u1100' and <= '\u11FF'
            or >= '\u2E80' and <= '\u9FFF'
            or >= '\uAC00' and <= '\uD7AF'
            or >= '\uF900' and <= '\uFAFF'
            or >= '\uFE10' and <= '\uFE6F'
            or >= '\uFF01' and <= '\uFF60'
            or >= '\uFFE0' and <= '\uFFE6'
            ? 2
            : 1;
}
