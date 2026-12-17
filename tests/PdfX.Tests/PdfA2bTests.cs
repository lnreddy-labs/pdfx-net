using System.Buffers.Binary;
using System.Text;
using PdfX.Core.Color;
using PdfX.Core.Document;
using PdfX.Core.IO;
using PdfX.Core.Security;
using PdfX.Core.Syntax;
using Xunit;

namespace PdfX.Tests;

public sealed class PdfA2bTests
{
    [Fact]
    public void SrgbIccProfile_HasValidHeaderSignatureAndRequiredTags()
    {
        byte[] icc = SrgbIccProfile.CreateBytes();

        Assert.True(icc.Length >= 256);
        Assert.Equal(0, icc.Length % 4);
        Assert.True(SrgbIccProfile.TryValidateHeader(icc, out int components, out string? error), error);
        Assert.Equal(3, components);

        // Verify header fields
        uint declaredSize = BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(0, 4));
        Assert.Equal((uint)icc.Length, declaredSize);
        Assert.Equal(2, icc[8]); // ICC v2
        Assert.Equal("mntr", Encoding.ASCII.GetString(icc, 12, 4));
        Assert.Equal("RGB ", Encoding.ASCII.GetString(icc, 16, 4));
        Assert.Equal("XYZ ", Encoding.ASCII.GetString(icc, 20, 4));
        Assert.Equal("acsp", Encoding.ASCII.GetString(icc, 36, 4));

        // Verify all 9 required tags are present
        uint tagCount = BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(128, 4));
        Assert.Equal(9u, tagCount);

        var tags = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < (int)tagCount; i++)
        {
            int off = 132 + i * 12;
            tags.Add(Encoding.ASCII.GetString(icc, off, 4));
        }

        string[] required = ["desc", "cprt", "wtpt", "rXYZ", "gXYZ", "bXYZ", "rTRC", "gTRC", "bTRC"];
        foreach (string tag in required)
            Assert.Contains(tag, tags);
    }

    [Fact]
    public void Apply_WritesOutputIntent_SyncedXmpAndInfo_FileId_AndPassesValidator()
    {
        using var doc = CreateCleanPdfA2bDocument();
        var result = PdfA2bValidator.Validate(doc);
        Assert.True(result.IsCompliant, string.Join("\n", result.Violations));
        Assert.Empty(result.Violations);

        // Save, verify binary header + /ID + round-trip reopen + revalidate
        byte[] pdfBytes = doc.ToArray(new PdfSaveOptions { Version = "1.7" });
        Assert.StartsWith("%PDF-1.7\n", Encoding.ASCII.GetString(pdfBytes, 0, 9));
        Assert.Equal((byte)'%', pdfBytes[9]);
        Assert.True(pdfBytes[10] >= 0x80 && pdfBytes[11] >= 0x80 && pdfBytes[12] >= 0x80 && pdfBytes[13] >= 0x80);

        // Export sample for veraPDF CI when requested via environment variable
        string? exportPath = Environment.GetEnvironmentVariable("PDFX_EXPORT_PDFA_SAMPLE");
        if (!string.IsNullOrWhiteSpace(exportPath))
        {
            string? dir = Path.GetDirectoryName(exportPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(exportPath, pdfBytes);
        }

        using var reopened = PdfDocument.Open(pdfBytes);
        var reopenedResult = PdfA2bValidator.Validate(reopened);
        Assert.True(reopenedResult.IsCompliant, string.Join("\n", reopenedResult.Violations));

        // Check /OutputIntents
        var intents = reopened.Resolve(reopened.Catalog!["OutputIntents"]) as PdfArray;
        Assert.NotNull(intents);
        Assert.Single(intents!.Items);
        var intent = reopened.Resolve(intents[0]) as PdfDictionary;
        Assert.Equal("GTS_PDFA1", intent!.GetName("S"));
        var iccStream = reopened.Resolve(intent["DestOutputProfile"]) as PdfStream;
        Assert.NotNull(iccStream);
        Assert.Equal(3, iccStream!.Dictionary.GetInt("N"));
        Assert.True(SrgbIccProfile.TryValidateHeader(iccStream.GetDecodedBytes(), out int n, out _));
        Assert.Equal(3, n);

        // Check /ID
        var idArr = reopened.Trailer["ID"] as PdfArray;
        Assert.NotNull(idArr);
        Assert.Equal(2, idArr!.Count);
        Assert.Equal(((PdfString)idArr[0]).Bytes.Length, ((PdfString)idArr[1]).Bytes.Length);
        Assert.Equal(16, ((PdfString)idArr[0]).Bytes.Length);

        // Check /Info & XMP sync
        var info = reopened.Resolve(reopened.Trailer["Info"]) as PdfDictionary;
        Assert.NotNull(info);
        Assert.Equal("PDF/A-2b Compliance Specimen", info!.GetString("Title"));
        Assert.Equal("PdfX Test Suite", info.GetString("Author"));
        Assert.StartsWith("D:20260115123045Z", info.GetString("CreationDate"));

        var metaStream = reopened.Resolve(reopened.Catalog["Metadata"]) as PdfStream;
        Assert.NotNull(metaStream);
        Assert.False(metaStream!.Dictionary.ContainsKey("Filter"));
        string xmp = Encoding.UTF8.GetString(metaStream.GetDecodedBytes());
        Assert.Contains("<pdfaid:part>2</pdfaid:part>", xmp);
        Assert.Contains("<pdfaid:conformance>B</pdfaid:conformance>", xmp);
        Assert.Contains("<xmp:CreateDate>2026-01-15T12:30:45Z</xmp:CreateDate>", xmp);
    }

    [Fact]
    public void Validator_FlagsEncryption()
    {
        using var doc = CreateCleanPdfA2bDocument();
        PdfSecurityHandler.EncryptDocument(doc, "user", "owner", useAes128: true);

        var result = PdfA2bValidator.Validate(doc);
        Assert.False(result.IsCompliant);
        Assert.Contains(result.Violations, v => v.RuleId == "PDFA-2B-6.1.12");
    }

    [Fact]
    public void Validator_FlagsNonEmbeddedFonts()
    {
        using var doc = CreateCleanPdfA2bDocument();
        // Add a page with default Standard-14 unembedded Helvetica font
        doc.AddBlankPage();

        var result = PdfA2bValidator.Validate(doc);
        Assert.False(result.IsCompliant);
        Assert.Contains(result.Violations, v => v.RuleId == "PDFA-2B-6.2.11.4" && v.Message.Contains("Helvetica"));
    }

    [Fact]
    public void Validator_FlagsJavaScriptAndLaunchActions()
    {
        using var doc = CreateCleanPdfA2bDocument();

        var jsAction = new PdfDictionary();
        jsAction.SetName("Type", "Action");
        jsAction.SetName("S", "JavaScript");
        jsAction.SetString("JS", "app.alert('nope');");
        doc.Catalog!["OpenAction"] = doc.AddObject(jsAction);

        var launchAction = new PdfDictionary();
        launchAction.SetName("Type", "Action");
        launchAction.SetName("S", "Launch");
        launchAction.SetString("F", "calc.exe");
        doc.AddObject(launchAction);

        var result = PdfA2bValidator.Validate(doc);
        Assert.False(result.IsCompliant);
        Assert.True(result.Violations.Count(v => v.RuleId == "PDFA-2B-6.5.1") >= 2);
    }

    [Fact]
    public void Validator_FlagsLzwFilter_InfoXmpMismatch_MissingId_NonPdfAEmbeddedFile_AndAnnotationIssues()
    {
        using var doc = CreateCleanPdfA2bDocument();

        // 1. LZW stream
        var lzwDict = new PdfDictionary();
        lzwDict.SetName("Filter", "LZWDecode");
        doc.AddObject(new PdfStream(lzwDict, [0x80, 0x01]));

        // 2. /Info mismatch with XMP
        var info = (PdfDictionary)doc.Resolve(doc.Trailer["Info"])!;
        info.SetString("Title", "Tampered Title");

        // 3. Remove /ID
        doc.Trailer.Remove("ID");

        // 4. Non-PDF/A embedded file
        doc.AddAttachment("notes.txt", Encoding.UTF8.GetBytes("plain text"), "text/plain");

        // 5. Annotation lacking Print flag and /AP
        var annot = new PdfDictionary();
        annot.SetName("Type", "Annot");
        annot.SetName("Subtype", "Text");
        annot["Rect"] = new PdfArray(new PdfReal(10), new PdfReal(10), new PdfReal(40), new PdfReal(40));
        annot.SetInt("F", 0); // Missing Print (4)
        var pageDict = (PdfDictionary)doc.Resolve(doc.GetPageRefs()[0])!;
        pageDict["Annots"] = new PdfArray(doc.AddObject(annot));

        var result = PdfA2bValidator.Validate(doc);
        Assert.False(result.IsCompliant);
        Assert.Contains(result.Violations, v => v.RuleId == "PDFA-2B-6.1.10");
        Assert.Contains(result.Violations, v => v.RuleId == "PDFA-2B-6.6.2.3");
        Assert.Contains(result.Violations, v => v.RuleId == "PDFA-2B-6.1.3");
        Assert.Contains(result.Violations, v => v.RuleId == "PDFA-2B-6.8");
        Assert.Contains(result.Violations, v => v.RuleId == "PDFA-2B-6.3.1");
        Assert.Contains(result.Violations, v => v.RuleId == "PDFA-2B-6.3.3");
    }

    [Fact]
    public void Validator_FlagsTransparencyGroupWithoutBlendingColorSpaceWhenNoOutputIntent()
    {
        using var doc = CreateCleanPdfA2bDocument();
        doc.Catalog!.Remove("OutputIntents");

        var pageDict = (PdfDictionary)doc.Resolve(doc.GetPageRefs()[0])!;
        var group = new PdfDictionary();
        group.SetName("Type", "Group");
        group.SetName("S", "Transparency");
        // Intentionally omit /CS
        pageDict["Group"] = group;

        var result = PdfA2bValidator.Validate(doc);
        Assert.False(result.IsCompliant);
        Assert.Contains(result.Violations, v => v.RuleId == "PDFA-2B-6.2.4");
        Assert.Contains(result.Violations, v => v.RuleId == "PDFA-2B-6.2.10");
    }

    [Fact]
    public void PdfWriter_EnsureFileIdOption_WritesValidIdWhenMissing()
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage();
        Assert.Null(doc.Trailer["ID"]);

        byte[] bytes = doc.ToArray(new PdfSaveOptions { EnsureFileId = true });
        using var reopened = PdfDocument.Open(bytes);
        var idArr = reopened.Trailer["ID"] as PdfArray;
        Assert.NotNull(idArr);
        Assert.Equal(2, idArr!.Count);
        Assert.Equal(16, ((PdfString)idArr[0]).Bytes.Length);
        Assert.Equal(16, ((PdfString)idArr[1]).Bytes.Length);
    }

    private static PdfDocument CreateCleanPdfA2bDocument()
    {
        var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage(595.28, 841.89);

        // Remove unused unembedded Standard-14 fonts from /Resources so the vector-only page has zero unembedded fonts
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;
        pageDict["Resources"] = new PdfDictionary();
        doc.SetPageContentBytes(
            0,
            Encoding.ASCII.GetBytes("q\n0.12 0.25 0.55 rg\n72 720 451 48 re f\n0.92 0.94 0.98 rg\n72 640 451 64 re f\nQ\n"),
            compress: true);

        var timestamp = new DateTimeOffset(2026, 1, 15, 12, 30, 45, TimeSpan.Zero);
        PdfA2bProfile.Apply(doc, new PdfA2bOptions
        {
            Title = "PDF/A-2b Compliance Specimen",
            Author = "PdfX Test Suite",
            Subject = "Automated PDF/A-2b compliance verification",
            Keywords = "PDF/A-2b, sRGB, ICC, XMP",
            Creator = "PdfX",
            Producer = "PdfX NetWasm Engine 0.7",
            CreateDate = timestamp,
            ModifyDate = timestamp,
            MetadataDate = timestamp
        });

        return doc;
    }
}
