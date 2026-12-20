using System.Text;
using System.Text.Json;
using PdfX.Core.Document;
using PdfX.Core.Forms;
using PdfX.Core.Redaction;
using PdfX.Core.Security;
using PdfX.Core.Syntax;
using Xunit;

namespace PdfX.Tests;

public sealed class WasmWorkbenchContractsTests
{
    private static byte[] CreateNumberedPdf(int pageCount, int[]? initialRotations = null)
    {
        using var doc = PdfDocument.Create();
        for (int i = 0; i < pageCount; i++)
        {
            var pageRef = doc.AddBlankPage(595.28, 841.89);
            doc.EnsureStandardFont(i, "Helvetica");
            doc.SetPageContentBytes(
                i,
                Encoding.Latin1.GetBytes($"q 0 0 0 rg BT /F1 14 Tf 72 720 Td (WORKBENCH-PAGE-{i + 1}) Tj ET Q\n"),
                compress: false);

            if (initialRotations is not null && i < initialRotations.Length && initialRotations[i] != 0)
            {
                var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;
                pageDict.SetInt("Rotate", initialRotations[i]);
                doc.MarkDirty(pageRef);
            }
        }
        return doc.ToArray();
    }

    private static byte[] CreateCleanVectorPdf()
    {
        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage(595.28, 841.89);
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;
        // Vector-only page with no unembedded Standard-14 font resources
        pageDict["Resources"] = new PdfDictionary();
        doc.SetPageContentBytes(
            0,
            Encoding.ASCII.GetBytes("q 0.12 0.25 0.55 rg 72 700 450 40 re f Q\n"),
            compress: true);
        return doc.ToArray();
    }

    private static byte[] ExecuteOrganizePages(byte[] pdfBytes, IReadOnlyList<(int PageIndex, int RotateDegrees)> pages)
    {
        if (pages is null || pages.Count == 0)
            throw new ArgumentException("OrganizePages requires at least one page entry.", nameof(pages));

        using var src = PdfDocument.Open(pdfBytes);
        int srcCount = src.PageCount;
        var indices = new List<int>(pages.Count);
        foreach (var item in pages)
        {
            if (item.PageIndex < 0 || item.PageIndex >= srcCount)
                throw new ArgumentOutOfRangeException(nameof(pages), $"PageIndex {item.PageIndex} is out of range [0..{srcCount - 1}].");
            indices.Add(item.PageIndex);
        }

        using var result = PdfPageOperations.ExtractPages(src, indices);
        var outPageRefs = result.GetPageRefs();
        for (int i = 0; i < pages.Count && i < outPageRefs.Count; i++)
        {
            int delta = pages[i].RotateDegrees;
            if (delta != 0 && result.Resolve(outPageRefs[i]) is PdfDictionary pageDict)
            {
                int current = (int)(pageDict.GetInt("Rotate") ?? 0);
                int next = ((current + delta) % 360 + 360) % 360;
                pageDict.SetInt("Rotate", next);
                result.MarkDirty(outPageRefs[i]);
            }
        }

        return result.ToArray();
    }

    [Fact]
    public void ValidateCompliance_ReportsPdfA2bAndPdfUa1ViolationsAndCounts()
    {
        byte[] rawPdf = CreateNumberedPdf(1);
        using var doc = PdfDocument.Open(rawPdf);

        var pdfA2b = PdfA2bValidator.Validate(doc);
        var pdfUa1 = PdfUa1Validator.Validate(doc);

        Assert.False(pdfA2b.IsCompliant);
        Assert.Contains(pdfA2b.Violations, v => v.RuleId == "PDFA-2B-6.1.3");
        Assert.Contains(pdfA2b.Violations, v => v.RuleId == "PDFA-2B-6.2.4");
        Assert.Contains(pdfA2b.Violations, v => v.RuleId == "PDFA-2B-6.6.2");

        Assert.False(pdfUa1.IsCompliant);
        Assert.Contains(pdfUa1.Violations, v => v.RuleId == "PDFUA-7.1-1");
        Assert.Contains(pdfUa1.Violations, v => v.RuleId == "PDFUA-7.1-2");
        Assert.Contains(pdfUa1.Violations, v => v.RuleId == "PDFUA-7.1-3");
        Assert.Contains(pdfUa1.Violations, v => v.RuleId == "PDFUA-7.1-4");
        Assert.Contains(pdfUa1.Violations, v => v.RuleId == "PDFUA-7.2-1");

        // Verify JSON contract payload matches WASM export schema (reflection-free via Utf8JsonWriter)
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            static void WriteReport(Utf8JsonWriter w, string name, bool isCompliant, IEnumerable<(string RuleId, string Message, string Severity, int? ObjectNumber)> items)
            {
                var list = items.ToList();
                w.WriteStartObject(name);
                w.WriteBoolean("isCompliant", isCompliant);
                w.WriteNumber("errorCount", list.Count(v => v.Severity == "Error"));
                w.WriteNumber("warningCount", list.Count(v => v.Severity == "Warning"));
                w.WriteStartArray("violations");
                foreach (var v in list)
                {
                    w.WriteStartObject();
                    w.WriteString("ruleId", v.RuleId);
                    w.WriteString("message", v.Message);
                    w.WriteString("severity", v.Severity);
                    if (v.ObjectNumber.HasValue) w.WriteNumber("objectNumber", v.ObjectNumber.Value);
                    else w.WriteNull("objectNumber");
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }

            writer.WriteStartObject();
            WriteReport(writer, "pdfA2b", pdfA2b.IsCompliant, pdfA2b.Violations.Select(v => (
                v.RuleId,
                v.Message,
                v.Severity == PdfA2bSeverity.Warning ? "Warning" : "Error",
                v.ObjectNumber)));
            WriteReport(writer, "pdfUa1", pdfUa1.IsCompliant, pdfUa1.Violations.Select(v => (
                v.RuleId,
                v.Message,
                v.Severity == PdfUa1Severity.Warning ? "Warning" : "Error",
                v.ObjectNumber)));
            writer.WriteEndObject();
        }

        using var parsed = JsonDocument.Parse(ms.ToArray());
        Assert.False(parsed.RootElement.GetProperty("pdfA2b").GetProperty("isCompliant").GetBoolean());
        Assert.True(parsed.RootElement.GetProperty("pdfA2b").GetProperty("errorCount").GetInt32() > 0);
        Assert.Equal("Error", parsed.RootElement.GetProperty("pdfA2b").GetProperty("violations")[0].GetProperty("severity").GetString());
        Assert.False(parsed.RootElement.GetProperty("pdfUa1").GetProperty("isCompliant").GetBoolean());
        Assert.True(parsed.RootElement.GetProperty("pdfUa1").GetProperty("errorCount").GetInt32() > 0);
    }

    [Fact]
    public void ApplyPdfA2b_AppliesProfileSavesReopensAndPassesValidation()
    {
        byte[] vectorPdf = CreateCleanVectorPdf();

        byte[] outputBytes;
        using (var doc = PdfDocument.Open(vectorPdf))
        {
            PdfA2bProfile.Apply(doc, new PdfA2bOptions
            {
                Title = "Workbench Archival Report",
                Author = "PdfX Studio QA"
            });
            outputBytes = doc.ToArray();
        }

        Assert.True(outputBytes.Length > vectorPdf.Length);

        using var reopened = PdfDocument.Open(outputBytes);
        var validation = PdfA2bValidator.Validate(reopened);

        Assert.True(validation.IsCompliant, string.Join("\n", validation.Violations));
        Assert.Empty(validation.Violations);
        Assert.Equal("Workbench Archival Report", reopened.GetMetadata().Title);
        Assert.Equal("PdfX Studio QA", reopened.GetMetadata().Author);
    }

    [Fact]
    public void ApplyPdfA2b_EliminatesStructuralViolationsOnStandardFontDocument()
    {
        byte[] fontPdf = CreateNumberedPdf(1);

        byte[] outputBytes;
        using (var doc = PdfDocument.Open(fontPdf))
        {
            PdfA2bProfile.Apply(doc, new PdfA2bOptions
            {
                Title = "Standard Font Specimen",
                Author = "PdfX"
            });
            outputBytes = doc.ToArray();
        }

        using var reopened = PdfDocument.Open(outputBytes);
        var validation = PdfA2bValidator.Validate(reopened);

        Assert.DoesNotContain(validation.Violations, v => v.RuleId == "PDFA-2B-6.1.3");
        Assert.DoesNotContain(validation.Violations, v => v.RuleId == "PDFA-2B-6.2.4");
        Assert.DoesNotContain(validation.Violations, v => v.RuleId == "PDFA-2B-6.6.2");
        Assert.DoesNotContain(validation.Violations, v => v.RuleId == "PDFA-2B-6.6.4");
        Assert.DoesNotContain(validation.Violations, v => v.RuleId == "PDFA-2B-6.6.2.3");
        Assert.Contains(validation.Violations, v => v.RuleId == "PDFA-2B-6.2.11.4");
    }

    [Fact]
    public void OrganizePages_ReordersDeletesDuplicatesAndAppliesPerPageRotationDeltas()
    {
        byte[] srcPdf = CreateNumberedPdf(3, [90, 0, 180]);

        // Keep page 2 (+90 -> 270), duplicate page 0 twice (-90 -> 0 and +180 -> 270), delete page 1
        byte[] organized = ExecuteOrganizePages(srcPdf, [
            (2, 90),
            (0, -90),
            (0, 180)
        ]);

        using var reopened = PdfDocument.Open(organized);
        var pages = reopened.GetPagesInfo();

        Assert.Equal(3, pages.Count);
        Assert.Contains("WORKBENCH-PAGE-3", Encoding.Latin1.GetString(reopened.GetPageContentBytes(0)));
        Assert.Contains("WORKBENCH-PAGE-1", Encoding.Latin1.GetString(reopened.GetPageContentBytes(1)));
        Assert.Contains("WORKBENCH-PAGE-1", Encoding.Latin1.GetString(reopened.GetPageContentBytes(2)));

        Assert.Equal(270, pages[0].Rotation);
        Assert.Equal(0, pages[1].Rotation);
        Assert.Equal(270, pages[2].Rotation);
        Assert.NotEqual(pages[1].ObjectNumber, pages[2].ObjectNumber);
    }

    [Fact]
    public void OrganizePages_ThrowsOnEmptyOrInvalidPagePlan()
    {
        byte[] srcPdf = CreateNumberedPdf(2);

        Assert.Throws<ArgumentException>(() => ExecuteOrganizePages(srcPdf, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => ExecuteOrganizePages(srcPdf, [(2, 0)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => ExecuteOrganizePages(srcPdf, [(-1, 90)]));
    }

    [Fact]
    public void AcroFormFields_ExposeRectAndResolvePageIndexAcrossPages()
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage(595.28, 841.89);
        doc.AddBlankPage(595.28, 841.89);

        PdfAcroForm.AddTextField(doc, 0, "PageOneField", 72, 700, 200, 24, "Alpha");
        PdfAcroForm.AddTextField(doc, 1, "PageTwoField", 90, 620, 240, 26, "Beta");

        using var reopened = PdfDocument.Open(doc.ToArray());
        var fields = PdfAcroForm.ListFields(reopened);
        Assert.Equal(2, fields.Count);

        var pageRefs = reopened.GetPageRefs();
        var annotObjToPageIndex = new Dictionary<int, int>();
        var pageObjToIndex = new Dictionary<int, int>();
        for (int i = 0; i < pageRefs.Count; i++)
        {
            pageObjToIndex[pageRefs[i].ObjectNumber] = i;
            if (reopened.Resolve(pageRefs[i]) is PdfDictionary pageDict &&
                reopened.Resolve(pageDict["Annots"]) is PdfArray annots)
            {
                foreach (var item in annots.Items)
                    if (item is PdfIndirectRef ir) annotObjToPageIndex[ir.ObjectNumber] = i;
            }
        }

        int ResolvePageIndex(AcroFormFieldInfo f)
        {
            if (annotObjToPageIndex.TryGetValue(f.ObjectNumber, out int fromAnnot))
                return fromAnnot;
            if (reopened.Resolve(new PdfIndirectRef(f.ObjectNumber, 0)) is PdfDictionary fd &&
                fd["P"] is PdfIndirectRef pRef &&
                pageObjToIndex.TryGetValue(pRef.ObjectNumber, out int fromP))
                return fromP;
            return 0;
        }

        var f0 = Assert.Single(fields, f => f.Name == "PageOneField");
        var f1 = Assert.Single(fields, f => f.Name == "PageTwoField");

        Assert.Equal([72d, 700d, 272d, 724d], f0.Rect);
        Assert.Equal([90d, 620d, 330d, 646d], f1.Rect);
        Assert.Equal(0, ResolvePageIndex(f0));
        Assert.Equal(1, ResolvePageIndex(f1));
    }

    [Fact]
    public void RegionRedaction_ExcisesCoveredTextWithoutRegexPatterns()
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage(595.28, 841.89);
        doc.EnsureStandardFont(0, "Helvetica");
        doc.SetPageContentBytes(
            0,
            Encoding.Latin1.GetBytes(
                "q 0 0 0 rg BT /F1 12 Tf 72 720 Td (TOP-SECRET-VALUE-991) Tj ET Q\n" +
                "q 0 0 0 rg BT /F1 12 Tf 72 640 Td (PUBLIC-SUMMARY-LINE) Tj ET Q\n"),
            compress: false);

        using var target = PdfDocument.Open(doc.ToArray());
        var report = PdfRedactor.Redact(target, new RedactionOptions
        {
            Patterns = [],
            Regions = [new RedactionBox(0, 68, 712, 220, 22)],
            DrawBlackoutBar = true
        });

        Assert.Equal(1, report.RegionsExcised);

        using var verified = PdfDocument.Open(target.ToArray());
        string extracted = verified.ExtractPageText(0);
        Assert.DoesNotContain("TOP-SECRET-VALUE-991", extracted);
        Assert.Contains("PUBLIC-SUMMARY-LINE", extracted);
    }
}
