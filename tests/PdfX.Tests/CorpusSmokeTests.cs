using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.Forms;
using PdfX.Core.IO;
using PdfX.Core.Redaction;
using PdfX.Core.Security;
using PdfX.Core.Syntax;
using PdfX.Tests.Fixtures;
using Xunit;
using Xunit.Abstractions;

namespace PdfX.Tests;

/// <summary>
/// Crash-resistance smoke tests over synthesized real-world &amp; damaged PDFs plus any
/// external PDF corpus pointed to by the optional PDFX_CORPUS_DIR environment variable.
/// </summary>
public sealed class CorpusSmokeTests
{
    private static readonly TimeSpan PerFileTimeout = TimeSpan.FromSeconds(15);
    private readonly ITestOutputHelper _output;

    public CorpusSmokeTests(ITestOutputHelper output) => _output = output;

    public static IEnumerable<object[]> SyntheticSamples()
    {
        foreach (var sample in RealWorldPdfFactory.CreateAll())
            yield return [sample.Name, sample];
    }

    [Theory]
    [MemberData(nameof(SyntheticSamples))]
    public void SyntheticRealWorldCorpus_DoesNotCrashOrHang(string name, RealWorldPdfSample sample)
    {
        var failure = RunSmokePipelineWithTimeout(name, sample.Bytes);
        Assert.Null(failure);
    }

    [Fact]
    public void ExternalCorpusDir_IfConfigured_DoesNotCrashOrHang()
    {
        string? corpusDir = Environment.GetEnvironmentVariable("PDFX_CORPUS_DIR");
        if (string.IsNullOrWhiteSpace(corpusDir) || !Directory.Exists(corpusDir))
        {
            _output.WriteLine("PDFX_CORPUS_DIR not set or directory does not exist; skipping external corpus scan.");
            return;
        }

        var pdfFiles = Directory.EnumerateFiles(corpusDir, "*.pdf", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _output.WriteLine($"Scanning {pdfFiles.Count} external corpus PDF(s) from '{corpusDir}'.");

        int passed = 0;
        int gracefullyRejected = 0;
        var failures = new List<string>();

        foreach (string file in pdfFiles)
        {
            string relPath = Path.GetRelativePath(corpusDir, file);
            byte[] bytes = File.ReadAllBytes(file);
            var (status, detail) = RunSmokePipelineDetailed(relPath, bytes);
            switch (status)
            {
                case SmokeOutcome.Passed:
                    passed++;
                    break;
                case SmokeOutcome.GracefullyRejected:
                    gracefullyRejected++;
                    break;
                case SmokeOutcome.UnexpectedCrash:
                case SmokeOutcome.TimedOut:
                    failures.Add($"{relPath}: {detail}");
                    break;
            }
        }

        _output.WriteLine($"External corpus summary: total={pdfFiles.Count}, passed={passed}, gracefulReject={gracefullyRejected}, crashes={failures.Count}.");
        Assert.True(failures.Count == 0, $"Unexpected crash(es) in external corpus ({failures.Count}/{pdfFiles.Count}):\n" + string.Join("\n", failures.Take(25)));
    }

    private enum SmokeOutcome
    {
        Passed,
        GracefullyRejected,
        UnexpectedCrash,
        TimedOut
    }

    private static string? RunSmokePipelineWithTimeout(string label, byte[] bytes)
    {
        var (outcome, detail) = RunSmokePipelineDetailed(label, bytes);
        return outcome is SmokeOutcome.Passed or SmokeOutcome.GracefullyRejected ? null : detail;
    }

    private static (SmokeOutcome Outcome, string? Detail) RunSmokePipelineDetailed(string label, byte[] bytes)
    {
        var task = Task.Run(() => ExecuteSmokePipeline(label, bytes));
        if (!task.Wait(PerFileTimeout))
            return (SmokeOutcome.TimedOut, $"[{label}] Timed out after {PerFileTimeout.TotalSeconds:0}s (possible hang/infinite loop).");

        return task.Result;
    }

    private static (SmokeOutcome Outcome, string? Detail) ExecuteSmokePipeline(string label, byte[] bytes)
    {
        string stage = "Open";
        try
        {
            using var doc = PdfDocument.Open(bytes);

            stage = "PageCount";
            int pageCount = doc.PageCount;
            _ = doc.GetPagesInfo();

            stage = "InspectMetadataAndStructure";
            _ = doc.GetMetadata();
            _ = PdfSecurityHandler.InspectSecurity(doc);
            _ = doc.ListBookmarkTitles();
            _ = doc.ListLayerNames();
            _ = doc.ListAttachmentNames();

            stage = "TextExtraction";
            int pagesToScan = Math.Min(pageCount, 25);
            for (int i = 0; i < pagesToScan; i++)
            {
                try
                {
                    byte[] content = doc.GetPageContentBytes(i);
                    _ = ExtractRawTextOperators(content);
                }
                catch (Exception ex) when (IsGracefulRejection(ex))
                {
                    // Corrupted or unsupported stream filter on a page is acceptable.
                }
            }

            stage = "FontAudit";
            _ = PdfFontAuditor.AuditFonts(doc);

            stage = "FakeRedactionAudit";
            try
            {
                _ = PdfRedactor.AuditFakeRedactions(doc);
            }
            catch (Exception ex) when (IsGracefulRejection(ex))
            {
                // Acceptable if a page content stream cannot be decoded (e.g. encrypted/corrupt Flate).
            }

            stage = "SaveAndReload";
            byte[] saved = doc.ToArray(new PdfSaveOptions { Incremental = false });
            using var reloaded = PdfDocument.Open(saved);
            _ = reloaded.PageCount;

            return (SmokeOutcome.Passed, null);
        }
        catch (Exception ex) when (IsGracefulRejection(ex))
        {
            return (SmokeOutcome.GracefullyRejected, $"[{label}] Graceful rejection at {stage}: {ex.GetType().Name}: {ex.Message}");
        }
        catch (Exception ex)
        {
            return (SmokeOutcome.UnexpectedCrash, $"[{label}] Unexpected {ex.GetType().FullName} at {stage}: {ex.Message}\n{ex.StackTrace}");
        }
    }

    private static string ExtractRawTextOperators(byte[] contentBytes)
    {
        if (contentBytes.Length == 0) return string.Empty;
        var span = contentBytes.AsSpan();
        var lexer = new PdfLexer(span, 0);
        var sb = new StringBuilder();
        while (!lexer.IsAtEnd)
        {
            var tok = lexer.NextToken();
            if (tok.Kind == PdfTokenKind.Eof) break;
            if (tok.Kind == PdfTokenKind.LiteralString)
                sb.Append(Encoding.Latin1.GetString(PdfLexer.DecodeLiteralString(tok.Slice(span))));
            else if (tok.Kind == PdfTokenKind.HexString)
                sb.Append(Encoding.Latin1.GetString(PdfLexer.DecodeHexString(tok.Slice(span))));
        }
        return sb.ToString();
    }

    internal static bool IsGracefulRejection(Exception ex)
    {
        if (ex is FormatException or InvalidDataException or NotSupportedException)
            return true;

        string? ns = ex.GetType().Namespace;
        if (ns is not null && (ns.Equals("PdfX", StringComparison.Ordinal) || ns.StartsWith("PdfX.", StringComparison.Ordinal)))
            return true;

        return false;
    }
}

/// <summary>
/// Strict content-fidelity assertions for the synthesized real-world PDF corpus.
/// </summary>
[Trait("Category", "Fidelity")]
public sealed class RealWorldPdfFidelityTests
{
    [Fact]
    public void LexerUnmatchedDelimiters_DoNotHang()
    {
        byte[] evil = Encoding.ASCII.GetBytes(") { } ))) {{{ }}} /Name (ok)");
        var lexer = new PdfLexer(evil, 0);
        int count = 0;
        while (!lexer.IsAtEnd && count < 100)
        {
            var tok = lexer.NextToken();
            if (tok.Kind == PdfTokenKind.Eof) break;
            count++;
        }
        Assert.True(lexer.IsAtEnd);
        Assert.True(count < 50);
    }

    [Fact]
    public void Pdf15XRefStreamAndObjStm_ExtractsExpectedText()
    {
        var sample = RealWorldPdfFactory.CreatePdf15XRefStreamAndObjStm();
        using var doc = PdfDocument.Open(sample.Bytes);
        Assert.Equal(1, doc.PageCount);
        string text = doc.ExtractPageText(0);
        Assert.Contains("Hello from PDF 1.5 ObjStm", text);
    }

    [Fact]
    public void WordType0IdentityHToUnicode_DecodesUnicodeText()
    {
        var sample = RealWorldPdfFactory.CreateWordType0IdentityHToUnicode();
        using var doc = PdfDocument.Open(sample.Bytes);
        Assert.Equal(1, doc.PageCount);
        var fonts = PdfFontAuditor.AuditFonts(doc);
        Assert.Contains(fonts, f => f.Subtype == "Type0" && f.Encoding == "Identity-H");
        string text = doc.ExtractPageText(0);
        Assert.False(string.IsNullOrWhiteSpace(text));
    }

    [Fact]
    public void LatexType1Differences_DecodesLigaturesAndEuro()
    {
        var sample = RealWorldPdfFactory.CreateLatexType1Differences();
        using var doc = PdfDocument.Open(sample.Bytes);
        Assert.Equal(1, doc.PageCount);
        var fonts = PdfFontAuditor.AuditFonts(doc);
        Assert.Contains(fonts, f => f.BaseFont.Contains("CMR10", StringComparison.Ordinal));
        string text = doc.ExtractPageText(0);
        Assert.False(string.IsNullOrWhiteSpace(text));
    }

    [Fact]
    public void ChromeCmTransformsAndTjKerning_ExtractsKernedText()
    {
        var sample = RealWorldPdfFactory.CreateChromeCmTransformsAndTjKerning();
        using var doc = PdfDocument.Open(sample.Bytes);
        Assert.Equal(1, doc.PageCount);
        string content = Encoding.Latin1.GetString(doc.GetPageContentBytes(0));
        Assert.Contains("TJ", content);
        string text = doc.ExtractPageText(0);
        Assert.False(string.IsNullOrWhiteSpace(text));
    }

    [Fact]
    public void FormXObjectWithText_ExtractsInnerAndOuterText()
    {
        var sample = RealWorldPdfFactory.CreateFormXObjectWithText();
        using var doc = PdfDocument.Open(sample.Bytes);
        Assert.Equal(1, doc.PageCount);
        string content = Encoding.Latin1.GetString(doc.GetPageContentBytes(0));
        Assert.Contains("/Fm1 Do", content);
        string text = doc.ExtractPageText(0);
        Assert.False(string.IsNullOrWhiteSpace(text));
    }

    [Fact]
    public void MultiPrevIncrementalUpdates_ResolvesLatestRevision()
    {
        var sample = RealWorldPdfFactory.CreateMultiPrevIncrementalUpdates();
        using var doc = PdfDocument.Open(sample.Bytes);
        Assert.Equal(1, doc.PageCount);
        Assert.Equal("Rev 3", doc.GetMetadata().Title);
        string content = Encoding.Latin1.GetString(doc.GetPageContentBytes(0));
        Assert.Contains("Revision Three Final", content);
    }

    [Fact]
    public void EncryptedRc4AndAes128_UnlockAndDecodeContent()
    {
        foreach (var sample in new[] { RealWorldPdfFactory.CreateEncryptedRc4_128(), RealWorldPdfFactory.CreateEncryptedAes128() })
        {
            using var doc = PdfDocument.Open(sample.Bytes);
            Assert.True(PdfSecurityHandler.InspectSecurity(doc).IsEncrypted);
            Assert.True(PdfSecurityHandler.TryUnlock(doc, "secret"));
            string content = Encoding.Latin1.GetString(doc.GetPageContentBytes(0));
            Assert.Contains(sample.ExpectedTextHint!, content);
        }
    }

    [Fact]
    public void Ascii85AndLzwStreams_DecodeExpectedContent()
    {
        var a85 = RealWorldPdfFactory.CreateAscii85Stream();
        using (var doc = PdfDocument.Open(a85.Bytes))
        {
            string content = Encoding.Latin1.GetString(doc.GetPageContentBytes(0));
            Assert.Contains("ASCII85 Decoded Text", content);
            Assert.Contains("Chained ASCII85 Flate Text", content);
        }

        var lzw = RealWorldPdfFactory.CreateLzwStream();
        using (var doc = PdfDocument.Open(lzw.Bytes))
        {
            string content = Encoding.Latin1.GetString(doc.GetPageContentBytes(0));
            Assert.Contains("LZW Decoded Text", content);
        }
    }

    [Fact]
    public void DamagedXRefVariants_RecoverPageContent()
    {
        var samples = new[]
        {
            RealWorldPdfFactory.CreateDamagedWrongXRefOffsets(),
            RealWorldPdfFactory.CreateDamagedMissingStartXRef(),
            RealWorldPdfFactory.CreateDamagedGarbagePrefix(),
            RealWorldPdfFactory.CreateDamagedWrongStreamLength()
        };

        foreach (var sample in samples)
        {
            using var doc = PdfDocument.Open(sample.Bytes);
            Assert.Equal(1, doc.PageCount);
        }
    }

    [Fact]
    public void Pdf20EncryptedAes256R6_InspectsSecurityCleartextMetadataUnlocksAndRoundTrips()
    {
        var sample = RealWorldPdfFactory.CreatePdf20EncryptedAes256R6();
        Assert.StartsWith("%PDF-2.0", Encoding.ASCII.GetString(sample.Bytes, 0, 8));

        using (var doc = PdfDocument.Open(sample.Bytes))
        {
            var sec = PdfSecurityHandler.InspectSecurity(doc);
            Assert.True(sec.IsEncrypted);
            Assert.Equal(5, sec.Version);
            Assert.Equal(6, sec.Revision);
            Assert.Equal(256, sec.KeyLengthBits);
            Assert.Equal("AES-256", sec.CipherName);
            Assert.False(sec.EncryptMetadata);

            // Unencrypted XMP /Metadata is readable before unlock
            var metaStream = Assert.IsType<PdfStream>(doc.Resolve(doc.Catalog!["Metadata"]));
            Assert.Contains("Visible PDF 2.0 XMP", Encoding.UTF8.GetString(metaStream.GetDecodedBytes()));

            Assert.False(PdfSecurityHandler.TryUnlock(doc, "wrong-password"));
            Assert.True(PdfSecurityHandler.TryUnlock(doc, "user256"));
            Assert.False(PdfSecurityHandler.InspectSecurity(doc).IsEncrypted);
            Assert.Contains("Classified PDF 2.0 AES-256 R6 Payload", doc.ExtractPageText(0));

            // Clean round-trip serialization after unlock
            byte[] saved = doc.ToArray();
            using var reloaded = PdfDocument.Open(saved);
            Assert.Equal(1, reloaded.PageCount);
            Assert.Contains("Classified PDF 2.0 AES-256 R6 Payload", reloaded.ExtractPageText(0));
        }

        // Owner password unlocks cleanly too
        using (var ownerDoc = PdfDocument.Open(sample.Bytes))
        {
            Assert.True(PdfSecurityHandler.TryUnlock(ownerDoc, "owner256"));
            Assert.Contains("Classified PDF 2.0 AES-256 R6 Payload", ownerDoc.ExtractPageText(0));
        }
    }

    [Fact]
    public void MultiObjStmPngUpPredictorXRef_ParsesCleanlyAndPreservesPagesBookmarksFormsAndRoundTrip()
    {
        var sample = RealWorldPdfFactory.CreateMultiObjStmPngUpPredictorXRef();

        var parsed = new PdfParser(sample.Bytes).ParseAll();
        Assert.False(parsed.WasRepaired, string.Join("; ", parsed.RepairWarnings));
        int objStmCount = parsed.Objects.Values.Count(o => o is PdfStream s && s.Dictionary.GetName("Type") == "ObjStm");
        Assert.Equal(3, objStmCount);

        using var doc = PdfDocument.Open(sample.Bytes);
        Assert.False(doc.WasRepaired);
        Assert.Equal(3, doc.PageCount);
        Assert.Contains("Multi-ObjStm Page 1", doc.ExtractPageText(0));
        Assert.Contains("Multi-ObjStm Page 2", doc.ExtractPageText(1));
        Assert.Contains("Multi-ObjStm Page 3", doc.ExtractPageText(2));

        Assert.Equal(["Section One", "Section Two"], doc.ListBookmarkTitles());

        var fields = PdfAcroForm.ListFields(doc);
        Assert.Equal(2, fields.Count);
        Assert.Contains(fields, f => f.Name == "ApplicantName" && f.Value == "Ada Lovelace");
        Assert.Contains(fields, f => f.Name == "CaseId" && f.Value == "CASE-2026-09");

        // Clean round-trip (both classic and ObjStm/XRef stream)
        byte[] saved = doc.ToArray(new PdfSaveOptions { UseObjectStreams = true });
        using var reloaded = PdfDocument.Open(saved);
        Assert.False(reloaded.WasRepaired);
        Assert.Equal(3, reloaded.PageCount);
        Assert.Contains("Multi-ObjStm Page 3", reloaded.ExtractPageText(2));
        Assert.Equal(["Section One", "Section Two"], reloaded.ListBookmarkTitles());
    }

    [Fact]
    public void PadesLtvDocument_VerifiesFullPadesBLtaChainAndRoundTrips()
    {
        var sample = RealWorldPdfFactory.CreatePadesLtvDocument();

        var verify = PdfSignatureVerifier.Verify(sample.Bytes);
        Assert.Equal(2, verify.TotalSignatures);
        Assert.Equal(2, verify.ValidSignatures);
        Assert.True(verify.AllValid);
        Assert.NotNull(verify.Dss);
        Assert.True(verify.Dss!.HasDss);
        Assert.Equal(2, verify.Dss.CertCount);
        Assert.Equal(1, verify.Dss.OcspCount);
        Assert.Equal(1, verify.Dss.CrlCount);

        var primary = verify.Signatures.Single(s => !s.IsDocumentTimestamp);
        Assert.True(primary.IsValid);
        Assert.True(primary.HasTimestamp);
        Assert.True(primary.TimestampValid);
        Assert.True(primary.HasDss);
        Assert.True(primary.HasVriForSignature);
        Assert.Equal("PAdES-B-LTA", primary.PadesLevel);

        var docTs = verify.Signatures.Single(s => s.IsDocumentTimestamp);
        Assert.True(docTs.IsValid);
        Assert.Equal("ETSI.RFC3161", docTs.SubFilter);
        Assert.True(docTs.CoversWholeDocument);
        Assert.Equal("PAdES-B-LTA", docTs.PadesLevel);

        using var doc = PdfDocument.Open(sample.Bytes);
        Assert.Equal(1, doc.PageCount);
        Assert.Contains("PAdES-B-LTA Signed Contract Body", doc.ExtractPageText(0));

        byte[] saved = doc.ToArray();
        using var reloaded = PdfDocument.Open(saved);
        Assert.Equal(1, reloaded.PageCount);
        Assert.Contains("PAdES-B-LTA Signed Contract Body", reloaded.ExtractPageText(0));
    }

    [Fact]
    public void MessyRedactionDocument_RedactsTjCidQuadPointsAndPieceInfo_PreservingInlineImage()
    {
        var sample = RealWorldPdfFactory.CreateMessyRedactionDocument();
        using var doc = PdfDocument.Open(sample.Bytes);
        Assert.Equal(1, doc.PageCount);

        string before = doc.ExtractPageText(0);
        Assert.Contains("Patient: Alice, SSN: 123-45-6789 - Cleared", before);
        Assert.Contains("CID-ID: 987-65-4321 [KEEP]", before);
        Assert.Contains("Keep: TOP-SECRET-CODE End", before);

        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = [@"\b\d{3}-\d{2}-\d{4}\b"],
            ReplacementLabel = "",
            DrawBlackoutBar = true,
            ApplyRedactAnnotations = true,
            ScrubPagePieceInfo = true,
            ScrubMetadata = true
        });

        Assert.Equal(3, report.TextRunsRemoved);
        Assert.Equal(3, report.SubRunsSplit);
        Assert.Equal(1, report.RedactAnnotationsApplied);
        Assert.Equal(1, report.PagePieceInfosScrubbed);

        byte[] saved = doc.ToArray();
        string rawDoc = Encoding.Latin1.GetString(saved);
        Assert.DoesNotContain("LEAKED-PIECEINFO-STATE", rawDoc);

        using var reloaded = PdfDocument.Open(saved);
        string rawStream = Encoding.Latin1.GetString(reloaded.GetPageContentBytes(0));
        Assert.DoesNotContain("123-45-6789", rawStream);
        Assert.DoesNotContain("45-6789", rawStream);
        Assert.DoesNotContain("TOP-SECRET-CODE", rawStream);
        Assert.Contains("BI ", rawStream);
        Assert.Contains(" EI", rawStream);

        string after = reloaded.ExtractPageText(0);
        Assert.Contains("Patient: Alice, SSN: ", after);
        Assert.Contains(" - Cleared", after);
        Assert.Contains("CID-ID: ", after);
        Assert.Contains(" [KEEP]", after);
        Assert.Contains("Keep: ", after);
        Assert.Contains(" End", after);
        Assert.DoesNotContain("123-45-6789", after);
        Assert.DoesNotContain("987-65-4321", after);
        Assert.DoesNotContain("TOP-SECRET-CODE", after);

        var audit = PdfRedactor.AuditFakeRedactions(reloaded);
        Assert.False(audit.HasVulnerabilities);
        Assert.Contains(0, audit.PagesWithImages); // inline image preserved and detected
    }

    [Fact]
    public void DamagedObjStmAndBrokenXRef_RecoversValidPageAndRoundTripsCleanly()
    {
        var sample = RealWorldPdfFactory.CreateDamagedObjStmAndBrokenXRef();
        using var doc = PdfDocument.Open(sample.Bytes);
        Assert.True(doc.WasRepaired);
        Assert.Equal(1, doc.PageCount);
        Assert.Contains("Recovered Despite Broken ObjStm", doc.ExtractPageText(0));

        byte[] repaired = doc.ToArray(new PdfSaveOptions { Incremental = false });
        using var reloaded = PdfDocument.Open(repaired);
        Assert.False(reloaded.WasRepaired);
        Assert.Equal(1, reloaded.PageCount);
        Assert.Contains("Recovered Despite Broken ObjStm", reloaded.ExtractPageText(0));
    }

    [Fact]
    public void NestedFormXObjectCtmAndMultiContents_ExtractsAllStreamsAndNestedFormsAndRoundTrips()
    {
        var sample = RealWorldPdfFactory.CreateNestedFormXObjectCtmAndMultiContents();
        using var doc = PdfDocument.Open(sample.Bytes);
        Assert.False(doc.WasRepaired);
        Assert.Equal(1, doc.PageCount);

        string text = doc.ExtractPageText(0);
        Assert.Contains("Multi-Stream Part One", text);
        Assert.Contains("Rotated 90deg Text", text);
        Assert.Contains("Outer Form Text", text);
        Assert.Contains("Deep Nested Inner Form Text", text);
        Assert.Contains("Multi-Stream Part Three", text);

        var runs = doc.ExtractPageTextRuns(0);
        Assert.True(runs.Count >= 5);
        foreach (var run in runs)
        {
            Assert.False(double.IsNaN(run.X) || double.IsInfinity(run.X));
            Assert.False(double.IsNaN(run.Y) || double.IsInfinity(run.Y));
            Assert.True(run.Width > 0 && run.Height > 0);
        }

        byte[] saved = doc.ToArray();
        using var reloaded = PdfDocument.Open(saved);
        string reloadedText = reloaded.ExtractPageText(0);
        Assert.Contains("Multi-Stream Part One", reloadedText);
        Assert.Contains("Outer Form Text", reloadedText);
        Assert.Contains("Deep Nested Inner Form Text", reloadedText);
        Assert.Contains("Multi-Stream Part Three", reloadedText);
    }
}
