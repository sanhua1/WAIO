using System.IO.Compression;
using System.Text;
using Waio.Feature.Launcher.Domain;
using Waio.Feature.Launcher.Infrastructure;
using Waio.Feature.Launcher.Panel;
using Waio.UI;

namespace Waio.Feature.Launcher.Tests;

/// <summary>面板大小(按显示器百分比 + 逻辑像素上下限)和预览规则。</summary>
public class PreviewAndSizeTests
{
    private static ScreenRect Bounds(int workWidth, int workHeight, double scale, int widthPercent = 40, int heightPercent = 40) =>
        PanelGeometry.Bounds(new PanelPlacement(new ScreenRect(0, 0, workWidth, workHeight), scale, widthPercent, heightPercent), 56);

    [Fact]
    public void 四K_150缩放_正好是工作区的40百分比()
    {
        var bounds = Bounds(3840, 2112, 1.5);

        Assert.Equal(1536, bounds.Width);
        Assert.Equal(845, bounds.Height);
        Assert.Equal((3840 - 1536) / 2, bounds.Left); // 水平居中
        Assert.True(PanelGeometry.ShowsPreview(bounds.Width / 1.5));
    }

    [Fact]
    public void 小屏高缩放_不低于逻辑像素下限_列表和预览放得下()
    {
        var bounds = Bounds(1920, 1032, 1.5); // 40% 只有 512 × 275 逻辑像素

        Assert.Equal(1140, bounds.Width); // 760 逻辑像素
        Assert.Equal(630, bounds.Height); // 420 逻辑像素
        Assert.True(PanelGeometry.ShowsPreview(bounds.Width / 1.5));
    }

    [Fact]
    public void 大屏低缩放_不超过逻辑像素上限()
    {
        var bounds = Bounds(3840, 2112, 1.0);

        Assert.Equal(1400, bounds.Width);
        Assert.Equal(845, bounds.Height);
    }

    [Fact]
    public void 极小屏幕_不超出工作区_太窄时收起预览()
    {
        var bounds = Bounds(640, 480, 1.0);

        Assert.Equal(608, bounds.Width); // 工作区的 95%
        Assert.True(bounds.Top >= 0 && bounds.Bottom <= 480);
        Assert.False(PanelGeometry.ShowsPreview(bounds.Width));
    }

    [Fact]
    public void 百分比越界_夹到合理范围()
    {
        Assert.Equal(PanelGeometry.MinPercent, PanelGeometry.ClampPercent(1));
        Assert.Equal(PanelGeometry.MaxPercent, PanelGeometry.ClampPercent(500));
        Assert.Equal(Bounds(3840, 2112, 1.5, 90, 90), Bounds(3840, 2112, 1.5, 300, 300));
    }

    [Fact]
    public void 搜索框在黄金分割附近_面板不超出工作区底部()
    {
        var bounds = Bounds(3840, 2112, 1.5, 40, 90);

        Assert.True(bounds.Bottom <= 2112);
        Assert.True(bounds.Top >= 0);
    }

    [Theory]
    [InlineData(@"C:\a\readme.MD", "Text")]
    [InlineData(@"C:\a\app.log", "Text")]
    [InlineData(@"C:\a\.gitignore", "Text")]
    [InlineData(@"C:\a\Dockerfile", "Text")]
    [InlineData(@"C:\a\photo.JPG", "Image")]
    [InlineData(@"C:\a\pic.webp", "Image")]
    [InlineData(@"C:\a\manual.pdf", "Pdf")]
    [InlineData(@"C:\a\report.docx", "Word")]
    [InlineData(@"C:\a\slides.pptx", "PowerPoint")]
    [InlineData(@"C:\a\data.xlsx", "Excel")]
    [InlineData(@"C:\a\legacy.xls", "Excel")]
    [InlineData(@"C:\a\note.rtf", "Rtf")]
    [InlineData(@"C:\a\pack.zip", "Archive")]
    [InlineData(@"C:\a\pack.7z", "Archive")]
    [InlineData(@"C:\a\setup.exe", "None")]
    [InlineData(@"C:\a\video.mp4", "None")]
    [InlineData(@"C:\a\noext", "ProbeText")]
    [InlineData(@"C:\a\foo.custom", "ProbeText")]
    public void 按扩展名决定怎么预览(string path, string kind) => Assert.Equal(kind, PreviewRules.KindOf(path).ToString());

    [Fact]
    public void 文本嗅探_区分可读文本与二进制()
    {
        Assert.True(PreviewRules.LooksLikeText(Encoding.UTF8.GetBytes("hello 中文\nline 2")));
        Assert.True(PreviewRules.LooksLikeText([]));
        Assert.True(PreviewRules.LooksLikeText([0xFF, 0xFE, 0x41, 0x00]));
        Assert.False(PreviewRules.LooksLikeText([0x4D, 0x5A, 0x90, 0x00])); // MZ
        Assert.False(PreviewRules.LooksLikeText([0x50, 0x4B, 0x03, 0x04, 0x14])); // ZIP
        Assert.False(PreviewRules.LooksLikeText([0x25, 0x50, 0x44, 0x46, 0x2D, 0x31])); // %PDF-
        Assert.False(PreviewRules.LooksLikeText([0x01, 0x02, 0x03, 0x04, 0x05, 0x06])); // 控制字符占比高
    }

    [Fact]
    public void 表格格式化_中英文对齐并带表头分隔线()
    {
        var table = PreviewFormatters.FormatTable([["姓名", "Score"], ["张三", "98"], ["Alice", "100"]]);

        Assert.Contains("─┼─", table);
        Assert.Contains("张三", table);
        Assert.Contains("Alice", table);
    }

    [Fact]
    public void RTF提取_跳过头部组并解码中文()
    {
        var rtf = @"{\rtf1\ansi{\fonttbl{\f0 SimSun;}}Hello \u20013?\u25991?\par Second line}";

        var text = PreviewFormatters.ExtractRtfText(rtf);

        Assert.Contains("Hello 中文", text);
        Assert.Contains("Second line", text);
        Assert.DoesNotContain("SimSun", text);
    }

    [Fact]
    public void 端到端预览_自动嗅探_Word_PPT_Excel_RTF_压缩包与文件夹()
    {
        var dir = Path.Combine(Path.GetTempPath(), "waio-preview-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. 无后缀文本与无后缀二进制
            var plainNoExt = Path.Combine(dir, "myconfig");
            File.WriteAllText(plainNoExt, "key=value\nname=测试");
            var binNoExt = Path.Combine(dir, "rawdata");
            File.WriteAllBytes(binNoExt, [0x4D, 0x5A, 0x00, 0x01, 0x02]);

            var plainPreview = FilePreviewLoader.Load(plainNoExt, isDirectory: false);
            Assert.Equal(PreviewKind.Text, plainPreview.Kind);
            Assert.Contains("name=测试", plainPreview.Text);
            Assert.Equal(PreviewKind.None, FilePreviewLoader.Load(binNoExt, isDirectory: false).Kind);

            // 2. Word (.docx) 含段落、表格与封面图
            var docx = Path.Combine(dir, "sample.docx");
            CreateZip(docx,
            [
                ("word/document.xml",
                    """
                    <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                      <w:body>
                        <w:p><w:r><w:t>项目总结</w:t></w:r></w:p>
                        <w:tbl><w:tr><w:tc><w:p><w:r><w:t>指标</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>数值</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
                      </w:body>
                    </w:document>
                    """),
            ], ("docProps/thumbnail.png", [0x89, 0x50, 0x4E, 0x47, 1, 2]));
            var wordPreview = FilePreviewLoader.Load(docx, isDirectory: false);
            Assert.Equal(PreviewKind.Word, wordPreview.Kind);
            Assert.Contains("项目总结", wordPreview.Text);
            Assert.Contains("指标", wordPreview.Text);
            Assert.NotNull(wordPreview.CoverImage);

            // 3. 加密的 .docx(OLE2 头)给出友好提示
            var encryptedDocx = Path.Combine(dir, "secret.docx");
            File.WriteAllBytes(encryptedDocx, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]);
            var encPreview = FilePreviewLoader.Load(encryptedDocx, isDirectory: false);
            Assert.Equal(PreviewKind.Word, encPreview.Kind);
            Assert.Contains("加密", encPreview.Text);

            // 4. PowerPoint (.pptx) 自然页码排序(slide1 → slide2 → slide10)
            var pptx = Path.Combine(dir, "deck.pptx");
            CreateZip(pptx,
            [
                ("ppt/slides/slide10.xml", """<p:sld xmlns:p="urn:p" xmlns:a="urn:a"><a:p><a:r><a:t>第十页</a:t></a:r></a:p></p:sld>"""),
                ("ppt/slides/slide1.xml", """<p:sld xmlns:p="urn:p" xmlns:a="urn:a"><a:p><a:r><a:t>封面标题</a:t></a:r></a:p></p:sld>"""),
                ("ppt/slides/slide2.xml", """<p:sld xmlns:p="urn:p" xmlns:a="urn:a"><a:p><a:r><a:t>第二页正文</a:t></a:r></a:p></p:sld>"""),
            ]);
            var pptPreview = FilePreviewLoader.Load(pptx, isDirectory: false);
            Assert.Equal(PreviewKind.PowerPoint, pptPreview.Kind);
            Assert.Contains("共 3 页", pptPreview.MetaLine);
            Assert.True(pptPreview.Text!.IndexOf("封面标题", StringComparison.Ordinal) < pptPreview.Text.IndexOf("第二页正文", StringComparison.Ordinal));
            Assert.True(pptPreview.Text.IndexOf("第二页正文", StringComparison.Ordinal) < pptPreview.Text.IndexOf("第十页", StringComparison.Ordinal));

            // 5. Excel (.xlsx) 通过 ExcelDataReader 读取工作表与单元格
            var xlsx = Path.Combine(dir, "sheet.xlsx");
            CreateMinimalXlsx(xlsx);
            var excelPreview = FilePreviewLoader.Load(xlsx, isDirectory: false);
            Assert.Equal(PreviewKind.Excel, excelPreview.Kind);
            Assert.Contains("汇总", excelPreview.MetaLine);
            Assert.Contains("产品", excelPreview.Text);
            Assert.Contains("42", excelPreview.Text);

            // 6. RTF
            var rtfFile = Path.Combine(dir, "memo.rtf");
            File.WriteAllText(rtfFile, @"{\rtf1\ansi Memo \u27979?\u35797?}");
            var rtfPreview = FilePreviewLoader.Load(rtfFile, isDirectory: false);
            Assert.Equal(PreviewKind.Rtf, rtfPreview.Kind);
            Assert.Contains("Memo 测试", rtfPreview.Text);

            // 7. 压缩包 (.zip)
            var zipFile = Path.Combine(dir, "bundle.zip");
            CreateZip(zipFile, [("docs/readme.txt", "hello"), ("src/main.cs", "class A {}")]);
            var zipPreview = FilePreviewLoader.Load(zipFile, isDirectory: false);
            Assert.Equal(PreviewKind.Archive, zipPreview.Kind);
            Assert.Contains("2 个文件", zipPreview.MetaLine);
            Assert.Contains("docs/readme.txt", zipPreview.Text);

            // 8. 文件夹清单
            Directory.CreateDirectory(Path.Combine(dir, "sub_folder"));
            var folderPreview = FilePreviewLoader.Load(dir, isDirectory: true);
            Assert.Equal(PreviewKind.Folder, folderPreview.Kind);
            Assert.Contains("sub_folder/", folderPreview.Text);
            Assert.Contains("sample.docx", folderPreview.Text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void CreateZip(string path, (string Name, string Content)[] textEntries, (string Name, byte[] Bytes)? binaryEntry = null)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in textEntries)
        {
            using var w = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8);
            w.Write(content);
        }

        if (binaryEntry is { } bin)
        {
            using var s = zip.CreateEntry(bin.Name).Open();
            s.Write(bin.Bytes);
        }
    }

    private static void CreateMinimalXlsx(string path) =>
        CreateZip(path,
        [
            ("[Content_Types].xml",
                """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                </Types>
                """),
            ("_rels/.rels",
                """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """),
            ("xl/workbook.xml",
                """
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="汇总" sheetId="1" r:id="rId1"/></sheets>
                </workbook>
                """),
            ("xl/_rels/workbook.xml.rels",
                """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                </Relationships>
                """),
            ("xl/worksheets/sheet1.xml",
                """
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <sheetData>
                    <row r="1"><c r="A1" t="inlineStr"><is><t>产品</t></is></c><c r="B1" t="inlineStr"><is><t>数量</t></is></c></row>
                    <row r="2"><c r="A2" t="inlineStr"><is><t>WAIO</t></is></c><c r="B2"><v>42</v></c></row>
                  </sheetData>
                </worksheet>
                """),
        ]);

    [Fact]
    public void 文本解码_UTF8_带或不带BOM()
    {
        Assert.Equal("你好 abc", PreviewRules.Decode(Encoding.UTF8.GetBytes("你好 abc")));
        Assert.Equal("你好", PreviewRules.Decode([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("你好")]));
    }

    [Fact]
    public void 文本解码_UTF16_按BOM()
    {
        Assert.Equal("中文", PreviewRules.Decode([0xFF, 0xFE, .. Encoding.Unicode.GetBytes("中文")]));
        Assert.Equal("中文", PreviewRules.Decode([0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("中文")]));
    }

    [Fact]
    public void 文本解码_不是UTF8就按GB18030_中文老文件()
    {
        Assert.Equal("中文", PreviewRules.Decode([0xD6, 0xD0, 0xCE, 0xC4]));
    }

    [Fact]
    public void 含NUL的当作二进制_不预览()
    {
        Assert.Null(PreviewRules.Decode([0x4D, 0x5A, 0x00, 0x01]));
    }

    [Fact]
    public void 截断处切开了多字节字符_丢掉半个字_不误判成GB18030()
    {
        var bytes = Encoding.UTF8.GetBytes("中文"); // E4 B8 AD E6 96 87

        Assert.Equal("中", PreviewRules.Decode(bytes.AsSpan(0, 5)));
        Assert.Equal("中", PreviewRules.Decode(bytes.AsSpan(0, 4)));
    }

    [Theory]
    [InlineData(@"C:\Docs\report.pdf", true)]
    [InlineData(@"D:\", true)]
    [InlineData(@"\\server\share\a.pdf", false)]
    [InlineData(@"C:\a\nested.lnk", false)]
    [InlineData("https://example.com", false)]
    [InlineData("", false)]
    public void 快捷方式目标过滤_只允许本机非套娃路径(string target, bool expected) =>
        Assert.Equal(expected, PreviewRules.IsSafeShortcutTarget(target));

    [Theory]
    [InlineData(512L, "512 字节")]
    [InlineData(12_595L, "12.3 KB")]
    [InlineData(5L * 1024 * 1024, "5 MB")]
    public void 文件大小的写法(long bytes, string text) => Assert.Equal(text, PreviewRules.FormatSize(bytes));
}
