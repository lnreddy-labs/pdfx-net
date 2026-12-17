using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Forms;
using PdfX.Core.Redaction;
using PdfX.Core.Security;
using PdfX.Layout.Fluent;
using Xunit;

namespace PdfX.Tests;

public sealed class EndToEndPhaseTests
{
    [Fact]
    public void Phase1_And_Phase4_CreateLayout_RoundTrip_And_AutoPaginate()
    {
        var rows = Enumerable.Range(1, 45)
            .Select(i => (IReadOnlyList<string>)[$"ITEM-{i:D3}", $"Cloud Document Pipeline Batch #{i}", $"{i * 2}", $"${i * 125}.00"])
            .ToList();

        byte[] pdfBytes = DocumentBuilder.Create(doc => doc
            .Meta("Enterprise SLA Report", "PdfX Automated Test")
            .Header("PDFX ZERO-UPLOAD ENGINE  |  CONFIDENTIAL")
            .Footer("Page {{page}} of {{pages}}")
            .Heading("Quarterly Document Processing Audit")
            .Callout("All processing executed deterministically with zero runtime reflection.")
            .KeyValues(("Environment", "Production"), ("Target", "net10.0 + net10.0-netwasm"))
            .Table(["Code", "Description", "Units", "Amount"], rows, [1.2, 3.0, 0.8, 1.0], repeatHeader: true))
            .GeneratePdfBytes();

        Assert.True(pdfBytes.Length > 1000);
        Assert.StartsWith("%PDF-1.7", Encoding.ASCII.GetString(pdfBytes, 0, 8));

        using var reopened = PdfDocument.Open(pdfBytes);
        Assert.True(reopened.PageCount >= 2, "45 table rows should auto-paginate across multiple pages.");
        Assert.Equal("Enterprise SLA Report", reopened.GetMetadata().Title);
    }

    [Fact]
    public void Phase2_Merge_Split_Rotate_And_BatesStamp()
    {
        using var docA = DocumentBuilder.Create(d => d.Heading("Doc A").Paragraph("First document")).GenerateDocument();
        using var docB = DocumentBuilder.Create(d => d.Heading("Doc B").Paragraph("Second document")).GenerateDocument();

        using var merged = PdfPageOperations.Merge([docA, docB]);
        Assert.Equal(2, merged.PageCount);

        PdfPageOperations.RotatePages(merged, 90, [1]);
        PdfPageOperations.ApplyStamp(merged, new StampOptions
        {
            WatermarkText = "CONFIDENTIAL",
            BatesPrefix = "PROD-",
            BatesStart = 100
        });

        byte[] bytes = merged.ToArray();
        using var verified = PdfDocument.Open(bytes);
        Assert.Equal(2, verified.PageCount);
        Assert.Equal(90, verified.GetPagesInfo()[1].Rotation);
        string p2Content = Encoding.Latin1.GetString(verified.GetPageContentBytes(1));
        Assert.Contains("PROD-000101", p2Content);
    }

    [Fact]
    public void Phase3_TrueRedaction_PermanentlyExcisesPiiBytes()
    {
        const string secretSsn = "123-45-6789";
        const string secretEmail = "alice.confidential@example.com";

        using var doc = DocumentBuilder.Create(d => d
            .Meta("Sensitive HR Packet", "Internal HR")
            .Heading("Employee Onboarding Verification")
            .Paragraph($"Taxpayer SSN: {secretSsn}")
            .Paragraph($"Contact Email: {secretEmail}")
            .Paragraph("Public Status: Verified Active"))
            .GenerateDocument();

        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = [@"\b\d{3}-\d{2}-\d{4}\b", @"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}"],
            ScrubMetadata = true,
            ReplacementLabel = "[REDACTED]"
        });

        Assert.Equal(2, report.TextRunsRemoved);

        byte[] redactedBytes = doc.ToArray();
        using var verified = PdfDocument.Open(redactedBytes);
        string content = Encoding.Latin1.GetString(verified.GetPageContentBytes(0));

        // Prove true byte excision (not merely drawing a black box over existing text)
        Assert.DoesNotContain(secretSsn, content);
        Assert.DoesNotContain(secretEmail, content);
        Assert.Contains("[REDACTED]", content);
        Assert.Contains("Public Status: Verified Active", content);
        Assert.Null(verified.GetMetadata().Author);
    }

    [Fact]
    public void Phase3_AcroForm_Discover_Fill_And_Flatten()
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage();
        PdfAcroForm.AddTextField(doc, 0, "ApplicantName", 72, 700, 220, 22, "");
        PdfAcroForm.AddTextField(doc, 0, "AccountId", 72, 660, 220, 22, "");

        var fields = PdfAcroForm.ListFields(doc);
        Assert.Equal(2, fields.Count);

        int filled = PdfAcroForm.FillFields(doc, new Dictionary<string, string>
        {
            ["ApplicantName"] = "Jane Architect",
            ["AccountId"] = "ACCT-90210"
        }, flatten: true);

        Assert.Equal(2, filled);
        Assert.Empty(PdfAcroForm.ListFields(doc)); // Flattened fields removed from /AcroForm
        string pageOps = Encoding.Latin1.GetString(doc.GetPageContentBytes(0));
        Assert.Contains("Jane Architect", pageOps);
        Assert.Contains("ACCT-90210", pageOps);
    }

    [Fact]
    public void Phase5_ExternalSignature_ByteRange_And_Sha256Digest()
    {
        using var doc = DocumentBuilder.Create(d => d.Heading("Contract Agreement").Paragraph("Signed externally.")).GenerateDocument();
        PdfA2bProfile.ApplyXmpMetadata(doc, "Contract Agreement", "Legal Ops");

        var pkg = PdfExternalSignature.PrepareForExternalSigning(doc, "Enterprise Signer");
        Assert.Equal(4, pkg.ByteRange.Length);
        Assert.Equal(64, pkg.Sha256DigestHex.Length);
        Assert.Equal(pkg.PreparedPdfBytes.Length, pkg.ByteRange[2] + pkg.ByteRange[3]);

        byte[] fakeCms = [0x30, 0x82, 0x01, 0x0A, 0xDE, 0xAD, 0xBE, 0xEF];
        byte[] signed = PdfExternalSignature.InjectDetachedCmsSignature(pkg, fakeCms);
        Assert.Equal(pkg.PreparedPdfBytes.Length, signed.Length);
        Assert.Contains("3082010ADEADBEEF", Encoding.ASCII.GetString(signed));
    }
}
