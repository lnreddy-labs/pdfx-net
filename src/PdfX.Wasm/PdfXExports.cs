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
    public static string EngineInfo() => "PdfX.Wasm 0.9.0-preview.1 (NetWasm / ObjStm + Glyph Redaction + AES-256 R6 + PAdES DSS)";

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
            FormFields = MapFormFieldsWithPageIndex(doc, PdfAcroForm.ListFields(doc))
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
    public static byte[] OrganizePages(byte[] pdfBytes, string requestJson)
    {
        var req = string.IsNullOrWhiteSpace(requestJson)
            ? new OrganizePagesRequest()
            : JsonSerializer.Deserialize(requestJson, PdfXWorkerJsonContext.Default.OrganizePagesRequest)
              ?? new OrganizePagesRequest();

        if (req.Pages is null || req.Pages.Count == 0)
            throw new ArgumentException("OrganizePages requires at least one page entry.", nameof(requestJson));

        using var src = PdfDocument.Open(pdfBytes);
        int srcCount = src.PageCount;
        var indices = new List<int>(req.Pages.Count);
        foreach (var item in req.Pages)
        {
            if (item.PageIndex < 0 || item.PageIndex >= srcCount)
                throw new ArgumentOutOfRangeException(nameof(requestJson), $"PageIndex {item.PageIndex} is out of range [0..{srcCount - 1}].");
            indices.Add(item.PageIndex);
        }

        using var result = PdfPageOperations.ExtractPages(src, indices);
        var outPageRefs = result.GetPageRefs();
        for (int i = 0; i < req.Pages.Count && i < outPageRefs.Count; i++)
        {
            int delta = req.Pages[i].RotateDegrees;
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

    [JSExport]
    public static string ValidateCompliance(byte[] pdfBytes)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        var pdfA2b = PdfA2bValidator.Validate(doc);
        var pdfUa1 = PdfUa1Validator.Validate(doc);

        var resp = new ValidateComplianceResponse
        {
            PdfA2b = ToComplianceReportDto(pdfA2b),
            PdfUa1 = ToComplianceReportDto(pdfUa1)
        };
        return JsonSerializer.Serialize(resp, PdfXWorkerJsonContext.Default.ValidateComplianceResponse);
    }

    [JSExport]
    public static string ApplyPdfA2b(byte[] pdfBytes, string optionsJson)
    {
        var req = string.IsNullOrWhiteSpace(optionsJson)
            ? new ApplyPdfA2bRequest()
            : JsonSerializer.Deserialize(optionsJson, PdfXWorkerJsonContext.Default.ApplyPdfA2bRequest)
              ?? new ApplyPdfA2bRequest();

        using var doc = PdfDocument.Open(pdfBytes);
        var opts = new PdfA2bOptions
        {
            Title = string.IsNullOrWhiteSpace(req.Title) ? null : req.Title,
            Author = string.IsNullOrWhiteSpace(req.Author) ? null : req.Author
        };

        PdfA2bProfile.Apply(doc, opts);
        byte[] outputBytes = doc.ToArray();

        using var reopened = PdfDocument.Open(outputBytes);
        var validation = PdfA2bValidator.Validate(reopened);

        var resp = new ApplyPdfA2bResponse
        {
            Validation = ToComplianceReportDto(validation),
            ByteLength = outputBytes.Length,
            PdfBase64 = Convert.ToBase64String(outputBytes)
        };
        return JsonSerializer.Serialize(resp, PdfXWorkerJsonContext.Default.ApplyPdfA2bResponse);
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
            DrawBlackoutBar = req.DrawBlackoutBar,
            ScrubAnnotations = req.ScrubAnnotations,
            ScrubFormFields = req.ScrubFormFields,
            ScrubOutlines = req.ScrubOutlines,
            ScrubPagePieceInfo = req.ScrubPagePieceInfo,
            ApplyRedactAnnotations = req.ApplyRedactAnnotations
        });

        var resp = new RedactResponse
        {
            PagesScanned = report.PagesScanned,
            TextRunsRemoved = report.TextRunsRemoved,
            SubRunsSplit = report.SubRunsSplit,
            RegionsExcised = report.RegionsExcised,
            AnnotationsScrubbed = report.AnnotationsScrubbed,
            FormFieldsScrubbed = report.FormFieldsScrubbed,
            OutlinesScrubbed = report.OutlinesScrubbed,
            PagePieceInfosScrubbed = report.PagePieceInfosScrubbed,
            RedactAnnotationsApplied = report.RedactAnnotationsApplied,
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
    public static string InspectSignaturesAndDss(byte[] pdfBytes)
    {
        var report = PdfSignatureVerifier.Verify(pdfBytes);
        var dss = report.Dss ?? new PdfDssInfo();

        var entries = new List<SignatureInspectionEntryDto>(report.Signatures.Count);
        foreach (var sig in report.Signatures)
        {
            entries.Add(new SignatureInspectionEntryDto
            {
                FieldName = sig.FieldName,
                Type = sig.IsDocumentTimestamp ? "DocTimeStamp" : (sig.IsSigned ? "Sig" : null),
                Filter = sig.Filter,
                SubFilter = sig.SubFilter,
                Name = sig.SignerName,
                Reason = sig.Reason,
                Location = sig.Location,
                SigningDate = sig.DeclaredSigningDate,
                ByteRange = sig.ByteRange,
                IsSigned = sig.IsSigned,
                IsByteRangeValid = sig.IsByteRangeValid,
                CoversWholeDocument = sig.CoversWholeDocument,
                ModifiedAfterSigning = sig.ModifiedAfterSigning,
                IsDocumentTimestamp = sig.IsDocumentTimestamp,
                HasVriEntry = sig.HasVriForSignature,
                ComputedSha256Hex = sig.ComputedDigestHex,
                Status = sig.Status,
                Diagnostics = sig.Diagnostics
            });
        }

        var resp = new InspectSignaturesAndDssResponse
        {
            TotalSignatures = entries.Count,
            DocumentTimestampCount = entries.Count(e => e.IsDocumentTimestamp),
            CmsVerificationSupported = report.CmsVerificationSupported,
            Dss = new DssSummaryDto
            {
                HasDss = dss.HasDss,
                CertCount = dss.CertCount,
                OcspCount = dss.OcspCount,
                CrlCount = dss.CrlCount,
                VriCount = dss.VriKeys.Count,
                VriKeys = dss.VriKeys
            },
            Signatures = entries
        };
        return JsonSerializer.Serialize(resp, PdfXWorkerJsonContext.Default.InspectSignaturesAndDssResponse);
    }

    [JSExport]
    public static string OptimizePdf(byte[] pdfBytes, bool useObjectStreams = true, bool useXRefStream = true)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        var optimized = doc.ToArray(new PdfSaveOptions
        {
            UseObjectStreams = useObjectStreams,
            UseXRefStream = useXRefStream,
            GarbageCollectUnusedObjects = true,
            CompressStreams = true,
            Deterministic = true
        });

        int inputBytes = pdfBytes.Length;
        int outputBytes = optimized.Length;
        int savedBytes = inputBytes - outputBytes;
        double savingsPercent = inputBytes > 0
            ? Math.Round((savedBytes * 100.0) / inputBytes, 2)
            : 0;

        var resp = new OptimizePdfResponse
        {
            InputBytes = inputBytes,
            OutputBytes = outputBytes,
            SavedBytes = savedBytes,
            SavingsPercent = savingsPercent,
            PageCount = doc.PageCount,
            UseObjectStreams = useObjectStreams,
            UseXRefStream = useXRefStream || useObjectStreams,
            PdfBase64 = Convert.ToBase64String(optimized)
        };
        return JsonSerializer.Serialize(resp, PdfXWorkerJsonContext.Default.OptimizePdfResponse);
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
    public static string EncryptAes256(byte[] pdfBytes, string userPassword, string ownerPassword, bool encryptMetadata = true)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        var previous = PdfSecurityHandler.InspectSecurity(doc);
        PdfSecurityHandler.EncryptDocumentAes256(doc, userPassword, ownerPassword, encryptMetadata: encryptMetadata);
        var encryptedBytes = doc.ToArray(new PdfSaveOptions { Version = doc.Version });
        var security = PdfSecurityHandler.InspectSecurity(doc);

        var resp = new SecurityTransformResponse
        {
            PreviousSecurity = previous,
            Security = security,
            PageCount = doc.PageCount,
            ByteLength = encryptedBytes.Length,
            PdfBase64 = Convert.ToBase64String(encryptedBytes)
        };
        return JsonSerializer.Serialize(resp, PdfXWorkerJsonContext.Default.SecurityTransformResponse);
    }

    [JSExport]
    public static byte[] UnlockPdf(byte[] pdfBytes, string password)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        if (!PdfSecurityHandler.TryUnlock(doc, password))
            throw new UnauthorizedAccessException("Incorrect PDF password.");
        return doc.ToArray();
    }

    [JSExport]
    public static string UnlockPdfDetailed(byte[] pdfBytes, string password)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        var previous = PdfSecurityHandler.InspectSecurity(doc);
        if (!PdfSecurityHandler.TryUnlock(doc, password))
            throw new UnauthorizedAccessException("Incorrect PDF password.");
        var unlockedBytes = doc.ToArray();
        var security = PdfSecurityHandler.InspectSecurity(doc);

        var resp = new SecurityTransformResponse
        {
            PreviousSecurity = previous,
            Security = security,
            PageCount = doc.PageCount,
            ByteLength = unlockedBytes.Length,
            PdfBase64 = Convert.ToBase64String(unlockedBytes)
        };
        return JsonSerializer.Serialize(resp, PdfXWorkerJsonContext.Default.SecurityTransformResponse);
    }

    private static ComplianceReportDto ToComplianceReportDto(PdfA2bValidationResult result)
    {
        var violations = new List<ComplianceViolationDto>(result.Violations.Count);
        int errors = 0;
        int warnings = 0;
        foreach (var v in result.Violations)
        {
            bool isWarning = v.Severity == PdfA2bSeverity.Warning;
            if (isWarning) warnings++;
            else errors++;
            violations.Add(new ComplianceViolationDto
            {
                RuleId = v.RuleId,
                Message = v.Message,
                Severity = isWarning ? "Warning" : "Error",
                ObjectNumber = v.ObjectNumber
            });
        }
        return new ComplianceReportDto
        {
            IsCompliant = result.IsCompliant,
            ErrorCount = errors,
            WarningCount = warnings,
            Violations = violations
        };
    }

    private static ComplianceReportDto ToComplianceReportDto(PdfUa1ValidationResult result)
    {
        var violations = new List<ComplianceViolationDto>(result.Violations.Count);
        int errors = 0;
        int warnings = 0;
        foreach (var v in result.Violations)
        {
            bool isWarning = v.Severity == PdfUa1Severity.Warning;
            if (isWarning) warnings++;
            else errors++;
            violations.Add(new ComplianceViolationDto
            {
                RuleId = v.RuleId,
                Message = v.Message,
                Severity = isWarning ? "Warning" : "Error",
                ObjectNumber = v.ObjectNumber
            });
        }
        return new ComplianceReportDto
        {
            IsCompliant = result.IsCompliant,
            ErrorCount = errors,
            WarningCount = warnings,
            Violations = violations
        };
    }

    private static List<AcroFormFieldDto> MapFormFieldsWithPageIndex(PdfDocument doc, List<AcroFormFieldInfo> fields)
    {
        var result = new List<AcroFormFieldDto>(fields.Count);
        if (fields.Count == 0) return result;

        var pageRefs = doc.GetPageRefs();
        var pageObjToIndex = new Dictionary<int, int>(pageRefs.Count);
        var annotObjToPageIndex = new Dictionary<int, int>();

        for (int i = 0; i < pageRefs.Count; i++)
        {
            int pageObjNum = pageRefs[i].ObjectNumber;
            pageObjToIndex[pageObjNum] = i;
            if (doc.Resolve(pageRefs[i]) is PdfDictionary pageDict &&
                doc.Resolve(pageDict["Annots"]) is PdfArray annots)
            {
                foreach (var item in annots.Items)
                {
                    if (item is PdfIndirectRef annotRef && !annotObjToPageIndex.ContainsKey(annotRef.ObjectNumber))
                        annotObjToPageIndex[annotRef.ObjectNumber] = i;
                }
            }
        }

        foreach (var f in fields)
        {
            int pageIndex = 0;
            if (f.ObjectNumber > 0)
            {
                if (annotObjToPageIndex.TryGetValue(f.ObjectNumber, out int fromAnnot))
                {
                    pageIndex = fromAnnot;
                }
                else if (doc.Resolve(new PdfIndirectRef(f.ObjectNumber, 0)) is PdfDictionary fieldDict &&
                         fieldDict["P"] is PdfIndirectRef pRef &&
                         pageObjToIndex.TryGetValue(pRef.ObjectNumber, out int fromP))
                {
                    pageIndex = fromP;
                }
            }

            result.Add(new AcroFormFieldDto
            {
                Name = f.Name,
                FieldType = f.FieldType,
                Value = f.Value,
                Rect = f.Rect,
                ObjectNumber = f.ObjectNumber,
                PageIndex = pageIndex
            });
        }

        return result;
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
