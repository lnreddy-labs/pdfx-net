using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.Forms;
using PdfX.Core.IO;
using PdfX.Core.Redaction;
using PdfX.Core.Security;
using PdfX.Core.Syntax;
using PdfX.Layout.Engine;
using PdfX.Wasm.Contracts;

namespace PdfX.Wasm;

/// <summary>
/// Coarse-grained [JSExport] Web Worker boundary compiled directly to standalone WebAssembly by NetWasm.
/// All methods accept Uint8Array / string payloads with zero runtime reflection.
/// </summary>
public static partial class PdfXExports
{
    [JSExport]
    public static string EngineInfo() => "PdfX.Wasm 0.7.0 (NetWasm 0.16 / Incremental + Audit + Lossless Merge)";

    [JSExport]
    public static string InspectPdf(byte[] pdfBytes)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        var resp = new InspectPdfResponse
        {
            Version = doc.Version,
            PageCount = doc.PageCount,
            ObjectCount = doc.Objects.Count,
            ByteLength = pdfBytes.Length,
            CanIncrementalSave = doc.CanIncrementalSave,
            Metadata = doc.GetMetadata(),
            Security = PdfSecurityHandler.InspectSecurity(doc),
            Fonts = PdfFontAuditor.AuditFonts(doc),
            Bookmarks = doc.ListBookmarkTitles(),
            Layers = doc.ListLayerNames(),
            Attachments = doc.ListAttachmentNames(),
            Pages = doc.GetPagesInfo(),
            FormFields = PdfAcroForm.ListFields(doc)
        };

        foreach (var kv in doc.Objects.OrderBy(k => k.Key).Take(120))
        {
            resp.Objects.Add(new ObjectPreview
            {
                Id = kv.Key,
                Kind = kv.Value.GetType().Name,
                Summary = SummarizeObject(kv.Value)
            });
        }

        return JsonSerializer.Serialize(resp, PdfXWorkerJsonContext.Default.InspectPdfResponse);
    }

    [JSExport]
    public static string AuditFakeRedactions(byte[] pdfBytes)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        var report = PdfRedactor.AuditFakeRedactions(doc);
        return JsonSerializer.Serialize(report, PdfXWorkerJsonContext.Default.FakeRedactionAuditReport);
    }

    [JSExport]
    public static byte[] MergePdfs(string batchJson)
    {
        var req = JsonSerializer.Deserialize(batchJson, PdfXWorkerJsonContext.Default.MergeBatchRequest)
            ?? throw new InvalidDataException("Invalid MergeBatchRequest JSON.");

        var docs = new List<PdfDocument>(req.PdfsBase64.Count);
        try
        {
            foreach (var b64 in req.PdfsBase64)
                docs.Add(PdfDocument.Open(Convert.FromBase64String(b64)));

            using var merged = PdfPageOperations.Merge(docs, new MergeOptions
            {
                DocumentNames = req.DocumentNames,
                CreateDocumentBookmarks = req.CreateDocumentBookmarks,
                PreserveSourceBookmarks = req.PreserveSourceBookmarks,
                PreserveAcroForms = req.PreserveAcroForms,
                PreserveLayers = req.PreserveLayers,
                PreserveAttachments = req.PreserveAttachments
            });
            return merged.ToArray();
        }
        finally
        {
            foreach (var d in docs) d.Dispose();
        }
    }

    [JSExport]
    public static byte[] ExtractAndRotatePages(byte[] pdfBytes, string requestJson)
    {
        var req = JsonSerializer.Deserialize(requestJson, PdfXWorkerJsonContext.Default.PageIndicesRequest)
            ?? new PageIndicesRequest();

        using var src = PdfDocument.Open(pdfBytes);
        if (req.Incremental && req.Indices.Count == 0 && req.RotateDegrees != 0)
        {
            PdfPageOperations.RotatePages(src, req.RotateDegrees);
            return src.ToArray(new PdfSaveOptions { Incremental = true });
        }

        var indices = req.Indices.Count > 0 ? req.Indices : Enumerable.Range(0, src.PageCount).ToList();
        using var extracted = PdfPageOperations.ExtractPages(src, indices);
        if (req.RotateDegrees != 0)
            PdfPageOperations.RotatePages(extracted, req.RotateDegrees);
        return extracted.ToArray();
    }

    [JSExport]
    public static string StampPdfDetailed(byte[] pdfBytes, string stampJson)
    {
        var req = JsonSerializer.Deserialize(stampJson, PdfXWorkerJsonContext.Default.StampRequest)
            ?? new StampRequest();

        using var doc = PdfDocument.Open(pdfBytes);
        PdfPageOperations.ApplyStamp(doc, new StampOptions
        {
            WatermarkText = req.WatermarkText,
            HeaderText = req.HeaderText,
            FooterText = req.FooterText,
            BatesPrefix = req.BatesPrefix,
            BatesStart = req.BatesStart,
            BatesDigits = req.BatesDigits,
            FontSize = req.FontSize,
            AngleDegrees = req.AngleDegrees
        });

        var save = doc.SaveDetailed(new PdfSaveOptions { Incremental = req.Incremental });
        var resp = new SaveResultResponse
        {
            UsedIncrementalSave = save.UsedIncrementalSave,
            PreservedOriginalBytes = save.PreservedOriginalBytes,
            AppendedBytes = save.AppendedBytes,
            PdfBase64 = Convert.ToBase64String(save.Bytes)
        };
        return JsonSerializer.Serialize(resp, PdfXWorkerJsonContext.Default.SaveResultResponse);
    }

    [JSExport]
    public static byte[] StampPdf(byte[] pdfBytes, string stampJson)
    {
        var req = JsonSerializer.Deserialize(stampJson, PdfXWorkerJsonContext.Default.StampRequest)
            ?? new StampRequest();

        using var doc = PdfDocument.Open(pdfBytes);
        PdfPageOperations.ApplyStamp(doc, new StampOptions
        {
            WatermarkText = req.WatermarkText,
            HeaderText = req.HeaderText,
            FooterText = req.FooterText,
            BatesPrefix = req.BatesPrefix,
            BatesStart = req.BatesStart,
            BatesDigits = req.BatesDigits,
            FontSize = req.FontSize,
            AngleDegrees = req.AngleDegrees
        });
        return doc.ToArray(new PdfSaveOptions { Incremental = req.Incremental });
    }

    [JSExport]
    public static byte[] ScrubMetadata(byte[] pdfBytes)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        doc.ScrubMetadata();
        return doc.ToArray();
    }

    [JSExport]
    public static string RedactPdf(byte[] pdfBytes, string requestJson)
    {
        var req = JsonSerializer.Deserialize(requestJson, PdfXWorkerJsonContext.Default.RedactRequest)
            ?? new RedactRequest();

        using var doc = PdfDocument.Open(pdfBytes);
        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = req.Patterns,
            Regions = req.Regions.Select(r => new RedactionBox(r.PageIndex, r.X, r.Y, r.Width, r.Height)).ToList(),
            ScrubMetadata = req.ScrubMetadata,
            ReplacementLabel = req.ReplacementLabel,
            DrawBlackoutBar = req.DrawBlackoutBar
        });

        var resp = new RedactResponse
        {
            PagesScanned = report.PagesScanned,
            TextRunsRemoved = report.TextRunsRemoved,
            RegionsExcised = report.RegionsExcised,
            MatchedSamples = report.MatchedSamples,
            PdfBase64 = Convert.ToBase64String(doc.ToArray())
        };
        return JsonSerializer.Serialize(resp, PdfXWorkerJsonContext.Default.RedactResponse);
    }

    [JSExport]
    public static byte[] FillForms(byte[] pdfBytes, string requestJson)
    {
        var req = JsonSerializer.Deserialize(requestJson, PdfXWorkerJsonContext.Default.FillFormsRequest)
            ?? new FillFormsRequest();

        using var doc = PdfDocument.Open(pdfBytes);
        PdfAcroForm.FillFields(doc, req.Values, req.Flatten);
        return doc.ToArray();
    }

    [JSExport]
    public static byte[] RenderLayoutJson(string documentSpecJson)
    {
        using var doc = LayoutEngine.RenderJson(documentSpecJson);
        return doc.ToArray();
    }

    [JSExport]
    public static string PrepareExternalSign(byte[] pdfBytes, string requestJson)
    {
        var req = JsonSerializer.Deserialize(requestJson, PdfXWorkerJsonContext.Default.SignPrepareRequest)
            ?? new SignPrepareRequest();

        using var doc = PdfDocument.Open(pdfBytes);
        var pkg = PdfExternalSignature.PrepareForExternalSigning(doc, new PdfSignaturePrepareOptions
        {
            SignerName = req.SignerName,
            Reason = req.Reason,
            Location = req.Location,
            FieldName = req.FieldName,
            SubFilter = req.SubFilter,
            Incremental = req.Incremental
        });
        var resp = new SignPrepareResponse
        {
            ByteRange = pkg.ByteRange,
            Sha256DigestHex = pkg.Sha256DigestHex,
            ContentsHexOffset = pkg.ContentsHexOffset,
            ContentsHexLength = pkg.ContentsHexLength,
            PreparedPdfBase64 = Convert.ToBase64String(pkg.PreparedPdfBytes)
        };
        return JsonSerializer.Serialize(resp, PdfXWorkerJsonContext.Default.SignPrepareResponse);
    }

    [JSExport]
    public static byte[] EmbedExternalSignature(byte[] preparedPdfBytes, byte[] derCmsSignature)
    {
        return PdfExternalSignature.EmbedDetachedCmsSignature(preparedPdfBytes, derCmsSignature);
    }

    [JSExport]
    public static string VerifySignatures(byte[] pdfBytes)
    {
        var report = PdfSignatureVerifier.Verify(pdfBytes);
        return JsonSerializer.Serialize(report, PdfXWorkerJsonContext.Default.PdfSignatureVerificationReport);
    }

    [JSExport]
    public static byte[] EncryptPdf(byte[] pdfBytes, string encryptJson)
    {
        var req = JsonSerializer.Deserialize(encryptJson, PdfXWorkerJsonContext.Default.EncryptRequest)
            ?? new EncryptRequest();
        using var doc = PdfDocument.Open(pdfBytes);
        PdfSecurityHandler.EncryptDocument(doc, req.UserPassword, req.OwnerPassword, req.UseAes128);
        return doc.ToArray();
    }

    [JSExport]
    public static byte[] UnlockPdf(byte[] pdfBytes, string password)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        if (!PdfSecurityHandler.TryUnlock(doc, password))
            throw new UnauthorizedAccessException("Incorrect PDF password.");
        return doc.ToArray();
    }

    private static string SummarizeObject(PdfObject obj) => obj switch
    {
        PdfDictionary d => $"Dict({d.Count}) Type={d.GetName("Type") ?? "-"} Subtype={d.GetName("Subtype") ?? "-"}",
        PdfStream s => $"Stream({s.RawBytes.Length} B) Filter={s.Dictionary.GetName("Filter") ?? "None"}",
        PdfArray a => $"Array[{a.Count}]",
        PdfString str => $"String(\"{str.DecodeText()[..Math.Min(28, str.DecodeText().Length)]}\")",
        _ => obj.ToString() ?? ""
    };
}
