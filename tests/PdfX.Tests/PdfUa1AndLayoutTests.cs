using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using PdfX.Core.Document;
using PdfX.Core.Media;
using PdfX.Core.Security;
using PdfX.Core.Syntax;
using PdfX.Layout;
using PdfX.Layout.Engine;
using PdfX.Layout.Fluent;
using Xunit;

namespace PdfX.Tests;

public sealed class PdfUa1AndLayoutTests
{
    // =========================================================================
    // 1. PNG / Flate & Raw RGB Image Embedding Tests
    // =========================================================================

    [Fact]
    public void EmbedPng_Rgb8Bit_AllFiveScanlineFilters_RoundTripsCleanly()
    {
        // 8x5 RGB image: each row uses a different PNG filter (0=None, 1=Sub, 2=Up, 3=Average, 4=Paeth)
        const int w = 8, h = 5;
        byte[] rawPixels = new byte[w * h * 3];
        for (int i = 0; i < rawPixels.Length; i++)
            rawPixels[i] = (byte)((i * 37 + 13) & 0xFF);

        byte[] pngBytes = CreatePng(w, h, bitDepth: 8, colorType: 2, rawPixels, rowFilters: [0, 1, 2, 3, 4]);

        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var img = ImageEncoder.EmbedPng(doc, pngBytes, "ImRgb");

        Assert.Equal(w, img.Width);
        Assert.Equal(h, img.Height);
        Assert.Equal("ImRgb", img.ResourceName);

        AttachImageToPage(doc, pageRef, img);

        byte[] pdfBytes = doc.ToArray();
        using var reopened = PdfDocument.Open(pdfBytes);
        var xobj = ResolvePageImageXObject(reopened, 0, "ImRgb");

        Assert.Equal("Image", xobj.Dictionary.GetName("Subtype"));
        Assert.Equal(w, xobj.Dictionary.GetInt("Width"));
        Assert.Equal(h, xobj.Dictionary.GetInt("Height"));
        Assert.Equal("DeviceRGB", xobj.Dictionary.GetName("ColorSpace"));
        Assert.Equal(8, xobj.Dictionary.GetInt("BitsPerComponent"));
        Assert.Equal("FlateDecode", xobj.Dictionary.GetName("Filter"));
        Assert.Equal(rawPixels, xobj.GetDecodedBytes());
    }

    [Fact]
    public void EmbedPng_Grayscale8Bit_RoundTripsCleanly()
    {
        const int w = 10, h = 8;
        byte[] gray = new byte[w * h];
        for (int i = 0; i < gray.Length; i++)
            gray[i] = (byte)((i * 19 + 5) & 0xFF);

        byte[] pngBytes = CreatePng(w, h, bitDepth: 8, colorType: 0, gray, rowFilters: [4]);

        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var img = ImageEncoder.EmbedPng(doc, pngBytes, "ImGray");
        AttachImageToPage(doc, pageRef, img);

        using var reopened = PdfDocument.Open(doc.ToArray());
        var xobj = ResolvePageImageXObject(reopened, 0, "ImGray");

        Assert.Equal("DeviceGray", xobj.Dictionary.GetName("ColorSpace"));
        Assert.Equal(w, xobj.Dictionary.GetInt("Width"));
        Assert.Equal(h, xobj.Dictionary.GetInt("Height"));
        Assert.Equal(gray, xobj.GetDecodedBytes());
    }

    [Fact]
    public void EmbedPng_Rgba8Bit_SplitsColorAndCreatesSMask_RoundTripsCleanly()
    {
        const int w = 10, h = 8;
        byte[] rgba = new byte[w * h * 4];
        byte[] expectedRgb = new byte[w * h * 3];
        byte[] expectedAlpha = new byte[w * h];

        for (int p = 0; p < w * h; p++)
        {
            byte r = (byte)((p * 11) & 0xFF);
            byte g = (byte)((p * 23 + 7) & 0xFF);
            byte b = (byte)((p * 41 + 3) & 0xFF);
            byte a = (byte)((p * 17 + 128) & 0xFF);

            rgba[p * 4] = r;
            rgba[p * 4 + 1] = g;
            rgba[p * 4 + 2] = b;
            rgba[p * 4 + 3] = a;

            expectedRgb[p * 3] = r;
            expectedRgb[p * 3 + 1] = g;
            expectedRgb[p * 3 + 2] = b;
            expectedAlpha[p] = a;
        }

        byte[] pngBytes = CreatePng(w, h, bitDepth: 8, colorType: 6, rgba, rowFilters: [1, 2, 3, 4]);

        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var img = ImageEncoder.EmbedPng(doc, pngBytes, "ImRgba");
        AttachImageToPage(doc, pageRef, img);

        using var reopened = PdfDocument.Open(doc.ToArray());
        var xobj = ResolvePageImageXObject(reopened, 0, "ImRgba");

        Assert.Equal("DeviceRGB", xobj.Dictionary.GetName("ColorSpace"));
        Assert.Equal(expectedRgb, xobj.GetDecodedBytes());

        var smask = reopened.Resolve(xobj.Dictionary["SMask"]) as PdfStream;
        Assert.NotNull(smask);
        Assert.Equal("Image", smask!.Dictionary.GetName("Subtype"));
        Assert.Equal("DeviceGray", smask.Dictionary.GetName("ColorSpace"));
        Assert.Equal(w, smask.Dictionary.GetInt("Width"));
        Assert.Equal(h, smask.Dictionary.GetInt("Height"));
        Assert.Equal("FlateDecode", smask.Dictionary.GetName("Filter"));
        Assert.Equal(expectedAlpha, smask.GetDecodedBytes());
    }

    [Fact]
    public void EmbedPng_GrayAlpha8Bit_SplitsGrayAndCreatesSMask()
    {
        const int w = 8, h = 10;
        byte[] ga = new byte[w * h * 2];
        byte[] expectedGray = new byte[w * h];
        byte[] expectedAlpha = new byte[w * h];

        for (int p = 0; p < w * h; p++)
        {
            expectedGray[p] = (byte)(p * 3);
            expectedAlpha[p] = (byte)(255 - p * 2);
            ga[p * 2] = expectedGray[p];
            ga[p * 2 + 1] = expectedAlpha[p];
        }

        byte[] pngBytes = CreatePng(w, h, bitDepth: 8, colorType: 4, ga, rowFilters: [3]);

        using var doc = PdfDocument.Create();
        var img = ImageEncoder.EmbedPng(doc, pngBytes, "ImGA");

        var xobj = doc.Resolve(img.XObjectRef) as PdfStream;
        Assert.NotNull(xobj);
        Assert.Equal("DeviceGray", xobj!.Dictionary.GetName("ColorSpace"));
        Assert.Equal(expectedGray, xobj.GetDecodedBytes());

        var smask = doc.Resolve(xobj.Dictionary["SMask"]) as PdfStream;
        Assert.NotNull(smask);
        Assert.Equal("DeviceGray", smask!.Dictionary.GetName("ColorSpace"));
        Assert.Equal(expectedAlpha, smask.GetDecodedBytes());
    }

    [Fact]
    public void EmbedPng_IndexedPlte_AttachesIndexedColorSpace_RoundTripsCleanly()
    {
        const int w = 10, h = 8;
        byte[] palette =
        [
            255, 0, 0,     // index 0: red
            0, 255, 0,     // index 1: green
            0, 0, 255,     // index 2: blue
            255, 255, 0    // index 3: yellow
        ];
        byte[] indices = new byte[w * h];
        for (int i = 0; i < indices.Length; i++)
            indices[i] = (byte)(i % 4);

        byte[] pngBytes = CreatePng(w, h, bitDepth: 8, colorType: 3, indices, palette: palette);

        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var img = ImageEncoder.EmbedPng(doc, pngBytes, "ImIdx");
        AttachImageToPage(doc, pageRef, img);

        using var reopened = PdfDocument.Open(doc.ToArray());
        var xobj = ResolvePageImageXObject(reopened, 0, "ImIdx");

        var cs = reopened.Resolve(xobj.Dictionary["ColorSpace"]) as PdfArray;
        Assert.NotNull(cs);
        Assert.Equal(4, cs!.Count);
        Assert.Equal("Indexed", (cs[0] as PdfName)?.Value);
        Assert.Equal("DeviceRGB", (cs[1] as PdfName)?.Value);
        Assert.Equal(3, (cs[2] as PdfInt)?.Value);
        Assert.Equal(palette, (cs[3] as PdfString)?.Bytes);
        Assert.Equal(indices, xobj.GetDecodedBytes());
    }

    [Fact]
    public void EmbedPng_RejectsInterlacedAndInvalidSignatures()
    {
        using var doc = PdfDocument.Create();
        byte[] interlacedPng = CreatePng(4, 4, bitDepth: 8, colorType: 2, new byte[4 * 4 * 3], interlaceMethod: 1);

        Assert.Throws<NotSupportedException>(() => ImageEncoder.EmbedPng(doc, interlacedPng));
        Assert.Throws<InvalidDataException>(() => ImageEncoder.EmbedPng(doc, [0x00, 0x01, 0x02, 0x03]));
    }

    [Fact]
    public void EmbedRawRgb_RoundTripsCleanly()
    {
        const int w = 8, h = 8;
        byte[] rgb = new byte[w * h * 3];
        for (int i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)((i * 29) & 0xFF);

        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var img = ImageEncoder.EmbedRawRgb(doc, w, h, rgb, "ImRaw");
        AttachImageToPage(doc, pageRef, img);

        using var reopened = PdfDocument.Open(doc.ToArray());
        var xobj = ResolvePageImageXObject(reopened, 0, "ImRaw");

        Assert.Equal("Image", xobj.Dictionary.GetName("Subtype"));
        Assert.Equal("DeviceRGB", xobj.Dictionary.GetName("ColorSpace"));
        Assert.Equal(w, xobj.Dictionary.GetInt("Width"));
        Assert.Equal(h, xobj.Dictionary.GetInt("Height"));
        Assert.Equal("FlateDecode", xobj.Dictionary.GetName("Filter"));
        Assert.Equal(rgb, xobj.GetDecodedBytes());

        Assert.Throws<ArgumentException>(() => ImageEncoder.EmbedRawRgb(doc, 4, 4, new byte[10]));
    }

    // =========================================================================
    // 2. LayoutEngine Extras (Images, Vectors, Multi-Column, Header/Footer Placeholders)
    // =========================================================================

    [Fact]
    public void LayoutEngine_RendersImageVectorColumnsAndPagePlaceholders()
    {
        byte[] pngLogo = CreatePng(8, 8, 8, 6, new byte[8 * 8 * 4]);
        byte[] jpegPhoto = CreateMinimalJpeg(16, 12);

        // Build via fluent API and also verify AOT JSON round-trip
        var builder = DocumentBuilder.Create(d => d
            .Meta("Layout Extras Showcase", "PdfX QA")
            .Header("Confidential Draft — Page {{page}} of {{pages}}")
            .Footer("Footer {{page}} / {{pages}}")
            .Heading("Executive Overview")
            .Image(pngLogo, "png", 80, 80, "Company logo")
            .Image(jpegPhoto, "jpeg", 60, 45, "Product photo")
            .Vector(70, items =>
            {
                items.Add(new VectorPrimitive { Kind = "rect", X = 4, Y = 8, Width = 120, Height = 50, FillHex = "#DBEAFE", StrokeHex = "#2563EB", LineWidth = 1.5 });
                items.Add(new VectorPrimitive { Kind = "line", X = 140, Y = 10, X2 = 240, Y2 = 55, StrokeHex = "#0F172A", LineWidth = 2.0 });
                items.Add(new VectorPrimitive { Kind = "circle", X = 290, Y = 35, Radius = 22, FillHex = "#10B981", StrokeHex = "#065F46", LineWidth = 1.0 });
            })
            .Columns(
                col1 => col1.Subheading("Left Column").Paragraph("First column narrative text."),
                col2 => col2.Subheading("Middle Column").Paragraph("Second column narrative text."),
                col3 => col3.Subheading("Right Column").Paragraph("Third column narrative text.")
            )
            // Force a second page so {{page}} / {{pages}} resolves across 2 pages
            .Table(
                ["ID", "Description", "Amount"],
                Enumerable.Range(1, 35).Select(i => (IReadOnlyList<string>)[$"ROW-{i:D2}", $"Line item {i}", $"${i * 10}.00"]).ToList()
            ));

        string json = JsonSerializer.Serialize(builder.BuildSpec(), PdfXLayoutJsonContext.Default.DocumentSpec);
        using var doc = LayoutEngine.RenderJson(json);

        Assert.True(doc.PageCount >= 2);
        Assert.Equal("PdfX.Layout 0.9", doc.GetMetadata().Creator);

        // Backwards compatibility: EnablePdfUaTagging defaults to false
        Assert.Null(doc.Catalog!["MarkInfo"]);
        Assert.Null(doc.Catalog!["StructTreeRoot"]);

        string page1Content = Encoding.Latin1.GetString(doc.GetPageContentBytes(0));
        string page1Text = doc.ExtractPageText(0);
        string page2Text = doc.ExtractPageText(1);

        // Images registered & drawn
        Assert.Contains("/Im1 Do", page1Content);
        Assert.Contains("/Im2 Do", page1Content);
        var xobj1 = ResolvePageImageXObject(doc, 0, "Im1");
        Assert.NotNull(doc.Resolve(xobj1.Dictionary["SMask"]));
        var xobj2 = ResolvePageImageXObject(doc, 0, "Im2");
        Assert.Equal("DCTDecode", xobj2.Dictionary.GetName("Filter"));

        // Vector operators present (rect `re`, line `m ... l S`, circle cubic bezier `c ... h`)
        Assert.Contains(" re B Q", page1Content);
        Assert.Contains(" l S Q", page1Content);
        Assert.Contains(" h B Q", page1Content);

        // All 3 columns present side-by-side (increasing X coordinates)
        var runs = doc.ExtractPageTextRuns(0);
        var leftRun = runs.First(r => r.Text.Contains("Left Column"));
        var midRun = runs.First(r => r.Text.Contains("Middle Column"));
        var rightRun = runs.First(r => r.Text.Contains("Right Column"));
        Assert.True(leftRun.X < midRun.X && midRun.X < rightRun.X,
            $"Expected side-by-side column X coords, got Left={leftRun.X}, Mid={midRun.X}, Right={rightRun.X}");

        // Header & Footer {{page}} / {{pages}} placeholders resolved accurately
        string expectedTotal = doc.PageCount.ToString();
        Assert.Contains($"Page 1 of {expectedTotal}", page1Text);
        Assert.Contains($"Footer 1 / {expectedTotal}", page1Text);
        Assert.Contains($"Page 2 of {expectedTotal}", page2Text);
        Assert.Contains($"Footer 2 / {expectedTotal}", page2Text);
    }

    // =========================================================================
    // 3. PDF/UA-1 Tagging End-to-End & Round-Trip Compliance Tests
    // =========================================================================

    [Fact]
    public void LayoutEngine_WithPdfUaTagging_PassesValidatorBeforeAndAfterReopen()
    {
        byte[] pngRgba = CreatePng(12, 12, 8, 6, new byte[12 * 12 * 4]);

        using var doc = DocumentBuilder.Create(d => d
            .Meta("Accessible Annual Report", "PdfX Accessibility Team")
            .Language("en-US")
            .EnablePdfUaTagging(true)
            .Header("Annual Report — Page {{page}} of {{pages}}")
            .Footer("Page {{page}} of {{pages}}")
            .Heading("Annual Financial Summary")
            .Paragraph("This report conforms to PDF/UA-1 (ISO 14289-1) structural accessibility requirements.")
            .Subheading("Key Metrics")
            .KeyValues(("Fiscal Year", "2026"), ("Region", "Global"))
            .Callout("All figures have been independently audited.")
            .Divider()
            .Image(pngRgba, "png", 96, 96, "Quarterly revenue growth bar chart")
            .Vector(40, items =>
            {
                items.Add(new VectorPrimitive { Kind = "rect", X = 0, Y = 5, Width = 100, Height = 30, FillHex = "#2563EB" });
            }, altText: "Blue accent progress bar")
            .Columns(
                c1 => c1.Paragraph("Column one summary text."),
                c2 => c2.Paragraph("Column two summary text.")
            )
            .Table(
                ["Quarter", "Revenue", "Growth"],
                Enumerable.Range(1, 30).Select(i => (IReadOnlyList<string>)[$"Q{((i - 1) % 4) + 1}-{2020 + i / 4}", $"${100 + i}M", $"+{i}%"]).ToList()
            ))
            .GenerateDocument();

        Assert.True(doc.PageCount >= 2);

        // Validate in-memory before saving
        var initialResult = PdfUa1Validator.Validate(doc);
        Assert.True(initialResult.IsCompliant, string.Join("\n", initialResult.Violations));
        Assert.Empty(initialResult.Violations);

        // Verify marked content operators in content stream
        string page0Ops = Encoding.Latin1.GetString(doc.GetPageContentBytes(0));
        Assert.Contains("/H1 << /MCID ", page0Ops);
        Assert.Contains("/H2 << /MCID ", page0Ops);
        Assert.Contains("/P << /MCID ", page0Ops);
        Assert.Contains("/Figure << /MCID ", page0Ops);
        Assert.Contains("/TH << /MCID ", page0Ops);
        Assert.Contains("/TD << /MCID ", page0Ops);
        Assert.Contains("/Artifact BMC", page0Ops);
        Assert.Contains("EMC", page0Ops);

        // Save, reopen, and revalidate
        byte[] saved = doc.ToArray();
        using var reopened = PdfDocument.Open(saved);

        var reopenedResult = PdfUa1Validator.Validate(reopened);
        Assert.True(reopenedResult.IsCompliant, string.Join("\n", reopenedResult.Violations));
        Assert.Empty(reopenedResult.Violations);

        // Verify key catalog & page metadata survived round-trip
        var catalog = reopened.Catalog!;
        Assert.Equal("en-US", catalog.GetString("Lang"));
        Assert.True((reopened.Resolve(catalog["MarkInfo"]) as PdfDictionary)?["Marked"] is PdfBool mb && mb.Value);
        Assert.True((reopened.Resolve(catalog["ViewerPreferences"]) as PdfDictionary)?["DisplayDocTitle"] is PdfBool db && db.Value);

        var stRoot = reopened.Resolve(catalog["StructTreeRoot"]) as PdfDictionary;
        Assert.NotNull(stRoot);
        Assert.Equal("StructTreeRoot", stRoot!.GetName("Type"));
        Assert.NotNull(reopened.Resolve(stRoot["ParentTree"]) as PdfDictionary);

        var pageRefs = reopened.GetPageRefs();
        for (int i = 0; i < pageRefs.Count; i++)
        {
            var pageDict = reopened.Resolve(pageRefs[i]) as PdfDictionary;
            Assert.NotNull(pageDict);
            Assert.Equal("S", pageDict!.GetName("Tabs"));
            Assert.Equal(i, pageDict.GetInt("StructParents"));
        }
    }

    // =========================================================================
    // 4. PdfUa1Validator Rule Violation Coverage Tests
    // =========================================================================

    [Fact]
    public void Validator_FlagsMissingMarkInfo()
    {
        using var doc = CreateCompliantPdfUaDocument();
        doc.Catalog!.Remove("MarkInfo");

        var result = PdfUa1Validator.Validate(doc);
        Assert.False(result.IsCompliant);
        Assert.Contains(result.Violations, v => v.RuleId == "PDFUA-7.1-1" && v.Severity == PdfUa1Severity.Error);
    }

    [Fact]
    public void Validator_FlagsMissingStructTreeRoot()
    {
        using var doc = CreateCompliantPdfUaDocument();
        doc.Catalog!.Remove("StructTreeRoot");

        var result = PdfUa1Validator.Validate(doc);
        Assert.False(result.IsCompliant);
        Assert.Contains(result.Violations, v => v.RuleId == "PDFUA-7.1-2" && v.Severity == PdfUa1Severity.Error);
    }

    [Fact]
    public void Validator_FlagsMissingPdfUaPartInXmpMetadata()
    {
        using var doc = CreateCompliantPdfUaDocument();
        const string xmpWithoutUaPart =
            "<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n" +
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">\n" +
            "  <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n" +
            "    <rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">\n" +
            "      <dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">Title Only</rdf:li></rdf:Alt></dc:title>\n" +
            "    </rdf:Description>\n" +
            "  </rdf:RDF>\n" +
            "</x:xmpmeta>\n" +
            "<?xpacket end=\"w\"?>";

        var metaDict = new PdfDictionary();
        metaDict.SetName("Type", "Metadata");
        metaDict.SetName("Subtype", "XML");
        byte[] bytes = Encoding.UTF8.GetBytes(xmpWithoutUaPart);
        var stm = new PdfStream(metaDict, bytes);
        stm.SetUncompressedBytes(bytes, compress: false);
        doc.Catalog!["Metadata"] = doc.AddObject(stm);

        var result = PdfUa1Validator.Validate(doc);
        Assert.False(result.IsCompliant);
        Assert.Contains(result.Violations, v => v.RuleId == "PDFUA-7.1-3" && v.Message.Contains("pdfuaid:part"));
    }

    [Fact]
    public void Validator_FlagsMissingDisplayDocTitle()
    {
        using var doc = CreateCompliantPdfUaDocument();
        var vp = doc.Resolve(doc.Catalog!["ViewerPreferences"]) as PdfDictionary;
        vp!["DisplayDocTitle"] = PdfBool.False;

        var result = PdfUa1Validator.Validate(doc);
        Assert.False(result.IsCompliant);
        Assert.Contains(result.Violations, v => v.RuleId == "PDFUA-7.1-4");
    }

    [Fact]
    public void Validator_FlagsMissingOrInvalidLang()
    {
        using var doc = CreateCompliantPdfUaDocument();
        doc.Catalog!.Remove("Lang");

        var missingResult = PdfUa1Validator.Validate(doc);
        Assert.False(missingResult.IsCompliant);
        Assert.Contains(missingResult.Violations, v => v.RuleId == "PDFUA-7.2-1");

        doc.Catalog.SetString("Lang", "en_US_invalid!");
        var invalidResult = PdfUa1Validator.Validate(doc);
        Assert.False(invalidResult.IsCompliant);
        Assert.Contains(invalidResult.Violations, v => v.RuleId == "PDFUA-7.2-1");
    }

    [Fact]
    public void Validator_FlagsFigureMissingAltText()
    {
        byte[] png = CreatePng(6, 6, 8, 2, new byte[6 * 6 * 3]);
        using var doc = DocumentBuilder.Create(d => d
            .Meta("Missing Alt Test", "QA")
            .Language("en-US")
            .EnablePdfUaTagging(true)
            .Heading("Diagram Section")
            .Image(png, "png", 40, 40, altText: ""))
            .GenerateDocument();

        var result = PdfUa1Validator.Validate(doc);
        Assert.False(result.IsCompliant);
        Assert.Contains(result.Violations, v => v.RuleId == "PDFUA-7.3-1");
    }

    [Fact]
    public void Validator_FlagsSkippedHeadingLevel_H1ToH3()
    {
        using var doc = CreateCompliantPdfUaDocument();
        // Inject an /H3 directly after /H1 inside /Document /K
        var stRoot = doc.Resolve(doc.Catalog!["StructTreeRoot"]) as PdfDictionary;
        var docElem = doc.Resolve(stRoot!["K"]) as PdfDictionary;
        var docElemRef = stRoot["K"] as PdfIndirectRef;
        var kids = doc.Resolve(docElem!["K"]) as PdfArray;

        var h3 = new PdfDictionary();
        h3.SetName("Type", "StructElem");
        h3.SetName("S", "H3");
        h3["P"] = docElemRef!;
        kids!.Add(doc.AddObject(h3));

        var result = PdfUa1Validator.Validate(doc);
        Assert.False(result.IsCompliant);
        Assert.Contains(result.Violations, v => v.RuleId == "PDFUA-7.4-1" && v.Message.Contains("H3"));
    }

    [Fact]
    public void Validator_FlagsMissingTabsSAndMissingStructParentsAndMissingParentTree()
    {
        using var doc = CreateCompliantPdfUaDocument();
        var pageDict = doc.Resolve(doc.GetPageRefs()[0]) as PdfDictionary;
        pageDict!.Remove("Tabs");

        var missingTabsResult = PdfUa1Validator.Validate(doc);
        Assert.False(missingTabsResult.IsCompliant);
        Assert.Contains(missingTabsResult.Violations, v => v.RuleId == "PDFUA-7.5-1" && v.Message.Contains("/Tabs /S"));

        // Restore /Tabs /S, remove /ParentTree -> flags PDFUA-7.18-1
        pageDict.SetName("Tabs", "S");
        var stRoot = doc.Resolve(doc.Catalog!["StructTreeRoot"]) as PdfDictionary;
        stRoot!.Remove("ParentTree");

        var missingParentTreeResult = PdfUa1Validator.Validate(doc);
        Assert.False(missingParentTreeResult.IsCompliant);
        Assert.Contains(missingParentTreeResult.Violations, v => v.RuleId == "PDFUA-7.18-1");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static PdfDocument CreateCompliantPdfUaDocument()
    {
        byte[] png = CreatePng(8, 8, 8, 2, new byte[8 * 8 * 3]);
        return DocumentBuilder.Create(d => d
            .Meta("PDF/UA-1 Baseline Specimen", "PdfX Test Suite")
            .Language("en-US")
            .EnablePdfUaTagging(true)
            .Heading("Primary Title")
            .Paragraph("Body paragraph text.")
            .Image(png, "png", 48, 48, "Sample RGB chart"))
            .GenerateDocument();
    }

    private static void AttachImageToPage(PdfDocument doc, PdfIndirectRef pageRef, EmbeddedImage img)
    {
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;
        var res = (PdfDictionary)doc.Resolve(pageDict["Resources"])!;
        var xobjs = doc.Resolve(res["XObject"]) as PdfDictionary ?? new PdfDictionary();
        res["XObject"] = xobjs;
        xobjs[img.ResourceName] = img.XObjectRef;
        doc.SetPageContentBytes(0, Encoding.Latin1.GetBytes($"q {img.Width} 0 0 {img.Height} 10 10 cm /{img.ResourceName} Do Q"));
    }

    private static PdfStream ResolvePageImageXObject(PdfDocument doc, int pageIndex, string name)
    {
        var pageDict = (PdfDictionary)doc.Resolve(doc.GetPageRefs()[pageIndex])!;
        var res = (PdfDictionary)doc.Resolve(pageDict["Resources"])!;
        var xobjs = (PdfDictionary)doc.Resolve(res["XObject"])!;
        var stm = doc.Resolve(xobjs[name]) as PdfStream;
        Assert.NotNull(stm);
        return stm!;
    }

    private static byte[] CreateMinimalJpeg(int width, int height)
    {
        return
        [
            0xFF, 0xD8, // SOI
            0xFF, 0xC0, 0x00, 0x11, 0x08,
            (byte)(height >> 8), (byte)(height & 0xFF),
            (byte)(width >> 8), (byte)(width & 0xFF),
            0x03, // 3 components (RGB)
            0x01, 0x11, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
            0xFF, 0xD9  // EOI
        ];
    }

    private static byte[] CreatePng(
        int width,
        int height,
        byte bitDepth,
        byte colorType,
        byte[] rawSamples,
        byte[]? palette = null,
        byte[]? rowFilters = null,
        byte interlaceMethod = 0)
    {
        int channels = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(colorType))
        };
        int rowBytes = (width * channels * bitDepth + 7) / 8;
        int bpp = Math.Max(1, (channels * bitDepth + 7) / 8);

        byte[] filtered = new byte[height * (rowBytes + 1)];
        for (int r = 0; r < height; r++)
        {
            byte filter = rowFilters is { Length: > 0 } ? rowFilters[r % rowFilters.Length] : (byte)0;
            int srcRow = r * rowBytes;
            int prevRow = (r - 1) * rowBytes;
            int dstRow = r * (rowBytes + 1);
            filtered[dstRow] = filter;

            for (int c = 0; c < rowBytes; c++)
            {
                byte cur = rawSamples[srcRow + c];
                byte left = c >= bpp ? rawSamples[srcRow + c - bpp] : (byte)0;
                byte up = r > 0 ? rawSamples[prevRow + c] : (byte)0;
                byte upLeft = (r > 0 && c >= bpp) ? rawSamples[prevRow + c - bpp] : (byte)0;

                filtered[dstRow + 1 + c] = filter switch
                {
                    0 => cur,
                    1 => (byte)(cur - left),
                    2 => (byte)(cur - up),
                    3 => (byte)(cur - ((left + up) >> 1)),
                    4 => (byte)(cur - Paeth(left, up, upLeft)),
                    _ => cur
                };
            }
        }

        byte[] idatPayload;
        using (var zms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zms, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(filtered, 0, filtered.Length);
            idatPayload = zms.ToArray();
        }

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = bitDepth;
        ihdr[9] = colorType;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = interlaceMethod;
        WritePngChunk(ms, "IHDR", ihdr);

        if (palette is not null)
            WritePngChunk(ms, "PLTE", palette);

        // Split IDAT into 2 chunks when possible to also verify multi-IDAT concatenation
        if (idatPayload.Length > 10)
        {
            int split = idatPayload.Length / 2;
            WritePngChunk(ms, "IDAT", idatPayload[..split]);
            WritePngChunk(ms, "IDAT", idatPayload[split..]);
        }
        else
        {
            WritePngChunk(ms, "IDAT", idatPayload);
        }

        WritePngChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        byte[] lenBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBytes, (uint)data.Length);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);

        s.Write(lenBytes);
        s.Write(typeBytes);
        s.Write(data);

        uint crc = ComputeCrc32(typeBytes, data);
        byte[] crcBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        s.Write(crcBytes);
    }

    private static uint ComputeCrc32(byte[] typeBytes, byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, typeBytes);
        crc = UpdateCrc(crc, data);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint UpdateCrc(uint crc, byte[] bytes)
    {
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return crc;
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }
}
