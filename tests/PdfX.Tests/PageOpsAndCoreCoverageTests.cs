using System.Buffers.Binary;
using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.Media;
using PdfX.Core.Redaction;
using PdfX.Core.Security;
using PdfX.Core.Syntax;
using PdfX.Layout.Fluent;
using Xunit;

namespace PdfX.Tests;

public sealed class PageOpsAndCoreCoverageTests
{
    private static PdfDocument CreateNumberedDocument(int pageCount)
    {
        var doc = PdfDocument.Create();
        for (int i = 0; i < pageCount; i++)
        {
            doc.AddBlankPage();
            doc.EnsureStandardFont(i, "Helvetica");
            doc.SetPageContentBytes(i, Encoding.Latin1.GetBytes(
                $"q 0 0 0 rg BT /F1 14 Tf 72 720 Td (PAGE-MARKER-{i + 1}) Tj ET Q\n"), compress: false);
        }
        return doc;
    }

    [Fact]
    public void Split_SingleAndMultiPageChunks_PreservesExactPageContents()
    {
        using var src = CreateNumberedDocument(5);

        // Split into 2-page chunks -> [2, 2, 1]
        var chunks = PdfPageOperations.Split(src, pagesPerChunk: 2);
        try
        {
            Assert.Equal(3, chunks.Count);
            Assert.Equal(2, chunks[0].PageCount);
            Assert.Equal(2, chunks[1].PageCount);
            Assert.Equal(1, chunks[2].PageCount);

            // Round-trip save & reopen each chunk
            using var c0 = PdfDocument.Open(chunks[0].ToArray());
            using var c1 = PdfDocument.Open(chunks[1].ToArray());
            using var c2 = PdfDocument.Open(chunks[2].ToArray());

            Assert.Contains("PAGE-MARKER-1", Encoding.Latin1.GetString(c0.GetPageContentBytes(0)));
            Assert.Contains("PAGE-MARKER-2", Encoding.Latin1.GetString(c0.GetPageContentBytes(1)));
            Assert.Contains("PAGE-MARKER-3", Encoding.Latin1.GetString(c1.GetPageContentBytes(0)));
            Assert.Contains("PAGE-MARKER-4", Encoding.Latin1.GetString(c1.GetPageContentBytes(1)));
            Assert.Contains("PAGE-MARKER-5", Encoding.Latin1.GetString(c2.GetPageContentBytes(0)));
        }
        finally
        {
            foreach (var c in chunks) c.Dispose();
        }

        // Split into single-page chunks -> 5 separate 1-page PDFs
        var singles = PdfPageOperations.Split(src, pagesPerChunk: 1);
        try
        {
            Assert.Equal(5, singles.Count);
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal(1, singles[i].PageCount);
                Assert.Contains($"PAGE-MARKER-{i + 1}", Encoding.Latin1.GetString(singles[i].GetPageContentBytes(0)));
            }
        }
        finally
        {
            foreach (var s in singles) s.Dispose();
        }
    }

    [Fact]
    public void Rearrange_Delete_AndDuplicatePages_ProducesIndependentOrderedPages()
    {
        using var src = CreateNumberedDocument(4);

        // 1. Rearrange [3, 1, 0, 2] -> order becomes 4, 2, 1, 3
        using var reordered = PdfPageOperations.ExtractPages(src, [3, 1, 0, 2]);
        using var verifiedOrder = PdfDocument.Open(reordered.ToArray());
        Assert.Equal(4, verifiedOrder.PageCount);
        Assert.Contains("PAGE-MARKER-4", Encoding.Latin1.GetString(verifiedOrder.GetPageContentBytes(0)));
        Assert.Contains("PAGE-MARKER-2", Encoding.Latin1.GetString(verifiedOrder.GetPageContentBytes(1)));
        Assert.Contains("PAGE-MARKER-1", Encoding.Latin1.GetString(verifiedOrder.GetPageContentBytes(2)));
        Assert.Contains("PAGE-MARKER-3", Encoding.Latin1.GetString(verifiedOrder.GetPageContentBytes(3)));

        // 2. Delete pages 2 and 4 by extracting [0, 2]
        using var subset = PdfPageOperations.ExtractPages(src, [0, 2]);
        using var verifiedSubset = PdfDocument.Open(subset.ToArray());
        Assert.Equal(2, verifiedSubset.PageCount);
        Assert.Contains("PAGE-MARKER-1", Encoding.Latin1.GetString(verifiedSubset.GetPageContentBytes(0)));
        Assert.Contains("PAGE-MARKER-3", Encoding.Latin1.GetString(verifiedSubset.GetPageContentBytes(1)));

        // 3. Duplicate page 1 -> [0, 0] must create distinct page objects so rotating copy #2 doesn't affect copy #1
        using var duplicated = PdfPageOperations.ExtractPages(src, [0, 0]);
        PdfPageOperations.RotatePages(duplicated, 90, [1]);
        using var verifiedDup = PdfDocument.Open(duplicated.ToArray());
        var pages = verifiedDup.GetPagesInfo();
        Assert.Equal(2, pages.Count);
        Assert.NotEqual(pages[0].ObjectNumber, pages[1].ObjectNumber);
        Assert.Equal(0, pages[0].Rotation);
        Assert.Equal(90, pages[1].Rotation);
    }

    [Fact]
    public void CropPage_PersistsCropBoxAcrossSaveAndReopen()
    {
        using var doc = CreateNumberedDocument(1);
        PdfPageOperations.CropPage(doc, 0, x: 36, y: 72, width: 500, height: 640);

        using var reopened = PdfDocument.Open(doc.ToArray());
        var pageDict = (PdfDictionary)reopened.Resolve(reopened.GetPageRefs()[0])!;
        var cropBox = reopened.Resolve(pageDict["CropBox"]) as PdfArray;

        static double Num(PdfObject o) => o switch
        {
            PdfReal r => r.Value,
            PdfInt i => i.Value,
            _ => throw new InvalidOperationException($"Unexpected PDF number token: {o.GetType().Name}")
        };

        Assert.NotNull(cropBox);
        Assert.Equal(4, cropBox!.Count);
        Assert.Equal(36, Num(cropBox[0]), 3);
        Assert.Equal(72, Num(cropBox[1]), 3);
        Assert.Equal(536, Num(cropBox[2]), 3);
        Assert.Equal(712, Num(cropBox[3]), 3);
    }

    [Fact]
    public void InternalLinks_RewrittenOnKeep_AndPrunedWhenTargetPageExcluded()
    {
        using var src = CreateNumberedDocument(3);
        var pageRefs = src.GetPageRefs();
        var page0 = (PdfDictionary)src.Resolve(pageRefs[0])!;

        // Add two /Link annotations on page 0: one pointing to page 1 (kept), one pointing to page 2 (dropped in subset)
        var linkToP1 = new PdfDictionary();
        linkToP1.SetName("Type", "Annot");
        linkToP1.SetName("Subtype", "Link");
        linkToP1["Rect"] = new PdfArray(new PdfReal(72), new PdfReal(650), new PdfReal(180), new PdfReal(670));
        linkToP1["Dest"] = new PdfArray(pageRefs[1], new PdfName("Fit"));

        var linkToP2 = new PdfDictionary();
        linkToP2.SetName("Type", "Annot");
        linkToP2.SetName("Subtype", "Link");
        linkToP2["Rect"] = new PdfArray(new PdfReal(72), new PdfReal(620), new PdfReal(180), new PdfReal(640));
        var goTo = new PdfDictionary();
        goTo.SetName("S", "GoTo");
        goTo["D"] = new PdfArray(pageRefs[2], new PdfName("Fit"));
        linkToP2["A"] = goTo;

        page0["Annots"] = new PdfArray(src.AddObject(linkToP1), src.AddObject(linkToP2));

        // Extract pages [0, 1] -> link to page 1 should survive & point to new page 1 ref; link to excluded page 2 must be pruned
        using var extracted = PdfPageOperations.ExtractPages(src, [0, 1]);
        using var verified = PdfDocument.Open(extracted.ToArray());

        var newPageRefs = verified.GetPageRefs();
        var newP0 = (PdfDictionary)verified.Resolve(newPageRefs[0])!;
        var annots = verified.Resolve(newP0["Annots"]) as PdfArray;

        Assert.NotNull(annots);
        Assert.Single(annots!.Items);
        var survivingAnnot = (PdfDictionary)verified.Resolve(annots[0])!;
        var survivingDest = (PdfArray)verified.Resolve(survivingAnnot["Dest"])!;
        Assert.Equal(newPageRefs[1].ObjectNumber, ((PdfIndirectRef)survivingDest[0]).ObjectNumber);
    }

    [Fact]
    public void RegionBoxRedaction_ExcisesOnlyTextInsideCoordinates()
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage();
        doc.EnsureStandardFont(0, "Helvetica");
        string stream = """
            q 0 0 0 rg BT /F1 12 Tf 72 700 Td (CONFIDENTIAL SALARY: $250,000) Tj ET Q
            q 0 0 0 rg BT /F1 12 Tf 72 500 Td (PUBLIC DEPARTMENT: ENGINEERING) Tj ET Q
            """;
        doc.SetPageContentBytes(0, Encoding.Latin1.GetBytes(stream), compress: false);

        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Regions = [new RedactionBox(PageIndex: 0, X: 68, Y: 695, Width: 260, Height: 22)],
            ScrubMetadata = true,
            ReplacementLabel = "[BOX-REDACTED]"
        });

        Assert.Equal(1, report.TextRunsRemoved);
        Assert.Equal(1, report.RegionsExcised);

        using var verified = PdfDocument.Open(doc.ToArray());
        string content = Encoding.Latin1.GetString(verified.GetPageContentBytes(0));
        Assert.DoesNotContain("250,000", content);
        Assert.Contains("[BOX-REDACTED]", content);
        Assert.Contains("PUBLIC DEPARTMENT: ENGINEERING", content);
    }

    [Fact]
    public void SecurityHandler_Rc4128_RoundTripAndRejectsWrongPassword()
    {
        using var doc = DocumentBuilder.Create(d => d
            .Meta("RC4 Test", "SecOps")
            .Heading("RC4-128 Protected Payload")
            .Paragraph("Legacy compatible encrypted content.")).GenerateDocument();

        PdfSecurityHandler.EncryptDocument(doc, "rc4-user", "rc4-owner", useAes128: false);
        byte[] encBytes = doc.ToArray();

        using var locked = PdfDocument.Open(encBytes);
        var sec = PdfSecurityHandler.InspectSecurity(locked);
        Assert.True(sec.IsEncrypted);
        Assert.Equal("RC4-128", sec.CipherName);
        Assert.Equal(3, sec.Revision);

        Assert.False(PdfSecurityHandler.TryUnlock(locked, "invalid-password"));
        Assert.True(PdfSecurityHandler.TryUnlock(locked, "rc4-user"));
        Assert.False(PdfSecurityHandler.InspectSecurity(locked).IsEncrypted);
        Assert.Contains("Legacy compatible encrypted content.", Encoding.Latin1.GetString(locked.GetPageContentBytes(0)));
    }

    [Fact]
    public void ImageEncoder_And_TrueTypeSubsetter_ParseValidHeaders()
    {
        // Minimal valid JPEG SOI + SOF0 (width=320, height=240, 3 components RGB) + EOI
        byte[] minimalJpeg =
        [
            0xFF, 0xD8,                               // SOI
            0xFF, 0xC0, 0x00, 0x11,                   // SOF0 marker + length 17
            0x08,                                     // 8-bit precision
            0x00, 0xF0,                               // height = 240
            0x01, 0x40,                               // width = 320
            0x03,                                     // 3 components (RGB)
            0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00,
            0xFF, 0xD9                                // EOI
        ];

        using var doc = PdfDocument.Create();
        var embedded = ImageEncoder.EmbedJpeg(doc, minimalJpeg, "ImLogo");
        Assert.Equal(320, embedded.Width);
        Assert.Equal(240, embedded.Height);
        Assert.Equal("ImLogo", embedded.ResourceName);

        var stm = (PdfStream)doc.Resolve(embedded.XObjectRef)!;
        Assert.Equal("Image", stm.Dictionary.GetName("Subtype"));
        Assert.Equal("DeviceRGB", stm.Dictionary.GetName("ColorSpace"));
        Assert.Equal("DCTDecode", stm.Dictionary.GetName("Filter"));

        Assert.Throws<InvalidDataException>(() => ImageEncoder.EmbedJpeg(doc, [0x00, 0x01, 0x02, 0x03]));

        // Minimal synthetic TrueType sfnt with 'head' (unitsPerEm=2048) and 'hhea' (ascender=1854, descender=-434)
        byte[] ttf = new byte[128];
        BinaryPrimitives.WriteUInt32BigEndian(ttf.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(ttf.AsSpan(4, 2), 2); // numTables = 2

        // Table dir entry 0: 'head' at offset 48, length 24
        Encoding.ASCII.GetBytes("head", ttf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32BigEndian(ttf.AsSpan(20, 4), 48);
        BinaryPrimitives.WriteUInt32BigEndian(ttf.AsSpan(24, 4), 24);
        BinaryPrimitives.WriteUInt16BigEndian(ttf.AsSpan(48 + 18, 2), 2048);

        // Table dir entry 1: 'hhea' at offset 80, length 36
        Encoding.ASCII.GetBytes("hhea", ttf.AsSpan(28, 4));
        BinaryPrimitives.WriteUInt32BigEndian(ttf.AsSpan(36, 4), 80);
        BinaryPrimitives.WriteUInt32BigEndian(ttf.AsSpan(40, 4), 36);
        BinaryPrimitives.WriteInt16BigEndian(ttf.AsSpan(80 + 4, 2), 1854);
        BinaryPrimitives.WriteInt16BigEndian(ttf.AsSpan(80 + 6, 2), -434);

        var metrics = TrueTypeSubsetter.ParseMetrics(ttf, "CustomSans");
        Assert.Equal("CustomSans", metrics.PostScriptName);
        Assert.Equal((ushort)2048, metrics.UnitsPerEm);
        Assert.Equal((short)1854, metrics.Ascender);
        Assert.Equal((short)-434, metrics.Descender);
        Assert.True(metrics.MeasureText("Hello PdfX", 12) > 0);
    }
}
