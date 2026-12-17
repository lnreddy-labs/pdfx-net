using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Redaction;
using PdfX.Core.Syntax;
using PdfX.Core.Text;
using Xunit;

namespace PdfX.Tests;

public sealed class TextDecodingTests
{
    [Fact]
    public void Type0_IdentityH_ToUnicodeCMap_DecodesBfChar_BfRange_Array_SurrogatePairs_AndWidths()
    {
        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;

        // Build a ToUnicode CMap with:
        // - 2-byte codespace range <0000> <FFFF>
        // - beginbfchar: 0x0001 -> 'f'+'i' ligature, 0x0002 -> U+1F600 (surrogate pair D83D DE00)
        // - beginbfrange scalar: 0x0010..0x0012 -> 'A','B','C'
        // - beginbfrange array:  0x0020..0x0022 -> 'X','Y','Z'
        string cmapText = """
            /CIDInit /ProcSet findresource begin
            12 dict begin
            begincmap
            1 begincodespacerange
            <0000> <FFFF>
            endcodespacerange
            2 beginbfchar
            <0001> <00660069>
            <0002> <D83DDE00>
            endbfchar
            2 beginbfrange
            <0010> <0012> <0041>
            <0020> <0022> [<0058> <0059> <005A>]
            endbfrange
            endcmap
            """;

        var wArray = new PdfArray(
            new PdfInt(1), new PdfArray(new PdfInt(500), new PdfInt(1000)), // CID 1=500, CID 2=1000
            new PdfInt(0x0010), new PdfInt(0x0012), new PdfInt(600)        // CID 0x10..0x12 = 600
                                                                           // CID 0x20..0x22 -> /DW = 750
        );

        AttachType0Font(doc, pageDict, "F0", cmapText, defaultWidth: 750, wArray: wArray);

        // Emit: CID 0x0010, 0x0011, 0x0012 ('ABC'), 0x0001 ('fi'), 0x0002 ('😀'), 0x0020, 0x0021, 0x0022 ('XYZ')
        string content = "BT /F0 10 Tf 72 700 Td <00100011001200010002002000210022> Tj ET";
        doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes(content), compress: false);

        var runs = doc.ExtractPageTextRuns(0);
        Assert.Single(runs);
        var run = runs[0];
        Assert.Equal("ABCfi\U0001F600XYZ", run.Text);
        Assert.True(run.IsCompositeFont);
        Assert.Equal(72.0, run.X, precision: 2);

        // Expected width at 10pt:
        // (600 + 600 + 600 + 500 + 1000 + 750 + 750 + 750) / 1000 * 10 = 5550 / 1000 * 10 = 55.5 pt
        Assert.Equal(55.5, run.Width, precision: 2);
        Assert.Equal("ABCfi\U0001F600XYZ", doc.ExtractPageText(0));
    }

    [Fact]
    public void SimpleFont_Differences_And_Encodings_DecodeAglAndUnicodeGlyphNames()
    {
        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;
        var resources = (PdfDictionary)doc.Resolve(pageDict["Resources"])!;
        var fonts = (PdfDictionary)doc.Resolve(resources["Font"])!;

        // Custom /Differences font
        var diffArray = new PdfArray(
            new PdfInt(128),
            new PdfName("Euro"),
            new PdfName("bullet"),
            new PdfName("uni03A9"),
            new PdfName("u1F680"),
            new PdfName("fi"));

        var encDict = new PdfDictionary();
        encDict.SetName("Type", "Encoding");
        encDict.SetName("BaseEncoding", "WinAnsiEncoding");
        encDict["Differences"] = diffArray;

        var customFont = new PdfDictionary();
        customFont.SetName("Type", "Font");
        customFont.SetName("Subtype", "Type1");
        customFont.SetName("BaseFont", "Helvetica");
        customFont["Encoding"] = doc.AddObject(encDict);
        fonts["Fdiff"] = doc.AddObject(customFont);

        // MacRomanEncoding font
        var macFont = new PdfDictionary();
        macFont.SetName("Type", "Font");
        macFont.SetName("Subtype", "Type1");
        macFont.SetName("BaseFont", "Times-Roman");
        macFont.SetName("Encoding", "MacRomanEncoding");
        fonts["Fmac"] = doc.AddObject(macFont);

        // StandardEncoding font
        var stdFont = new PdfDictionary();
        stdFont.SetName("Type", "Font");
        stdFont.SetName("Subtype", "Type1");
        stdFont.SetName("BaseFont", "Courier");
        stdFont.SetName("Encoding", "StandardEncoding");
        fonts["Fstd"] = doc.AddObject(stdFont);

        string content = """
            BT
            /Fdiff 12 Tf 50 700 Td <8081828384> Tj
            /Fmac 12 Tf 0 -20 Td <80A5> Tj
            /Fstd 12 Tf 0 -20 Td <27AE> Tj
            ET
            """;
        doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes(content), compress: false);

        var runs = doc.ExtractPageTextRuns(0);
        Assert.Equal(3, runs.Count);
        Assert.Equal("\u20AC\u2022\u03A9\U0001F680fi", runs[0].Text);
        Assert.Equal("\u00C4\u2022", runs[1].Text); // MacRoman 0x80=Ä, 0xA5=•
        Assert.Equal("\u2019\uFB01", runs[2].Text); // StandardEncoding 0x27=’, 0xAE=ﬁ

        // Courier 12pt: 2 chars * 600/1000 * 12 = 14.4 pt
        Assert.Equal(14.4, runs[2].Width, precision: 2);
    }

    [Fact]
    public void CtmScaledText_And_CtmScaledDarkRect_ProduceAccurateDeviceBBoxes_AndDetectLeak()
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage();

        // Scale by 2x and translate by (50, 100); text at local (10, 20) -> device (70, 140), effective font size 20pt
        // Dark box in scaled space: local (8, 16, 120, 14) -> device (66, 132, 240, 28)
        string content = """
            q
            2 0 0 2 50 100 cm
            BT /F3 10 Tf 10 20 Td (TOP SECRET) Tj ET
            0 0 0 rg 8 16 120 14 re f
            Q
            """;
        doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes(content), compress: false);

        var interpreted = PdfTextInterpreter.InterpretPage(doc, 0);
        Assert.Single(interpreted.TextRuns);
        var run = interpreted.TextRuns[0];
        Assert.Equal("TOP SECRET", run.Text);
        Assert.Equal(70.0, run.X, precision: 2);
        // Courier 10pt * 2x scale = 20pt effective; 10 chars * 600/1000 * 10 * 2 = 120 pt
        Assert.Equal(120.0, run.Width, precision: 2);
        Assert.Equal(20.0, run.EffectiveFontSize, precision: 2);

        Assert.Single(interpreted.DarkRects);
        var rect = interpreted.DarkRects[0];
        Assert.Equal(66.0, rect.X, precision: 2);
        Assert.Equal(132.0, rect.Y, precision: 2);
        Assert.Equal(240.0, rect.Width, precision: 2);
        Assert.Equal(28.0, rect.Height, precision: 2);

        var audit = PdfRedactor.AuditFakeRedactions(doc);
        Assert.True(audit.HasVulnerabilities);
        Assert.Single(audit.Findings);
        Assert.Equal("TOP SECRET", audit.Findings[0].LeakedText);
    }

    [Fact]
    public void FormXObject_Text_RecursesWithMatrixAndOwnResources()
    {
        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;
        var pageResources = (PdfDictionary)doc.Resolve(pageDict["Resources"])!;

        // Build Form XObject with its own /Resources font (/FormFont = Courier) and /Matrix [1 0 0 1 100 200]
        var formFont = new PdfDictionary();
        formFont.SetName("Type", "Font");
        formFont.SetName("Subtype", "Type1");
        formFont.SetName("BaseFont", "Courier");
        var formFonts = new PdfDictionary();
        formFonts["FormFont"] = doc.AddObject(formFont);

        var formResources = new PdfDictionary();
        formResources["Font"] = formFonts;

        var formDict = new PdfDictionary();
        formDict.SetName("Type", "XObject");
        formDict.SetName("Subtype", "Form");
        formDict["BBox"] = new PdfArray(new PdfReal(0), new PdfReal(0), new PdfReal(300), new PdfReal(100));
        formDict["Matrix"] = new PdfArray(
            new PdfReal(1), new PdfReal(0), new PdfReal(0), new PdfReal(1),
            new PdfReal(100), new PdfReal(200));
        formDict["Resources"] = formResources;

        var formStream = new PdfStream(formDict, Array.Empty<byte>());
        formStream.SetUncompressedBytes(
            Encoding.ASCII.GetBytes("BT /FormFont 10 Tf 15 25 Td (Form Secret: 555-01-9999) Tj ET"),
            compress: false);

        var xobjects = new PdfDictionary();
        xobjects["Fm1"] = doc.AddObject(formStream);
        pageResources["XObject"] = xobjects;

        doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes("q /Fm1 Do Q"), compress: false);

        var runs = doc.ExtractPageTextRuns(0);
        Assert.Single(runs);
        Assert.Equal("Form Secret: 555-01-9999", runs[0].Text);
        Assert.True(runs[0].FromFormXObject);
        Assert.Equal(115.0, runs[0].X, precision: 2); // 100 + 15
        Assert.InRange(runs[0].Y, 220.0, 226.0);      // 200 + 25 + descent

        // True redaction should also excise matching text inside the Form XObject
        var redactReport = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = [@"\b\d{3}-\d{2}-\d{4}\b"],
            ScrubMetadata = true
        });
        Assert.Equal(1, redactReport.TextRunsRemoved);
        Assert.DoesNotContain("555-01-9999", doc.ExtractPageText(0));
    }

    [Fact]
    public void FakeRedactionBox_OverCidType0Text_DetectedAndSafelyExcised()
    {
        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;

        // Map CIDs 0x0001..0x0010 to "SSN: 987-65-4321"
        const string secret = "SSN: 987-65-4321";
        var cmapSb = new StringBuilder();
        cmapSb.AppendLine("/CIDInit /ProcSet findresource begin 12 dict begin begincmap");
        cmapSb.AppendLine("1 begincodespacerange <0000> <FFFF> endcodespacerange");
        cmapSb.AppendLine($"{secret.Length} beginbfchar");
        var hexSb = new StringBuilder();
        for (int i = 0; i < secret.Length; i++)
        {
            int cid = i + 1;
            cmapSb.AppendLine($"<{cid:X4}> <{(int)secret[i]:X4}>");
            hexSb.Append($"{cid:X4}");
        }
        cmapSb.AppendLine("endbfchar endcmap");

        AttachType0Font(doc, pageDict, "F0", cmapSb.ToString(), defaultWidth: 600, wArray: null);

        // Draw CID text at (72, 650), size 12pt (width = 16 * 600/1000 * 12 = 115.2pt)
        // Paint opaque black rectangle covering it
        string leakyStream = $"""
            q BT /F0 12 Tf 72 650 Td <{hexSb}> Tj ET Q
            q 0 0 0 rg 70 645 125 18 re f Q
            """;
        doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes(leakyStream), compress: false);

        // 1. Audit must catch the fake redaction over Type0/CID text
        var auditBefore = PdfRedactor.AuditFakeRedactions(doc);
        Assert.True(auditBefore.HasVulnerabilities);
        Assert.Single(auditBefore.Findings);
        Assert.Equal(secret, auditBefore.Findings[0].LeakedText);

        // 2. True redaction must excise the CID bytes safely without emitting Latin1 under /F0
        var redactReport = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = [@"\b\d{3}-\d{2}-\d{4}\b"],
            ReplacementLabel = "[REDACTED]",
            DrawBlackoutBar = true
        });
        Assert.Equal(1, redactReport.TextRunsRemoved);

        byte[] saved = doc.ToArray();
        using var reopened = PdfDocument.Open(saved);

        string rawAfter = Encoding.Latin1.GetString(reopened.GetPageContentBytes(0));
        Assert.DoesNotContain(hexSb.ToString(), rawAfter, StringComparison.OrdinalIgnoreCase);

        // Verify replacement label was emitted using a Helvetica font (not the Type0 /F0 font)
        Assert.Contains("/F1 12 Tf ([REDACTED]) Tj /F0 12 Tf", rawAfter);

        // Re-audit must report zero vulnerabilities and extracted text must not leak the SSN
        var auditAfter = PdfRedactor.AuditFakeRedactions(reopened);
        Assert.False(auditAfter.HasVulnerabilities);
        Assert.DoesNotContain("987-65-4321", reopened.ExtractPageText(0));
    }

    [Fact]
    public void AuditFakeRedactions_WarnsOnPagesContainingImageXObjects()
    {
        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;
        var resources = (PdfDictionary)doc.Resolve(pageDict["Resources"])!;

        var imgDict = new PdfDictionary();
        imgDict.SetName("Type", "XObject");
        imgDict.SetName("Subtype", "Image");
        imgDict.SetInt("Width", 1);
        imgDict.SetInt("Height", 1);
        imgDict.SetName("ColorSpace", "DeviceRGB");
        imgDict.SetInt("BitsPerComponent", 8);
        var imgStream = new PdfStream(imgDict, [0xFF, 0x00, 0x00]);
        imgStream.Dictionary.SetInt("Length", 3);

        var xobjects = new PdfDictionary();
        xobjects["Im1"] = doc.AddObject(imgStream);
        resources["XObject"] = xobjects;

        doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes("q 100 0 0 100 50 500 cm /Im1 Do Q"), compress: false);

        var audit = PdfRedactor.AuditFakeRedactions(doc);
        Assert.False(audit.HasVulnerabilities);
        Assert.Contains(0, audit.PagesWithImages);
        Assert.NotEmpty(audit.Warnings);
        Assert.Contains("image XObject", audit.Warnings[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TextStateOperators_Tc_Tw_Tz_TL_Quote_And_TJ_DecodeAndPositionAccurately()
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage();

        string content = """
            BT
            /F1 12 Tf
            14 TL
            1 Tc
            2 Tw
            100 Tz
            72 700 Td
            [(Hel) -10 (lo ) 5 (World)] TJ
            (Second Line) '
            0 0 (Third Line) "
            ET
            """;
        doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes(content), compress: false);

        var runs = doc.ExtractPageTextRuns(0);
        Assert.Equal(3, runs.Count);
        Assert.Equal("Hello World", runs[0].Text);
        Assert.Equal("Second Line", runs[1].Text);
        Assert.Equal("Third Line", runs[2].Text);

        // Leading is 14pt -> each subsequent line moves down by 14pt
        Assert.Equal(14.0, runs[0].Y - runs[1].Y, precision: 2);
        Assert.Equal(14.0, runs[1].Y - runs[2].Y, precision: 2);

        string extracted = doc.ExtractPageText(0);
        Assert.Equal("Hello World\nSecond Line\nThird Line", extracted);
    }

    [Fact]
    public void ToUnicodeCMap_HandlesMixed1ByteAnd2ByteCodespaceRanges()
    {
        string cmapText = """
            2 begincodespacerange
            <00> <7F>
            <8140> <9FFC>
            endcodespacerange
            2 beginbfchar
            <41> <0041>
            <8140> <3000>
            endbfchar
            """;
        var cmap = ToUnicodeCMap.Parse(Encoding.ASCII.GetBytes(cmapText));
        string decoded = cmap.DecodeBytes([0x41, 0x81, 0x40, 0x41]);
        Assert.Equal("A\u3000A", decoded);
    }

    private static void AttachType0Font(
        PdfDocument doc,
        PdfDictionary pageDict,
        string alias,
        string toUnicodeCMap,
        double defaultWidth,
        PdfArray? wArray)
    {
        var resources = (PdfDictionary)doc.Resolve(pageDict["Resources"])!;
        var fonts = (PdfDictionary)doc.Resolve(resources["Font"])!;

        var cidFont = new PdfDictionary();
        cidFont.SetName("Type", "Font");
        cidFont.SetName("Subtype", "CIDFontType2");
        cidFont.SetName("BaseFont", "ABCDEF+CustomCID");
        cidFont.SetReal("DW", defaultWidth);
        if (wArray is not null)
            cidFont["W"] = wArray;

        var cidSystemInfo = new PdfDictionary();
        cidSystemInfo.SetString("Registry", "Adobe");
        cidSystemInfo.SetString("Ordering", "Identity");
        cidSystemInfo.SetInt("Supplement", 0);
        cidFont["CIDSystemInfo"] = cidSystemInfo;
        var cidFontRef = doc.AddObject(cidFont);

        var toUniStream = new PdfStream(new PdfDictionary(), Array.Empty<byte>());
        toUniStream.SetUncompressedBytes(Encoding.ASCII.GetBytes(toUnicodeCMap), compress: false);
        var toUniRef = doc.AddObject(toUniStream);

        var type0 = new PdfDictionary();
        type0.SetName("Type", "Font");
        type0.SetName("Subtype", "Type0");
        type0.SetName("BaseFont", "ABCDEF+CustomCID");
        type0.SetName("Encoding", "Identity-H");
        type0["DescendantFonts"] = new PdfArray(cidFontRef);
        type0["ToUnicode"] = toUniRef;

        fonts[alias] = doc.AddObject(type0);
    }
}
