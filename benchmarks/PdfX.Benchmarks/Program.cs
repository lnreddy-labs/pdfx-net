using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Broadside;
using Broadside.Fonts;
using Broadside.Layout.Flow;
using Broadside.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using PdfX.Core.Document;
using PdfX.Core.IO;
using PdfX.Core.Redaction;
using PdfX.Core.Security;
using PdfX.Layout.Engine;
using UglyToad.PdfPig;

using BroadsideDoc = Broadside.PdfDocument;
using BroadsideOptions = Broadside.PdfOptions;
using BroadsideSaveOptions = Broadside.PdfSaveOptions;
using PdfPigDoc = UglyToad.PdfPig.PdfDocument;
using PdfSharpDoc = PdfSharp.Pdf.PdfDocument;
using PdfXDoc = PdfX.Core.Document.PdfDocument;
using PdfXSaveOptions = PdfX.Core.IO.PdfSaveOptions;

namespace PdfX.Benchmarks;

internal static class Program
{
    private sealed record BenchResult(
        string Scenario,
        string Library,
        int Iterations,
        double MedianMs,
        double MeanMs,
        double P95Ms,
        long MedianAllocBytes,
        double ThroughputOpsPerSec,
        string? ExtraMetric = null);

    public static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        bool quick = args.Any(a => a.Equals("--quick", StringComparison.OrdinalIgnoreCase));
        bool full = !quick;

        int fastWarmup = full ? 10 : 2;
        int fastIters = full ? 35 : 7;
        int medWarmup = full ? 6 : 2;
        int medIters = full ? 21 : 5;
        int heavyWarmup = full ? 4 : 1;
        int heavyIters = full ? 11 : 3;

        Console.WriteLine("# PdfX Performance Benchmark Suite");
        Console.WriteLine();
        PrintEnvironment(full);

        Console.WriteLine("Generating deterministic in-memory PDF fixtures...");
        var swFix = Stopwatch.StartNew();
        var fixtures = new BenchmarkFixtures();
        swFix.Stop();
        Console.WriteLine($"Fixtures ready in {swFix.ElapsedMilliseconds} ms:");
        Console.WriteLine($"- `Invoice10Pages`: {FormatSize(fixtures.Invoice10Pages.Length)} (10 pages)");
        Console.WriteLine($"- `Report100Pages`: {FormatSize(fixtures.Report100Pages.Length)} (100 pages)");
        Console.WriteLine($"- `Document250Pages`: {FormatSize(fixtures.Document250Pages.Length)} (250 pages)");
        Console.WriteLine($"- `BinaryHeavy10Pages`: {FormatSize(fixtures.BinaryHeavy10Pages.Length)} (10 pages + 4 MB binary stream)");
        Console.WriteLine($"- `TextHeavy50Pages`: {FormatSize(fixtures.TextHeavy50Pages.Length)} (50 pages)");
        Console.WriteLine($"- `MergeInputs10x10`: 10 x {FormatSize(fixtures.MergeInputs10x10[0].Length)} avg ({FormatSize(fixtures.MergeInputs10x10.Sum(x => x.Length))} total, 100 pages)");
        Console.WriteLine($"- `PiiAndFakeRedaction50Pages`: {FormatSize(fixtures.PiiAndFakeRedaction50Pages.Length)} (50 pages, 150 PII strings + 10 fake redactions)");
        Console.WriteLine($"- `EncryptedAes128_20Pages`: {FormatSize(fixtures.EncryptedAes128_20Pages.Length)} (20 pages, V=4 R=4 AES-128)");
        Console.WriteLine();

        // ------------------------------------------------------------------
        // 1. Parse & Inspect (10p / 100p / 250p)
        // ------------------------------------------------------------------
        RunParseInspectSection("1a. Parse & Inspect — Small (10-page Invoice)", fixtures.Invoice10Pages, 10, fastWarmup, fastIters);
        RunParseInspectSection("1b. Parse & Inspect — Medium (100-page Report)", fixtures.Report100Pages, 100, medWarmup, medIters);
        RunParseInspectSection("1c. Parse & Inspect — Large (250-page Document)", fixtures.Document250Pages, 250, heavyWarmup, heavyIters);
        RunParseInspectSection("1d. Parse & Inspect — Binary-Heavy (10 pages + 4 MB Stream)", fixtures.BinaryHeavy10Pages, 10, medWarmup, medIters);

        // ------------------------------------------------------------------
        // 2. Text Extraction / Interpretation (50-page text-heavy)
        // ------------------------------------------------------------------
        RunTextExtractionSection(fixtures.TextHeavy50Pages, 50, medWarmup, medIters);

        // ------------------------------------------------------------------
        // 3. Document Merge (10 x 10-page -> 100-page PDF)
        // ------------------------------------------------------------------
        RunMergeSection(fixtures.MergeInputs10x10, 100, heavyWarmup, heavyIters);

        // ------------------------------------------------------------------
        // 4. Incremental Save vs Full Rewrite (1-page stamp on 100-page PDF)
        // ------------------------------------------------------------------
        RunIncrementalVsFullSaveSection(fixtures.Report100Pages, medWarmup, medIters);

        // ------------------------------------------------------------------
        // 5. Content-Stream Redaction & Fake-Redaction Audit (50-page PII doc)
        // ------------------------------------------------------------------
        RunRedactionSection(fixtures.PiiAndFakeRedaction50Pages, 50, heavyWarmup, heavyIters);

        // ------------------------------------------------------------------
        // 6. Declarative Layout Composition (~50-page multi-table report)
        // ------------------------------------------------------------------
        RunLayoutCompositionSection(fixtures, full ? 2 : 1, full ? 7 : 3);

        // ------------------------------------------------------------------
        // 7. AES-128 Decryption + Open & Inspect (20-page encrypted doc)
        // ------------------------------------------------------------------
        RunAes128DecryptSection(fixtures.EncryptedAes128_20Pages, 20, medWarmup, medIters);

        Console.WriteLine("Benchmark suite completed successfully.");
        return 0;
    }

    private static void RunParseInspectSection(string title, byte[] pdfBytes, int expectedPages, int warmup, int iters)
    {
        Console.WriteLine($"## {title}");
        Console.WriteLine();

        var results = new List<BenchResult>
        {
            RunBenchmark(title, "PdfX", warmup, iters, () =>
            {
                using var doc = PdfXDoc.Open(pdfBytes);
                int count = doc.PageCount;
                var meta = doc.GetMetadata();
                if (count != expectedPages || string.IsNullOrEmpty(meta.Title))
                    throw new InvalidOperationException($"PdfX validation failed: pages={count}");
                return count;
            }, extraMetric: "Eager full-object parse + copy"),

            RunBenchmark(title, "Broadside", warmup, iters, () =>
            {
                using var doc = BroadsideDoc.Open(pdfBytes);
                int count = doc.Pages.Count;
                string? docTitle = doc.Information?.Title;
                if (count != expectedPages || string.IsNullOrEmpty(docTitle))
                    throw new InvalidOperationException($"Broadside validation failed: pages={count}");
                return count;
            }, extraMetric: "Lazy XRef/catalog parse"),

            RunBenchmark(title, "PdfPig", warmup, iters, () =>
            {
                using var doc = PdfPigDoc.Open(pdfBytes);
                int count = doc.NumberOfPages;
                string? docTitle = doc.Information.Title;
                if (count != expectedPages || string.IsNullOrEmpty(docTitle))
                    throw new InvalidOperationException($"PdfPig validation failed: pages={count}");
                return count;
            }, extraMetric: "Lazy page-tree parse"),

            RunBenchmark(title, "PDFsharp", warmup, iters, () =>
            {
                using var ms = new MemoryStream(pdfBytes, writable: false);
                using var doc = PdfReader.Open(ms, PdfDocumentOpenMode.Import);
                int count = doc.PageCount;
                string docTitle = doc.Info.Title;
                if (count != expectedPages || string.IsNullOrEmpty(docTitle))
                    throw new InvalidOperationException($"PDFsharp validation failed: pages={count}");
                return count;
            }, extraMetric: "Import mode (eager xref + objects)")
        };

        PrintMarkdownTable(results, baselineLibrary: "PdfX", extraColHeader: "Parse Model");
    }

    private static void RunTextExtractionSection(byte[] pdfBytes, int expectedPages, int warmup, int iters)
    {
        const string title = "2. Text Extraction / Interpretation (50-page Text-Heavy Document)";
        Console.WriteLine($"## {title}");
        Console.WriteLine();

        int pdfxChars = 0, broadsideChars = 0, pdfPigChars = 0;

        // End-to-end (Open + Extract all 50 pages)
        var results = new List<BenchResult>
        {
            RunBenchmark(title, "PdfX", warmup, iters, () =>
            {
                using var doc = PdfXDoc.Open(pdfBytes);
                string text = doc.ExtractText();
                pdfxChars = text.Length;
                if (doc.PageCount != expectedPages || text.Length < 50_000)
                    throw new InvalidOperationException($"PdfX text extraction failed: chars={text.Length}");
                return text.Length;
            }, extraMetric: null),

            RunBenchmark(title, "Broadside", warmup, iters, () =>
            {
                using var doc = BroadsideDoc.Open(pdfBytes);
                var sb = new StringBuilder(131072);
                for (int i = 0; i < doc.Pages.Count; i++)
                {
                    sb.Append(doc.Pages[i].ExtractText().PlainText);
                    sb.Append('\n');
                }
                broadsideChars = sb.Length;
                if (doc.Pages.Count != expectedPages || sb.Length < 50_000)
                    throw new InvalidOperationException($"Broadside text extraction failed: chars={sb.Length}");
                return sb.Length;
            }, extraMetric: null),

            RunBenchmark(title, "PdfPig", warmup, iters, () =>
            {
                using var doc = PdfPigDoc.Open(pdfBytes);
                var sb = new StringBuilder(131072);
                for (int i = 1; i <= doc.NumberOfPages; i++)
                {
                    sb.Append(doc.GetPage(i).Text);
                    sb.Append('\n');
                }
                pdfPigChars = sb.Length;
                if (doc.NumberOfPages != expectedPages || sb.Length < 50_000)
                    throw new InvalidOperationException($"PdfPig text extraction failed: chars={sb.Length}");
                return sb.Length;
            }, extraMetric: null)
        };

        results[0] = results[0] with { ExtraMetric = $"{pdfxChars:N0} chars ({expectedPages / (results[0].MedianMs / 1000.0):N0} pg/s)" };
        results[1] = results[1] with { ExtraMetric = $"{broadsideChars:N0} chars ({expectedPages / (results[1].MedianMs / 1000.0):N0} pg/s)" };
        results[2] = results[2] with { ExtraMetric = $"{pdfPigChars:N0} chars ({expectedPages / (results[2].MedianMs / 1000.0):N0} pg/s)" };

        PrintMarkdownTable(results, baselineLibrary: "PdfX", extraColHeader: "Extracted / Pages/sec");
    }

    private static void RunMergeSection(byte[][] inputs, int expectedPages, int warmup, int iters)
    {
        const string title = "3. Document Merge (10 x 10-page PDFs -> 100-page Output)";
        Console.WriteLine($"## {title}");
        Console.WriteLine();

        int pdfxOutBytes = 0, broadsideOutBytes = 0, pdfSharpOutBytes = 0;

        var results = new List<BenchResult>
        {
            RunBenchmark(title, "PdfX", warmup, iters, () =>
            {
                var docs = new List<PdfXDoc>(inputs.Length);
                try
                {
                    foreach (var bytes in inputs)
                        docs.Add(PdfXDoc.Open(bytes));
                    using var merged = PdfPageOperations.Merge(docs);
                    byte[] output = merged.ToArray();
                    pdfxOutBytes = output.Length;
                    if (merged.PageCount != expectedPages || output.Length < 10_000)
                        throw new InvalidOperationException($"PdfX merge failed: pages={merged.PageCount}");
                    return output.Length;
                }
                finally
                {
                    foreach (var d in docs) d.Dispose();
                }
            }),

            RunBenchmark(title, "Broadside", warmup, iters, () =>
            {
                var docs = new List<BroadsideDoc>(inputs.Length);
                try
                {
                    foreach (var bytes in inputs)
                        docs.Add(BroadsideDoc.Open(bytes));
                    using var merged = BroadsideDoc.Merge(docs);
                    using var ms = new MemoryStream(131072);
                    merged.Save(ms);
                    broadsideOutBytes = (int)ms.Length;
                    if (merged.Pages.Count != expectedPages || ms.Length < 10_000)
                        throw new InvalidOperationException($"Broadside merge failed: pages={merged.Pages.Count}");
                    return broadsideOutBytes;
                }
                finally
                {
                    foreach (var d in docs) d.Dispose();
                }
            }),

            RunBenchmark(title, "PDFsharp", warmup, iters, () =>
            {
                using var output = new PdfSharpDoc();
                foreach (var bytes in inputs)
                {
                    using var srcMs = new MemoryStream(bytes, writable: false);
                    using var src = PdfReader.Open(srcMs, PdfDocumentOpenMode.Import);
                    for (int i = 0; i < src.PageCount; i++)
                        output.AddPage(src.Pages[i]);
                }
                int mergedPageCount = output.PageCount;
                using var outMs = new MemoryStream(131072);
                output.Save(outMs, closeStream: false);
                pdfSharpOutBytes = (int)outMs.Length;
                if (mergedPageCount != expectedPages || outMs.Length < 10_000)
                    throw new InvalidOperationException($"PDFsharp merge failed: pages={mergedPageCount}");
                return pdfSharpOutBytes;
            })
        };

        results[0] = results[0] with { ExtraMetric = $"{FormatSize(pdfxOutBytes)} output" };
        results[1] = results[1] with { ExtraMetric = $"{FormatSize(broadsideOutBytes)} output" };
        results[2] = results[2] with { ExtraMetric = $"{FormatSize(pdfSharpOutBytes)} output" };

        PrintMarkdownTable(results, baselineLibrary: "PdfX", extraColHeader: "Output Size");
    }

    private static void RunIncrementalVsFullSaveSection(byte[] report100Bytes, int warmup, int iters)
    {
        const string title = "4. Incremental Save vs Full Rewrite (Modify 1 Page of 100-page PDF)";
        Console.WriteLine($"## {title}");
        Console.WriteLine();

        int pdfxIncTotal = 0, pdfxIncDelta = 0, pdfxFullTotal = 0;
        int broadsideIncTotal = 0, broadsideIncDelta = 0, broadsideFullTotal = 0;
        int pdfSharpFullTotal = 0;

        // Measure modify + save on an already-open document (isolating save path),
        // AND also open + modify + save so both save-only and end-to-end are visible.
        // Here we measure Open + Modify Page 1 + Save (realistic single-request edit workflow),
        // and also report exact output & appended byte deltas.
        var results = new List<BenchResult>
        {
            RunBenchmark(title, "PdfX (Incremental)", warmup, iters, () =>
            {
                using var doc = PdfXDoc.Open(report100Bytes);
                doc.AppendPageContent(0, "0.75 0.1 0.1 rg BT /F2 11 Tf 410 765 Td (APPROVED 2026-12-19) Tj ET");
                var res = doc.SaveDetailed(new PdfXSaveOptions { Incremental = true });
                if (!res.UsedIncrementalSave)
                    throw new InvalidOperationException("PdfX did not use incremental save.");
                pdfxIncTotal = res.Bytes.Length;
                pdfxIncDelta = res.AppendedBytes;
                return res.Bytes.Length;
            }),

            RunBenchmark(title, "PdfX (Full Rewrite)", warmup, iters, () =>
            {
                using var doc = PdfXDoc.Open(report100Bytes);
                doc.AppendPageContent(0, "0.75 0.1 0.1 rg BT /F2 11 Tf 410 765 Td (APPROVED 2026-12-19) Tj ET");
                var res = doc.SaveDetailed(new PdfXSaveOptions { Incremental = false });
                pdfxFullTotal = res.Bytes.Length;
                return res.Bytes.Length;
            }),

            RunBenchmark(title, "Broadside (Incremental)", warmup, iters, () =>
            {
                using var doc = BroadsideDoc.Open(report100Bytes);
                var font = doc.GetStandard14Font(Standard14Font.HelveticaBold);
                var stamp = PdfStamp.FromText("APPROVED 2026-12-19", font, 11);
                doc.Stamp(stamp, 0..1);
                using var ms = new MemoryStream(report100Bytes.Length + 8192);
                doc.Save(ms, new BroadsideSaveOptions().WithIncrementalUpdate(true));
                broadsideIncTotal = (int)ms.Length;
                broadsideIncDelta = Math.Max(0, broadsideIncTotal - report100Bytes.Length);
                return broadsideIncTotal;
            }),

            RunBenchmark(title, "Broadside (Full Rewrite)", warmup, iters, () =>
            {
                using var doc = BroadsideDoc.Open(report100Bytes);
                var font = doc.GetStandard14Font(Standard14Font.HelveticaBold);
                var stamp = PdfStamp.FromText("APPROVED 2026-12-19", font, 11);
                doc.Stamp(stamp, 0..1);
                using var ms = new MemoryStream(report100Bytes.Length + 8192);
                doc.Save(ms, new BroadsideSaveOptions().WithIncrementalUpdate(false));
                broadsideFullTotal = (int)ms.Length;
                return broadsideFullTotal;
            }),

            RunBenchmark(title, "PDFsharp (Full Rewrite)", warmup, iters, () =>
            {
                using var srcMs = new MemoryStream(report100Bytes, writable: false);
                using var doc = PdfReader.Open(srcMs, PdfDocumentOpenMode.Modify);
                doc.Info.Subject = "APPROVED 2026-12-19";
                doc.Pages[0].Rotate = 0;
                using var outMs = new MemoryStream(report100Bytes.Length + 8192);
                doc.Save(outMs, closeStream: false);
                pdfSharpFullTotal = (int)outMs.Length;
                return pdfSharpFullTotal;
            })
        };

        results[0] = results[0] with { ExtraMetric = $"+{FormatSize(pdfxIncDelta)} appended ({FormatSize(pdfxIncTotal)} total)" };
        results[1] = results[1] with { ExtraMetric = $"{FormatSize(pdfxFullTotal)} rewritten" };
        results[2] = results[2] with { ExtraMetric = $"+{FormatSize(broadsideIncDelta)} appended ({FormatSize(broadsideIncTotal)} total)" };
        results[3] = results[3] with { ExtraMetric = $"{FormatSize(broadsideFullTotal)} rewritten" };
        results[4] = results[4] with { ExtraMetric = $"{FormatSize(pdfSharpFullTotal)} rewritten" };

        PrintMarkdownTable(results, baselineLibrary: "PdfX (Incremental)", extraColHeader: "Written / Appended Bytes");

        // Also isolate Save-Only (pre-opened, pre-modified doc) for PdfX Incremental vs PdfX Full Rewrite
        Console.WriteLine("### 4b. Save-Only Isolation (Pre-Opened & Modified 100-page PdfX Document)");
        Console.WriteLine();

        using var preModDoc = PdfXDoc.Open(report100Bytes);
        preModDoc.AppendPageContent(0, "0.75 0.1 0.1 rg BT /F2 11 Tf 410 765 Td (APPROVED 2026-12-19) Tj ET");

        var saveOnly = new List<BenchResult>
        {
            RunBenchmark("Save-Only", "PdfX Incremental Save", warmup, iters * 2, () =>
            {
                var res = preModDoc.SaveDetailed(new PdfXSaveOptions { Incremental = true });
                return res.Bytes.Length;
            }, extraMetric: $"+{FormatSize(pdfxIncDelta)} appended (orig {FormatSize(report100Bytes.Length)} copied verbatim)"),

            RunBenchmark("Save-Only", "PdfX Full Rewrite Save", warmup, iters * 2, () =>
            {
                var res = preModDoc.SaveDetailed(new PdfXSaveOptions { Incremental = false });
                return res.Bytes.Length;
            }, extraMetric: $"{FormatSize(pdfxFullTotal)} re-serialized (mark-and-sweep GC + XRef rebuild)")
        };

        PrintMarkdownTable(saveOnly, baselineLibrary: "PdfX Incremental Save", extraColHeader: "Serialization Delta");
    }

    private static void RunRedactionSection(byte[] piiPdfBytes, int expectedPages, int warmup, int iters)
    {
        const string title = "5. Content-Stream Redaction & Fake-Redaction Audit (50-page PII Document)";
        Console.WriteLine($"## {title}");
        Console.WriteLine();

        const string ssnPattern = @"\b\d{3}-\d{2}-\d{4}\b";
        const string emailPattern = @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}";

        int auditFindings = 0, darkRects = 0;
        int pdfxRemoved = 0, broadsideRemoved = 0;

        var results = new List<BenchResult>
        {
            RunBenchmark(title, "PdfX (Fake-Redaction Audit)", warmup, iters, () =>
            {
                using var doc = PdfXDoc.Open(piiPdfBytes);
                var audit = PdfRedactor.AuditFakeRedactions(doc);
                auditFindings = audit.Findings.Count;
                darkRects = audit.DarkRectanglesInspected;
                if (audit.PagesScanned != expectedPages || audit.Findings.Count != 10)
                    throw new InvalidOperationException($"Expected 10 fake-redaction findings, got {audit.Findings.Count}");
                return audit.Findings.Count;
            }),

            RunBenchmark(title, "PdfX (Audit + PII Redact + Save)", warmup, iters, () =>
            {
                using var doc = PdfXDoc.Open(piiPdfBytes);
                var audit = PdfRedactor.AuditFakeRedactions(doc);
                var redReport = PdfRedactor.Redact(doc, new RedactionOptions
                {
                    Patterns = [ssnPattern, emailPattern],
                    ScrubMetadata = true,
                    DrawBlackoutBar = true
                });
                byte[] output = doc.ToArray();
                pdfxRemoved = redReport.TextRunsRemoved;
                if (audit.Findings.Count != 10 || redReport.TextRunsRemoved < 150)
                    throw new InvalidOperationException($"PdfX redaction count unexpected: {redReport.TextRunsRemoved}");
                return output.Length;
            }),

            RunBenchmark(title, "PdfX (PII Redact + Save)", warmup, iters, () =>
            {
                using var doc = PdfXDoc.Open(piiPdfBytes);
                var redReport = PdfRedactor.Redact(doc, new RedactionOptions
                {
                    Patterns = [ssnPattern, emailPattern],
                    ScrubMetadata = true,
                    DrawBlackoutBar = true
                });
                byte[] output = doc.ToArray();
                pdfxRemoved = redReport.TextRunsRemoved;
                if (redReport.TextRunsRemoved < 150)
                    throw new InvalidOperationException($"PdfX redaction count unexpected: {redReport.TextRunsRemoved}");
                return output.Length;
            }),

            RunBenchmark(title, "Broadside (PII Redact + Save)", warmup, iters, () =>
            {
                using var doc = BroadsideDoc.Open(piiPdfBytes);
                var queries = new[]
                {
                    TextQuery.FromRegex(ssnPattern),
                    TextQuery.FromRegex(emailPattern)
                };
                var redResult = doc.Redact(queries);
                using var ms = new MemoryStream(piiPdfBytes.Length);
                doc.Save(ms, redResult.CreateSaveOptions());
                broadsideRemoved = redResult.GlyphsRemoved;
                if (redResult.GlyphsRemoved < 150)
                    throw new InvalidOperationException($"Broadside redaction count unexpected: {redResult.GlyphsRemoved}");
                return (int)ms.Length;
            })
        };

        // Post-validation: verify neither redacted output contains surviving SSN or email text
        {
            using var verifyPdfX = PdfXDoc.Open(piiPdfBytes);
            PdfRedactor.Redact(verifyPdfX, new RedactionOptions { Patterns = [ssnPattern, emailPattern] });
            byte[] redactedBytes = verifyPdfX.ToArray();
            using var reopened = PdfXDoc.Open(redactedBytes);
            string after = reopened.ExtractText();
            if (after.Contains("northwind-example.org", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("PdfX redaction leaked email!");
        }
        {
            using var verifyBs = BroadsideDoc.Open(piiPdfBytes);
            verifyBs.Redact([TextQuery.FromRegex(ssnPattern), TextQuery.FromRegex(emailPattern)]);
            using var ms = new MemoryStream();
            verifyBs.Save(ms);
            using var reopened = BroadsideDoc.Open(ms.ToArray());
            string page0 = reopened.Pages[0].ExtractText().PlainText;
            if (page0.Contains("northwind-example.org", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Broadside redaction leaked email!");
        }

        results[0] = results[0] with { ExtraMetric = $"{auditFindings} leaks caught ({darkRects} dark rects)" };
        results[1] = results[1] with { ExtraMetric = $"{auditFindings} leaks + {pdfxRemoved} PII runs excised" };
        results[2] = results[2] with { ExtraMetric = $"{pdfxRemoved} PII runs excised" };
        results[3] = results[3] with { ExtraMetric = $"{broadsideRemoved:N0} glyphs excised" };

        PrintMarkdownTable(results, baselineLibrary: "PdfX (PII Redact + Save)", extraColHeader: "Verified Findings / Redactions");
    }

    private static void RunLayoutCompositionSection(BenchmarkFixtures fixtures, int warmup, int iters)
    {
        const string title = "6. Declarative Layout Composition (Multi-Table Ledger Report, 1,580 Rows)";
        Console.WriteLine($"## {title}");
        Console.WriteLine();

        int pdfxPages = 0, pdfxBytes = 0;
        int broadsidePages = 0, broadsideBytes = 0;

        var results = new List<BenchResult>
        {
            RunBenchmark(title, "PdfX.Layout", warmup, iters, () =>
            {
                using var doc = LayoutEngine.Render(fixtures.LayoutReportSpec);
                pdfxPages = doc.PageCount;
                byte[] bytes = doc.ToArray();
                pdfxBytes = bytes.Length;
                if (pdfxPages < 35 || pdfxBytes < 10_000)
                    throw new InvalidOperationException($"PdfX.Layout produced unexpected output: pages={pdfxPages}");
                return pdfxBytes;
            }),

            RunBenchmark(title, "Broadside.Layout (Untagged)", warmup, iters, () =>
            {
                using var doc = BroadsideDoc.Create(builder =>
                {
                    builder
                        .WithTitle("Enterprise Multi-Table Ledger Report")
                        .WithAuthor("PdfX.Benchmarks")
                        .WithTagging(false)
                        .Section(sec =>
                        {
                            sec.Size(Length.Points(595.28), Length.Points(841.89))
                               .Margins(Length.Points(42))
                               .Content(c =>
                               {
                                   foreach (var s in fixtures.LayoutReportSections)
                                   {
                                       c.Heading(2, s.Heading);
                                       c.Paragraph(s.IntroParagraph);
                                       c.Table(t =>
                                       {
                                           t.Columns(
                                               ColumnWidth.Proportional(1.0),
                                               ColumnWidth.Proportional(1.2),
                                               ColumnWidth.Proportional(2.3),
                                               ColumnWidth.Proportional(1.1),
                                               ColumnWidth.Proportional(1.0));
                                           t.Header(h =>
                                           {
                                               foreach (var col in s.Columns)
                                                   h.HeaderCell(col);
                                           });
                                           foreach (var row in s.Rows)
                                           {
                                               t.Row(row[0], row[1], row[2], row[3], row[4]);
                                           }
                                       }).RepeatHeaderRows(true);
                                   }
                               });
                        });
                });

                broadsidePages = doc.Pages.Count;
                using var ms = new MemoryStream(131072);
                doc.Save(ms);
                broadsideBytes = (int)ms.Length;
                if (broadsidePages < 20 || broadsideBytes < 10_000)
                    throw new InvalidOperationException($"Broadside.Layout produced unexpected output: pages={broadsidePages}");
                return broadsideBytes;
            })
        };

        results[0] = results[0] with { ExtraMetric = $"{pdfxPages} pages, {FormatSize(pdfxBytes)} (Standard-14)" };
        results[1] = results[1] with { ExtraMetric = $"{broadsidePages} pages, {FormatSize(broadsideBytes)} (Flow layout)" };

        PrintMarkdownTable(results, baselineLibrary: "PdfX.Layout", extraColHeader: "Pages & Output Size");
    }

    private static void RunAes128DecryptSection(byte[] encryptedBytes, int expectedPages, int warmup, int iters)
    {
        const string title = "7. AES-128 Decryption + Open & Inspect (20-page Encrypted PDF)";
        Console.WriteLine($"## {title}");
        Console.WriteLine();

        var results = new List<BenchResult>
        {
            RunBenchmark(title, "PdfX", warmup, iters, () =>
            {
                using var doc = PdfXDoc.Open(encryptedBytes);
                if (!PdfSecurityHandler.TryUnlock(doc, BenchmarkFixtures.EncryptedUserPassword))
                    throw new InvalidOperationException("PdfX failed to unlock AES-128 PDF.");
                int count = doc.PageCount;
                string p1 = doc.ExtractPageText(0);
                if (count != expectedPages || !p1.Contains("Board Packet Page 1", StringComparison.Ordinal))
                    throw new InvalidOperationException($"PdfX AES-128 validation failed: pages={count}");
                return p1.Length;
            }, extraMetric: "Eager full-doc decrypt + p1 text"),

            RunBenchmark(title, "Broadside", warmup, iters, () =>
            {
                var opts = new BroadsideOptions().WithPassword(BenchmarkFixtures.EncryptedUserPassword);
                using var doc = BroadsideDoc.Open(encryptedBytes, opts);
                int count = doc.Pages.Count;
                string p1 = doc.Pages[0].ExtractText().PlainText;
                if (count != expectedPages || !p1.Contains("Board Packet Page 1", StringComparison.Ordinal))
                    throw new InvalidOperationException($"Broadside AES-128 validation failed: pages={count}");
                return p1.Length;
            }, extraMetric: "Lazy decrypt + p1 text"),

            RunBenchmark(title, "PdfPig", warmup, iters, () =>
            {
                var opts = new ParsingOptions { Password = BenchmarkFixtures.EncryptedUserPassword };
                using var doc = PdfPigDoc.Open(encryptedBytes, opts);
                int count = doc.NumberOfPages;
                string p1 = doc.GetPage(1).Text;
                if (count != expectedPages || !p1.Contains("Board Packet Page 1", StringComparison.Ordinal))
                    throw new InvalidOperationException($"PdfPig AES-128 validation failed: pages={count}");
                return p1.Length;
            }, extraMetric: "Lazy decrypt + p1 text"),

            RunBenchmark(title, "PDFsharp", warmup, iters, () =>
            {
                using var ms = new MemoryStream(encryptedBytes, writable: false);
                using var doc = PdfReader.Open(ms, BenchmarkFixtures.EncryptedUserPassword, PdfDocumentOpenMode.Import);
                int count = doc.PageCount;
                string docTitle = doc.Info.Title;
                if (count != expectedPages || !docTitle.Contains("Encrypted", StringComparison.Ordinal))
                    throw new InvalidOperationException($"PDFsharp AES-128 validation failed: pages={count}");
                return count;
            }, extraMetric: "Decrypt + inspect (no text extractor)")
        };

        PrintMarkdownTable(results, baselineLibrary: "PdfX", extraColHeader: "Scope / Notes");
    }

    private static BenchResult RunBenchmark(
        string scenario,
        string library,
        int warmupIterations,
        int measuredIterations,
        Func<int> action,
        string? extraMetric = null)
    {
        // Warmup (also validates correctness before timing)
        int sink = 0;
        for (int i = 0; i < warmupIterations; i++)
            sink ^= action();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var timesMs = new double[measuredIterations];
        var allocs = new long[measuredIterations];

        for (int i = 0; i < measuredIterations; i++)
        {
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            sink ^= action();
            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();

            timesMs[i] = elapsed.TotalMilliseconds;
            allocs[i] = Math.Max(0, allocAfter - allocBefore);
        }

        // Prevent dead-code elimination
        if (sink == int.MinValue) Console.Write("");

        Array.Sort(timesMs);
        Array.Sort(allocs);

        double medianMs = Percentile(timesMs, 0.50);
        double meanMs = timesMs.Average();
        double p95Ms = Percentile(timesMs, 0.95);
        long medianAlloc = allocs[allocs.Length / 2];
        double throughput = medianMs > 0 ? 1000.0 / medianMs : 0;

        return new BenchResult(
            Scenario: scenario,
            Library: library,
            Iterations: measuredIterations,
            MedianMs: medianMs,
            MeanMs: meanMs,
            P95Ms: p95Ms,
            MedianAllocBytes: medianAlloc,
            ThroughputOpsPerSec: throughput,
            ExtraMetric: extraMetric);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];
        double pos = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(pos);
        int hi = (int)Math.Ceiling(pos);
        double frac = pos - lo;
        return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
    }

    private static void PrintMarkdownTable(IReadOnlyList<BenchResult> results, string baselineLibrary, string extraColHeader)
    {
        var baseline = results.FirstOrDefault(r => r.Library == baselineLibrary) ?? results[0];
        double baseMs = Math.Max(baseline.MedianMs, 0.0001);

        Console.WriteLine($"| Library | Median | Mean | P95 | Allocated | Throughput | vs {baselineLibrary} | {extraColHeader} |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---|");

        foreach (var r in results)
        {
            double ratio = r.MedianMs / baseMs;
            string ratioStr = r.Library == baseline.Library
                ? "1.00x (baseline)"
                : ratio < 1.0
                    ? $"{ratio:F2}x ({1.0 / ratio:F2}x faster)"
                    : $"{ratio:F2}x ({ratio:F2}x slower)";

            Console.WriteLine(
                $"| {r.Library} | {FormatMs(r.MedianMs)} | {FormatMs(r.MeanMs)} | {FormatMs(r.P95Ms)} | {FormatSize(r.MedianAllocBytes)} | {FormatOps(r.ThroughputOpsPerSec)} | {ratioStr} | {r.ExtraMetric ?? "-"} |");
        }
        Console.WriteLine();
    }

    private static void PrintEnvironment(bool full)
    {
        string pdfxVer = typeof(PdfXDoc).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                         ?? typeof(PdfXDoc).Assembly.GetName().Version?.ToString() ?? "unknown";
        string broadsideVer = typeof(BroadsideDoc).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                              ?? typeof(BroadsideDoc).Assembly.GetName().Version?.ToString() ?? "unknown";
        string pdfPigVer = typeof(PdfPigDoc).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                           ?? typeof(PdfPigDoc).Assembly.GetName().Version?.ToString() ?? "unknown";
        string pdfSharpVer = typeof(PdfSharpDoc).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                             ?? typeof(PdfSharpDoc).Assembly.GetName().Version?.ToString() ?? "unknown";

        Console.WriteLine($"- **Mode:** {(full ? "Full (`--full`)" : "Quick (`--quick`)")}");
        Console.WriteLine($"- **Runtime:** {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.RuntimeIdentifier}, {RuntimeInformation.ProcessArchitecture})");
        Console.WriteLine($"- **OS:** {RuntimeInformation.OSDescription}");
        Console.WriteLine($"- **Logical CPUs:** {Environment.ProcessorCount}");
        Console.WriteLine($"- **GC Mode:** {(System.Runtime.GCSettings.IsServerGC ? "Server" : "Workstation")}");
        Console.WriteLine($"- **Libraries:** PdfX `{pdfxVer}`, Broadside `{broadsideVer}`, PdfPig `{pdfPigVer}`, PDFsharp `{pdfSharpVer}`");
        Console.WriteLine();
    }

    private static string FormatMs(double ms) => ms switch
    {
        < 1.0 => $"{ms:F3} ms",
        < 100.0 => $"{ms:F2} ms",
        _ => $"{ms:F1} ms"
    };

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes / (1024.0 * 1024.0):F2} MB"
    };

    private static string FormatOps(double ops) => ops switch
    {
        >= 1000 => $"{ops:N0} ops/s",
        >= 10 => $"{ops:F1} ops/s",
        _ => $"{ops:F2} ops/s"
    };
}
