using System.Text;
using PdfX.Cli;
using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.Forms;
using PdfX.Core.IO;
using PdfX.Core.Redaction;
using PdfX.Core.Security;
using PdfX.Core.Syntax;
using PdfX.Layout.Fluent;
using Xunit;

namespace PdfX.Tests;

public sealed class Phase2UpgradeTests
{
    [Fact]
    public void IncrementalSave_PreservesOriginalBytesIntact_AndAppendsPrevXRef()
    {
        byte[] original = DocumentBuilder.Create(d => d
            .Meta("Signed Contract", "Legal")
            .Heading("Original Terms")
            .Paragraph("Original bytes must remain untouched.")).GeneratePdfBytes();

        using var opened = PdfDocument.Open(original);
        Assert.True(opened.CanIncrementalSave);

        PdfPageOperations.RotatePages(opened, 90, [0]);
        var save = opened.SaveDetailed(new PdfSaveOptions { Incremental = true });

        Assert.True(save.UsedIncrementalSave);
        Assert.Equal(original.Length, save.PreservedOriginalBytes);
        Assert.True(save.AppendedBytes > 0);
        Assert.True(save.Bytes.AsSpan(0, original.Length).SequenceEqual(original));
        Assert.Contains("/Prev ", Encoding.ASCII.GetString(save.Bytes, original.Length, save.Bytes.Length - original.Length));

        // Reopen incremental file and verify edit took effect
        using var reopened = PdfDocument.Open(save.Bytes);
        Assert.Equal(90, reopened.GetPagesInfo()[0].Rotation);
    }

    [Fact]
    public void IncrementalSave_FallsBackToFullRewrite_WhenDamagedGenerationsDetected()
    {
        byte[] original = DocumentBuilder.Create(d => d.Heading("Damaged XRef Test")).GeneratePdfBytes();
        using var opened = PdfDocument.Open(original);
        opened.HasDamagedXRefGenerations = true;

        PdfPageOperations.RotatePages(opened, 180, [0]);
        var save = opened.SaveDetailed(new PdfSaveOptions { Incremental = true, AutoFallbackOnDamagedXRef = true });

        Assert.False(save.UsedIncrementalSave);
        using var verified = PdfDocument.Open(save.Bytes);
        Assert.Equal(180, verified.GetPagesInfo()[0].Rotation);
    }

    [Fact]
    public void FakeRedactionAuditor_CatchesBlackBoxOverText_AndClearsAfterTrueRedaction()
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage();
        // Simulate a classic "fake redaction": text drawn at (72, 700), then black rectangle painted over it
        string leakyStream = """
            q 0 0 0 rg BT /F1 12 Tf 72 700 Td (Secret SSN: 123-45-6789) Tj ET Q
            q 0 0 0 rg 70 696 190 18 re f Q
            """;
        doc.SetPageContentBytes(0, Encoding.Latin1.GetBytes(leakyStream), compress: false);

        var auditBefore = PdfRedactor.AuditFakeRedactions(doc);
        Assert.True(auditBefore.HasVulnerabilities);
        Assert.Single(auditBefore.Findings);
        Assert.Contains("123-45-6789", auditBefore.Findings[0].LeakedText);

        // Now run true redaction and re-audit
        var redactReport = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = [@"\b\d{3}-\d{2}-\d{4}\b"],
            ScrubMetadata = true
        });
        Assert.Equal(1, redactReport.TextRunsRemoved);

        var auditAfter = PdfRedactor.AuditFakeRedactions(doc);
        Assert.False(auditAfter.HasVulnerabilities);
        Assert.Empty(auditAfter.Findings);
    }

    [Fact]
    public void LosslessMerge_PreservesNestedBookmarks_AcroForms_Layers_AndAttachments()
    {
        using var doc1 = DocumentBuilder.Create(d => d.Meta("Financial Packet").Heading("Doc 1")).GenerateDocument();
        PdfAcroForm.AddTextField(doc1, 0, "ClientName", 72, 650, 200, 22, "Acme");
        doc1.AddLayer("Watermark Layer", visibleByDefault: true);
        doc1.AddAttachment("audit.csv", Encoding.UTF8.GetBytes("id,status\n1,ok\n"), "text/csv");

        using var doc2 = DocumentBuilder.Create(d => d.Meta("Appendix B").Heading("Doc 2")).GenerateDocument();
        PdfAcroForm.AddTextField(doc2, 0, "ClientName", 72, 650, 200, 22, "Beta"); // Intentional collision!
        doc2.AddLayer("CAD Grid Layer", visibleByDefault: false);

        using var merged = PdfPageOperations.Merge([doc1, doc2], new MergeOptions
        {
            DocumentNames = ["Financial Packet", "Appendix B"]
        });

        byte[] bytes = merged.ToArray();
        using var verified = PdfDocument.Open(bytes);

        Assert.Equal(2, verified.PageCount);
        Assert.Contains("Financial Packet", verified.ListBookmarkTitles());
        Assert.Contains("Appendix B", verified.ListBookmarkTitles());

        var fields = PdfAcroForm.ListFields(verified);
        Assert.Equal(2, fields.Count);
        Assert.Contains(fields, f => f.Name == "ClientName");
        Assert.Contains(fields, f => f.Name == "Doc2_ClientName");

        var layers = verified.ListLayerNames();
        Assert.Contains("Watermark Layer", layers);
        Assert.Contains("CAD Grid Layer", layers);

        var attachments = verified.ListAttachmentNames();
        Assert.Contains("audit.csv", attachments);
    }

    [Fact]
    public void FontAuditor_And_SecurityHandler_RoundTripAes128()
    {
        using var doc = DocumentBuilder.Create(d => d
            .Meta("Protected Memo", "SecOps")
            .Heading("Encrypted Payload")
            .Paragraph("Top secret financial metrics.")).GenerateDocument();

        var fonts = PdfFontAuditor.AuditFonts(doc);
        Assert.NotEmpty(fonts);
        Assert.Contains(fonts, f => f.BaseFont == "Helvetica-Bold" && f.IsStandard14);

        // Encrypt with AES-128
        PdfSecurityHandler.EncryptDocument(doc, "open-sesame", "owner-key", useAes128: true);
        byte[] encBytes = doc.ToArray();

        using var locked = PdfDocument.Open(encBytes);
        var sec = PdfSecurityHandler.InspectSecurity(locked);
        Assert.True(sec.IsEncrypted);
        Assert.Equal("AES-128", sec.CipherName);
        Assert.Equal(4, sec.Revision);

        Assert.False(PdfSecurityHandler.TryUnlock(locked, "wrong-password"));
        Assert.True(PdfSecurityHandler.TryUnlock(locked, "open-sesame"));
        Assert.False(PdfSecurityHandler.InspectSecurity(locked).IsEncrypted);
        Assert.Contains("Top secret financial metrics.", Encoding.Latin1.GetString(locked.GetPageContentBytes(0)));
    }

    [Fact]
    public void SandboxPathGuard_BlocksDirectoryTraversal()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "pdfx-sandbox-test");
        var guard = new SandboxPathGuard(tempRoot);

        string safe = guard.ResolveSafePath("docs/report.pdf");
        Assert.StartsWith(guard.RootDirectory, safe);

        Assert.Throws<UnauthorizedAccessException>(() => guard.ResolveSafePath("../outside-secret.pdf"));
    }
}
