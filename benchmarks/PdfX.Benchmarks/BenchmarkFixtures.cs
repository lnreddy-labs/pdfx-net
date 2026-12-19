using System.Globalization;
using System.Text;
using PdfX.Core.Document;
using PdfX.Core.IO;
using PdfX.Core.Security;
using PdfX.Core.Syntax;
using PdfX.Layout;

namespace PdfX.Benchmarks;

internal sealed class ReportSectionData
{
    public required string Heading { get; init; }
    public required string IntroParagraph { get; init; }
    public required IReadOnlyList<string> Columns { get; init; }
    public required IReadOnlyList<double> ColumnWeights { get; init; }
    public required IReadOnlyList<IReadOnlyList<string>> Rows { get; init; }
}

internal sealed class BenchmarkFixtures
{
    public const string EncryptedUserPassword = "bench-user-pass";
    public const string EncryptedOwnerPassword = "bench-owner-pass";

    public byte[] Invoice10Pages { get; }
    public byte[] Report100Pages { get; }
    public byte[] Document250Pages { get; }
    public byte[] BinaryHeavy10Pages { get; }
    public byte[] TextHeavy50Pages { get; }
    public byte[][] MergeInputs10x10 { get; }
    public byte[] PiiAndFakeRedaction50Pages { get; }
    public byte[] EncryptedAes128_20Pages { get; }

    public IReadOnlyList<ReportSectionData> LayoutReportSections { get; }
    public DocumentSpec LayoutReportSpec { get; }

    public BenchmarkFixtures()
    {
        Invoice10Pages = BuildStructuredPdf(
            pageCount: 10,
            title: "Acme Cloud Services - Q4 Invoice Bundle",
            author: "PdfX Benchmark Generator",
            subject: "10-Page Structured Invoice Fixture",
            linesPerPage: 26,
            mode: FixtureKind.Invoice);

        Report100Pages = BuildStructuredPdf(
            pageCount: 100,
            title: "Annual Engineering & Financial Performance Report",
            author: "PdfX Benchmark Generator",
            subject: "100-Page Structured Report Fixture",
            linesPerPage: 30,
            mode: FixtureKind.Report);

        Document250Pages = BuildStructuredPdf(
            pageCount: 250,
            title: "Enterprise Systems Reference Manual",
            author: "PdfX Benchmark Generator",
            subject: "250-Page Large Document Fixture",
            linesPerPage: 28,
            mode: FixtureKind.Report);

        BinaryHeavy10Pages = BuildBinaryHeavyPdf(pageCount: 10, payloadBytesPerAttachment: 4 * 1024 * 1024);

        TextHeavy50Pages = BuildStructuredPdf(
            pageCount: 50,
            title: "Distributed PDF Processing Architecture Treatise",
            author: "PdfX Benchmark Generator",
            subject: "50-Page Text-Heavy Extraction Fixture",
            linesPerPage: 36,
            mode: FixtureKind.TextHeavy);

        MergeInputs10x10 = new byte[10][];
        for (int i = 0; i < 10; i++)
        {
            MergeInputs10x10[i] = BuildStructuredPdf(
                pageCount: 10,
                title: $"Regional Ledger Packet #{i + 1:D2}",
                author: $"Division {i + 1}",
                subject: "10-Page Merge Source Document",
                linesPerPage: 22,
                mode: FixtureKind.Invoice,
                docSeed: i + 1);
        }

        PiiAndFakeRedaction50Pages = BuildPiiAndFakeRedactionPdf(pageCount: 50);

        EncryptedAes128_20Pages = BuildEncryptedAes128Pdf(pageCount: 20);

        LayoutReportSections = BuildLayoutReportSections(sectionCount: 10, rowsPerSection: 158);
        LayoutReportSpec = BuildDocumentSpec(LayoutReportSections);
    }

    private enum FixtureKind
    {
        Invoice,
        Report,
        TextHeavy
    }

    private static byte[] BuildStructuredPdf(
        int pageCount,
        string title,
        string author,
        string subject,
        int linesPerPage,
        FixtureKind mode,
        int docSeed = 1)
    {
        using var doc = PdfDocument.Create();
        doc.SetMetadata(new PdfMetadata
        {
            Title = title,
            Author = author,
            Subject = subject,
            Creator = "PdfX.Benchmarks",
            Producer = "PdfX Benchmark Fixture Builder"
        });

        var resources = CreateSharedResources(doc);
        var pagesRef = doc.PagesRootRef!;
        var pagesDict = (PdfDictionary)doc.Resolve(pagesRef)!;
        var kids = (PdfArray)doc.Resolve(pagesDict["Kids"])!;

        var sb = new StringBuilder(4096);
        for (int p = 0; p < pageCount; p++)
        {
            sb.Clear();
            // Header rule and title
            sb.AppendLine("q 0.14 0.32 0.62 rg 42 798 511 22 re f Q");
            sb.AppendLine($"BT /F2 11 Tf 1 1 1 rg 50 805 Td ({Escape($"{title} - Page {p + 1} of {pageCount}")}) Tj ET");
            sb.AppendLine("q 0.80 0.84 0.90 RG 0.75 w 42 786 m 553 786 l S Q");

            double y = 768;
            if (mode == FixtureKind.Invoice)
            {
                sb.AppendLine($"BT /F2 10 Tf 0.1 0.12 0.16 rg 42 {F(y)} Td ({Escape($"Invoice Batch #{docSeed:D2}-{p + 1:D4} | Billing Period: 2026-Q4 | Currency: USD")}) Tj ET");
                y -= 20;
                sb.AppendLine("q 0.93 0.95 0.98 rg 42 732 511 16 re f Q");
                sb.AppendLine("BT /F2 9 Tf 0.1 0.12 0.16 rg 48 737 Td (SKU) Tj 95 0 Td (Service Description) Tj 240 0 Td (Qty) Tj 55 0 Td (Unit Price) Tj 65 0 Td (Total) Tj ET");
                y = 716;

                for (int row = 0; row < linesPerPage; row++)
                {
                    int idx = (docSeed * 1000) + (p * linesPerPage) + row + 1;
                    int qty = (idx % 12) + 1;
                    decimal unit = 19.50m + ((idx * 7) % 140);
                    decimal total = qty * unit;
                    string line = $"SKU-{idx:D5}   Managed PDF Processing Compute Tier {(idx % 4) + 1}   {qty,4}   ${unit,7:F2}   ${total,9:F2}";
                    sb.AppendLine($"BT /F1 9 Tf 0.15 0.18 0.22 rg 48 {F(y)} Td ({Escape(line)}) Tj ET");
                    y -= 22;
                }
            }
            else if (mode == FixtureKind.TextHeavy)
            {
                sb.AppendLine($"BT /F2 12 Tf 0.1 0.14 0.22 rg 42 {F(y)} Td ({Escape($"Section {p + 1}. Stream Decoding, Font Metrics, and Content-Stream Architecture")}) Tj ET");
                y -= 22;

                for (int line = 0; line < linesPerPage; line++)
                {
                    int n = (p * linesPerPage) + line + 1;
                    string prose = (line % 4) switch
                    {
                        0 => $"Paragraph {n:D4}: Modern PDF parsers traverse cross-reference tables and compressed object streams cleanly.",
                        1 => $"Line {n:D4}: Accurate text extraction requires tracking CTM transforms, text matrices, and ToUnicode CMaps.",
                        2 => $"Note {n:D4}: Incremental updates append dirty indirect objects while preserving prior signature byte ranges.",
                        _ => $"Record {n:D4}: Deterministic serialization enables reproducible builds, diffable fixtures, and fast verification."
                    };
                    sb.AppendLine($"BT /F1 9.5 Tf 0.12 0.15 0.20 rg 42 {F(y)} Td ({Escape(prose)}) Tj ET");
                    y -= 18.5;
                }
            }
            else
            {
                sb.AppendLine($"BT /F2 11 Tf 0.1 0.14 0.22 rg 42 {F(y)} Td ({Escape($"Chapter {(p / 10) + 1}.{p % 10 + 1} - Operational Telemetry & Throughput Metrics")}) Tj ET");
                y -= 22;

                for (int line = 0; line < linesPerPage; line++)
                {
                    int n = (p * linesPerPage) + line + 1;
                    string row = $"Metric #{n:D5} | Node us-east-{(n % 8) + 1} | Latency {(n % 47) + 3}.{n % 10} ms | Objects {120 + (n % 500)} | Status OK";
                    sb.AppendLine($"BT /F1 9.5 Tf 0.15 0.18 0.22 rg 42 {F(y)} Td ({Escape(row)}) Tj ET");
                    y -= 21;
                }
            }

            // Footer
            sb.AppendLine("q 0.85 0.88 0.92 RG 0.5 w 42 46 m 553 46 l S Q");
            sb.AppendLine($"BT /F1 8.5 Tf 0.42 0.46 0.52 rg 42 32 Td ({Escape($"Generated deterministically by PdfX.Benchmarks | Page {p + 1} / {pageCount}")}) Tj ET");

            AddPageWithContent(doc, pagesRef, kids, resources, Encoding.Latin1.GetBytes(sb.ToString()), compress: true);
        }

        pagesDict.SetInt("Count", pageCount);
        return doc.ToArray(new PdfSaveOptions { CompressStreams = true, Deterministic = true });
    }

    private static byte[] BuildBinaryHeavyPdf(int pageCount, int payloadBytesPerAttachment)
    {
        using var doc = PdfDocument.Create();
        doc.SetMetadata(new PdfMetadata
        {
            Title = "Scanned Archive & High-Res Binary Payload Document",
            Author = "PdfX Benchmark Generator",
            Subject = "10-Page PDF with 4 MB Binary Stream Payload",
            Creator = "PdfX.Benchmarks"
        });

        var resources = CreateSharedResources(doc);
        var pagesRef = doc.PagesRootRef!;
        var pagesDict = (PdfDictionary)doc.Resolve(pagesRef)!;
        var kids = (PdfArray)doc.Resolve(pagesDict["Kids"])!;

        for (int p = 0; p < pageCount; p++)
        {
            string content = $"BT /F2 12 Tf 42 790 Td (Archive Page {p + 1} of {pageCount}) Tj ET\n";
            AddPageWithContent(doc, pagesRef, kids, resources, Encoding.Latin1.GetBytes(content), compress: true);
        }

        // Attach a deterministic 4 MB incompressible binary blob (simulating high-res JPEG/TIFF or embedded data)
        var blob = new byte[payloadBytesPerAttachment];
        uint state = 0x12345678;
        for (int i = 0; i < blob.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            blob[i] = (byte)(state & 0xFF);
        }

        var blobStream = new PdfStream(new PdfDictionary(), blob);
        blobStream.Dictionary.SetName("Type", "EmbeddedFile");
        blobStream.Dictionary.SetName("Subtype", "application#2Foctet-stream");
        blobStream.Dictionary.SetInt("Length", blob.Length);
        var blobRef = doc.AddObject(blobStream);

        var efSub = new PdfDictionary();
        efSub["F"] = blobRef;
        var fileSpec = new PdfDictionary();
        fileSpec.SetName("Type", "Filespec");
        fileSpec.SetString("F", "scan_payload_4mb.bin");
        fileSpec["EF"] = efSub;
        var fileSpecRef = doc.AddObject(fileSpec);

        var efTree = new PdfDictionary();
        efTree["Names"] = new PdfArray(new PdfString("scan_payload_4mb.bin"), fileSpecRef);
        var namesDict = new PdfDictionary();
        namesDict["EmbeddedFiles"] = doc.AddObject(efTree);
        doc.Catalog!["Names"] = doc.AddObject(namesDict);

        pagesDict.SetInt("Count", pageCount);
        return doc.ToArray(new PdfSaveOptions { CompressStreams = true, Deterministic = true });
    }

    private static byte[] BuildPiiAndFakeRedactionPdf(int pageCount)
    {
        using var doc = PdfDocument.Create();
        doc.SetMetadata(new PdfMetadata
        {
            Title = "Compliance & PII Redaction Benchmark Corpus",
            Author = "Internal Audit Team",
            Subject = "50-Page PII & Fake-Redaction Audit Fixture",
            Creator = "PdfX.Benchmarks"
        });

        var resources = CreateSharedResources(doc);
        var pagesRef = doc.PagesRootRef!;
        var pagesDict = (PdfDictionary)doc.Resolve(pagesRef)!;
        var kids = (PdfArray)doc.Resolve(pagesDict["Kids"])!;

        var sb = new StringBuilder(4096);
        for (int p = 0; p < pageCount; p++)
        {
            sb.Clear();
            sb.AppendLine($"BT /F2 12 Tf 0.1 0.14 0.22 rg 42 790 Td ({Escape($"Case File #{p + 1:D4} - Customer Verification Summary")}) Tj ET");

            double y = 755;
            for (int i = 0; i < 18; i++)
            {
                string line = i switch
                {
                    2 => $"Applicant Tax ID: {100 + (p * 3) % 899:D3}-{10 + (p % 89):D2}-{1000 + (p * 37) % 8999:D4}",
                    7 => $"Primary Contact Email: customer.{p + 1:D3}@northwind-example.org",
                    12 => $"Secondary Taxpayer SSN: {200 + (p * 5) % 799:D3}-{20 + (p % 79):D2}-{2000 + (p * 53) % 7999:D4}",
                    _ => $"Audit line {i + 1:D2} on page {p + 1:D2}: Standard compliance verification record reviewed with no exceptions."
                };
                sb.AppendLine($"BT /F1 10 Tf 0.15 0.18 0.22 rg 42 {F(y)} Td ({Escape(line)}) Tj ET");
                y -= 28;
            }

            // Inject a realistic "fake redaction" (opaque dark rectangle drawn over surviving text) on every 5th page
            if (p % 5 == 0)
            {
                sb.AppendLine($"BT /F1 10 Tf 0 0 0 rg 42 180 Td ({Escape($"CONFIDENTIAL-SECRET-{p + 1:D4} DO NOT DISTRIBUTE")}) Tj ET");
                sb.AppendLine("q 0 0 0 rg 38 175 260 18 re f Q");
            }

            sb.AppendLine($"BT /F1 8.5 Tf 0.45 0.48 0.54 rg 42 32 Td (Page {p + 1} of {pageCount}) Tj ET");
            AddPageWithContent(doc, pagesRef, kids, resources, Encoding.Latin1.GetBytes(sb.ToString()), compress: true);
        }

        pagesDict.SetInt("Count", pageCount);
        return doc.ToArray(new PdfSaveOptions { CompressStreams = true, Deterministic = true });
    }

    private static byte[] BuildEncryptedAes128Pdf(int pageCount)
    {
        using var doc = PdfDocument.Create();
        doc.SetMetadata(new PdfMetadata
        {
            Title = "Encrypted Quarterly Board Packet",
            Author = "Treasury Security Office",
            Subject = "20-Page AES-128 Encrypted Benchmark Fixture",
            Creator = "PdfX.Benchmarks"
        });

        var resources = CreateSharedResources(doc);
        var pagesRef = doc.PagesRootRef!;
        var pagesDict = (PdfDictionary)doc.Resolve(pagesRef)!;
        var kids = (PdfArray)doc.Resolve(pagesDict["Kids"])!;

        var sb = new StringBuilder(2048);
        for (int p = 0; p < pageCount; p++)
        {
            sb.Clear();
            sb.AppendLine($"BT /F2 12 Tf 0.1 0.14 0.22 rg 42 790 Td ({Escape($"Board Packet Page {p + 1} of {pageCount} - Confidential")}) Tj ET");
            double y = 755;
            for (int line = 0; line < 22; line++)
            {
                string txt = $"Encrypted Line {p + 1:D2}-{line + 1:D2}: Quarterly cash flow projection and capital reserve allocation review.";
                sb.AppendLine($"BT /F1 10 Tf 0.15 0.18 0.22 rg 42 {F(y)} Td ({Escape(txt)}) Tj ET");
                y -= 26;
            }
            AddPageWithContent(doc, pagesRef, kids, resources, Encoding.Latin1.GetBytes(sb.ToString()), compress: true);
        }

        pagesDict.SetInt("Count", pageCount);
        PdfSecurityHandler.EncryptDocument(doc, EncryptedUserPassword, EncryptedOwnerPassword, useAes128: true);
        return doc.ToArray(new PdfSaveOptions { CompressStreams = true, Deterministic = true });
    }

    private static PdfIndirectRef CreateSharedResources(PdfDocument doc)
    {
        var f1 = new PdfDictionary();
        f1.SetName("Type", "Font");
        f1.SetName("Subtype", "Type1");
        f1.SetName("BaseFont", "Helvetica");
        f1.SetName("Encoding", "WinAnsiEncoding");
        var f1Ref = doc.AddObject(f1);

        var f2 = new PdfDictionary();
        f2.SetName("Type", "Font");
        f2.SetName("Subtype", "Type1");
        f2.SetName("BaseFont", "Helvetica-Bold");
        f2.SetName("Encoding", "WinAnsiEncoding");
        var f2Ref = doc.AddObject(f2);

        var f3 = new PdfDictionary();
        f3.SetName("Type", "Font");
        f3.SetName("Subtype", "Type1");
        f3.SetName("BaseFont", "Courier");
        f3.SetName("Encoding", "WinAnsiEncoding");
        var f3Ref = doc.AddObject(f3);

        var fonts = new PdfDictionary();
        fonts["F1"] = f1Ref;
        fonts["F2"] = f2Ref;
        fonts["F3"] = f3Ref;

        var resources = new PdfDictionary();
        resources["Font"] = fonts;
        return doc.AddObject(resources);
    }

    private static void AddPageWithContent(
        PdfDocument doc,
        PdfIndirectRef pagesRef,
        PdfArray kids,
        PdfIndirectRef resourcesRef,
        byte[] contentBytes,
        bool compress)
    {
        var stream = new PdfStream(new PdfDictionary(), Array.Empty<byte>());
        stream.SetUncompressedBytes(contentBytes, compress);
        var contentRef = doc.AddObject(stream);

        var page = new PdfDictionary();
        page.SetName("Type", "Page");
        page["Parent"] = pagesRef;
        page["MediaBox"] = new PdfArray(new PdfReal(0), new PdfReal(0), new PdfReal(595.28), new PdfReal(841.89));
        page["Resources"] = resourcesRef;
        page["Contents"] = contentRef;

        var pageRef = doc.AddObject(page);
        kids.Add(pageRef);
    }

    private static IReadOnlyList<ReportSectionData> BuildLayoutReportSections(int sectionCount, int rowsPerSection)
    {
        var sections = new List<ReportSectionData>(sectionCount);
        string[] regions = ["North America", "EMEA", "APAC", "LATAM"];
        string[] statuses = ["Settled", "Approved", "Audited", "Verified"];

        for (int s = 0; s < sectionCount; s++)
        {
            var rows = new List<IReadOnlyList<string>>(rowsPerSection);
            for (int r = 0; r < rowsPerSection; r++)
            {
                int id = (s * rowsPerSection) + r + 1;
                decimal amount = 125.00m + ((id * 31) % 4850) + ((id % 97) / 100m);
                rows.Add([
                    $"TX-{id:D5}",
                    regions[id % regions.Length],
                    $"Cloud PDF Engine Cluster #{(id % 12) + 1:D2}",
                    $"${amount:N2}",
                    statuses[id % statuses.Length]
                ]);
            }

            sections.Add(new ReportSectionData
            {
                Heading = $"Section {s + 1}: Regional Transaction Ledger ({regions[s % regions.Length]})",
                IntroParagraph = $"This section summarizes {rowsPerSection} verified operational ledger entries for reporting block {s + 1}. All totals are reconciled deterministically with repeating column headers across automatic page breaks.",
                Columns = ["Txn ID", "Region", "Service Unit", "Amount", "Status"],
                ColumnWeights = [1.0, 1.2, 2.3, 1.1, 1.0],
                Rows = rows
            });
        }

        return sections;
    }

    private static DocumentSpec BuildDocumentSpec(IReadOnlyList<ReportSectionData> sections)
    {
        var spec = new DocumentSpec
        {
            Title = "Enterprise Multi-Table Ledger Report",
            Author = "PdfX.Benchmarks",
            PageWidth = 595.28,
            PageHeight = 841.89,
            Margin = 42,
            HeaderText = "PdfX Declarative Layout Benchmark | Confidential",
            FooterText = "Page {{page}} of {{pages}}",
            AccentHex = "#1E40AF"
        };

        foreach (var sec in sections)
        {
            spec.Blocks.Add(new LayoutBlock
            {
                Type = "heading",
                Text = sec.Heading,
                FontSize = 14,
                Bold = true,
                SpaceAfter = 6
            });
            spec.Blocks.Add(new LayoutBlock
            {
                Type = "paragraph",
                Text = sec.IntroParagraph,
                FontSize = 9.5,
                SpaceAfter = 8
            });
            spec.Blocks.Add(new LayoutBlock
            {
                Type = "table",
                Columns = sec.Columns.ToList(),
                ColumnWeights = sec.ColumnWeights.ToList(),
                Rows = sec.Rows.Select(r => r.ToList()).ToList(),
                RepeatHeaderOnPageBreak = true,
                SpaceAfter = 14
            });
        }

        return spec;
    }

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    private static string Escape(string s) => PdfPageOperations.EscapePdf(s);
}
