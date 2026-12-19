using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Forms;
using PdfX.Core.IO;
using PdfX.Core.Security;
using PdfX.Core.Syntax;
using PdfX.Layout.Fluent;
using PdfX.Tests.Fixtures;
using Xunit;
using Xunit.Abstractions;

namespace PdfX.Tests;

public sealed class ObjectStreamWriterTests
{
    private readonly ITestOutputHelper _output;

    public ObjectStreamWriterTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void RoundTrip_MultiPageDocument_WithObjectStreams_PreservesPagesMetadataFormsBookmarksAndText()
    {
        using var doc = BuildRichMultiPageDocument(pageCount: 20);
        string expectedPage0Text = doc.ExtractPageText(0);
        string expectedPage19Text = doc.ExtractPageText(19);

        byte[] compressedPdf = doc.ToArray(new PdfSaveOptions
        {
            UseObjectStreams = true
        });

        // Verify raw PDF structure: /Type /XRef, /Type /ObjStm, no classic trailer keyword
        string rawLatin1 = Encoding.Latin1.GetString(compressedPdf);
        Assert.Contains("/Type /XRef", rawLatin1);
        Assert.Contains("/Type /ObjStm", rawLatin1);
        Assert.DoesNotContain("\ntrailer\n", rawLatin1);
        Assert.DoesNotContain("\nxref\n", rawLatin1);

        // Low-level parser verification
        var parsed = new PdfParser(compressedPdf).ParseAll();
        Assert.False(parsed.WasRepaired, string.Join("; ", parsed.RepairWarnings));
        Assert.Contains(parsed.XRef.Values, e => e.Type == 2);
        Assert.Contains(parsed.Objects.Values, o => o is PdfStream s && s.Dictionary.GetName("Type") == "ObjStm");
        Assert.Contains(parsed.Objects.Values, o => o is PdfStream s && s.Dictionary.GetName("Type") == "XRef");

        // High-level document round-trip verification
        using var reopened = PdfDocument.Open(compressedPdf);
        Assert.False(reopened.WasRepaired, string.Join("; ", reopened.RepairWarnings));
        Assert.Equal(20, reopened.PageCount);

        var meta = reopened.GetMetadata();
        Assert.Equal("PdfX Object Stream Benchmark", meta.Title);
        Assert.Equal("PdfX Core Team", meta.Author);
        Assert.Equal("ISO 32000-2 ObjStm + XRef Stream", meta.Subject);
        Assert.Equal("pdf,objstm,xref,aot", meta.Keywords);

        Assert.Equal(expectedPage0Text, reopened.ExtractPageText(0));
        Assert.Equal(expectedPage19Text, reopened.ExtractPageText(19));
        Assert.Contains("Page 1 of 20", reopened.ExtractPageText(0));
        Assert.Contains("Page 20 of 20", reopened.ExtractPageText(19));

        var fields = PdfAcroForm.ListFields(reopened);
        Assert.Equal(2, fields.Count);
        Assert.Contains(fields, f => f.Name == "SignerName");
        Assert.Contains(fields, f => f.Name == "DocumentCode");

        var bookmarks = reopened.ListBookmarkTitles();
        Assert.Equal(["Chapter 1", "Chapter 2", "Appendix"], bookmarks);

        var layers = reopened.ListLayerNames();
        Assert.Equal(["Base Content", "Annotations"], layers);

        var attachments = reopened.ListAttachmentNames();
        Assert.Equal(["notes.txt"], attachments);
    }

    [Fact]
    public void SizeReduction_ObjectStreamsProduceSmallerPdfThanClassicXRef()
    {
        using var doc = BuildRichMultiPageDocument(pageCount: 20);

        byte[] classicBytes = doc.ToArray(new PdfSaveOptions
        {
            UseObjectStreams = false,
            UseXRefStream = false
        });

        byte[] objStmBytes = doc.ToArray(new PdfSaveOptions
        {
            UseObjectStreams = true
        });

        double reductionPct = (1.0 - (double)objStmBytes.Length / classicBytes.Length) * 100.0;
        _output.WriteLine($"20-page rich PDF: classic={classicBytes.Length} bytes, objstm={objStmBytes.Length} bytes ({reductionPct:F1}% smaller)");

        Assert.True(
            objStmBytes.Length < classicBytes.Length,
            $"Expected /ObjStm PDF ({objStmBytes.Length} bytes) to be smaller than classic PDF ({classicBytes.Length} bytes).");

        // Also verify with a multi-page layout document from DocumentBuilder
        var rows = Enumerable.Range(1, 220)
            .Select(i => (IReadOnlyList<string>)[$"ROW-{i:D4}", $"Compressed object stream benchmark entry #{i}", $"{i * 3}", $"${i * 19}.50"])
            .ToList();

        using var layoutDoc = DocumentBuilder.Create(b => b
            .Meta("Layout ObjStm Size Test", "PdfX")
            .Header("PDFX OBJECT STREAM BENCHMARK")
            .Footer("Page {{page}} of {{pages}}")
            .Heading("Multi-Page Tabular Report")
            .Table(["Code", "Description", "Qty", "Total"], rows, [1.2, 3.2, 0.8, 1.0], repeatHeader: true))
            .GenerateDocument();

        byte[] layoutClassic = layoutDoc.ToArray(new PdfSaveOptions { UseObjectStreams = false, UseXRefStream = false });
        byte[] layoutObjStm = layoutDoc.ToArray(new PdfSaveOptions { UseObjectStreams = true });
        double layoutPct = (1.0 - (double)layoutObjStm.Length / layoutClassic.Length) * 100.0;
        _output.WriteLine($"Layout PDF ({layoutDoc.PageCount} pages): classic={layoutClassic.Length} bytes, objstm={layoutObjStm.Length} bytes ({layoutPct:F1}% smaller)");

        Assert.True(layoutObjStm.Length < layoutClassic.Length);

        using var reopenedLayout = PdfDocument.Open(layoutObjStm);
        Assert.False(reopenedLayout.WasRepaired);
        Assert.Equal(layoutDoc.PageCount, reopenedLayout.PageCount);
        Assert.Contains("ROW-0220", reopenedLayout.ExtractText());
    }

    [Fact]
    public void XRefStreamOnly_WritesXRefStreamWithoutObjectStreams_AndRoundTripsCleanly()
    {
        using var doc = BuildRichMultiPageDocument(pageCount: 5);

        byte[] xrefOnlyBytes = doc.ToArray(new PdfSaveOptions
        {
            UseXRefStream = true,
            UseObjectStreams = false
        });

        string rawLatin1 = Encoding.Latin1.GetString(xrefOnlyBytes);
        Assert.Contains("/Type /XRef", rawLatin1);
        Assert.DoesNotContain("/Type /ObjStm", rawLatin1);
        Assert.DoesNotContain("\ntrailer\n", rawLatin1);
        Assert.DoesNotContain("\nxref\n", rawLatin1);

        var parsed = new PdfParser(xrefOnlyBytes).ParseAll();
        Assert.False(parsed.WasRepaired, string.Join("; ", parsed.RepairWarnings));
        Assert.DoesNotContain(parsed.XRef.Values, e => e.Type == 2);
        Assert.Contains(parsed.Objects.Values, o => o is PdfStream s && s.Dictionary.GetName("Type") == "XRef");

        using var reopened = PdfDocument.Open(xrefOnlyBytes);
        Assert.False(reopened.WasRepaired);
        Assert.Equal(5, reopened.PageCount);
        Assert.Equal("PdfX Object Stream Benchmark", reopened.GetMetadata().Title);
        Assert.Contains("Page 5 of 5", reopened.ExtractPageText(4));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EncryptedDocument_ExcludesEncryptDictionaryFromObjStm_AndTryUnlockSucceeds(bool useAes128)
    {
        using var doc = PdfDocument.Create();
        doc.SetMetadata(new PdfMetadata
        {
            Title = "Confidential Encrypted ObjStm Report",
            Author = "Security Test"
        });

        for (int i = 0; i < 4; i++)
        {
            doc.AddBlankPage();
            doc.SetPageContentBytes(i, Encoding.Latin1.GetBytes($"BT /F1 12 Tf 72 720 Td (Secret Page {i + 1} Payload) Tj ET\n"));
        }

        PdfSecurityHandler.EncryptDocument(doc, "user-secret", "owner-secret", useAes128: useAes128);

        byte[] encryptedObjStmPdf = doc.ToArray(new PdfSaveOptions
        {
            UseObjectStreams = true
        });

        // Verify /Encrypt object is NOT placed inside any /ObjStm (must be Type 1)
        var parsed = new PdfParser(encryptedObjStmPdf).ParseAll();
        Assert.False(parsed.WasRepaired, string.Join("; ", parsed.RepairWarnings));

        var encryptRef = Assert.IsType<PdfIndirectRef>(parsed.Trailer["Encrypt"]);
        Assert.True(parsed.XRef.TryGetValue(encryptRef.ObjectNumber, out var encryptXRef));
        Assert.Equal((byte)1, encryptXRef.Type);

        // Verify other objects (such as /Root catalog) WERE packed into /ObjStm (Type 2)
        var rootRef = Assert.IsType<PdfIndirectRef>(parsed.Trailer["Root"]);
        Assert.True(parsed.XRef.TryGetValue(rootRef.ObjectNumber, out var rootXRef));
        Assert.Equal((byte)2, rootXRef.Type);

        // Re-open and verify TryUnlock succeeds and recovers plaintext metadata + page text
        using var reopened = PdfDocument.Open(encryptedObjStmPdf);
        Assert.False(reopened.WasRepaired);
        Assert.True(PdfSecurityHandler.InspectSecurity(reopened).IsEncrypted);
        Assert.False(PdfSecurityHandler.TryUnlock(reopened, "wrong-password"));
        Assert.True(PdfSecurityHandler.TryUnlock(reopened, "user-secret"));

        Assert.Equal(4, reopened.PageCount);
        Assert.Equal("Confidential Encrypted ObjStm Report", reopened.GetMetadata().Title);
        Assert.Equal("Security Test", reopened.GetMetadata().Author);
        Assert.Contains("Secret Page 1 Payload", reopened.ExtractPageText(0));
        Assert.Contains("Secret Page 4 Payload", reopened.ExtractPageText(3));
    }

    [Fact]
    public void MultipleObjectStreamChunks_RespectsMaxObjectsPerObjectStream_AndResolvesAllObjects()
    {
        using var doc = BuildRichMultiPageDocument(pageCount: 10); // 50+ indirect objects

        byte[] bytes = doc.ToArray(new PdfSaveOptions
        {
            UseObjectStreams = true,
            MaxObjectsPerObjectStream = 5
        });

        var parsed = new PdfParser(bytes).ParseAll();
        Assert.False(parsed.WasRepaired, string.Join("; ", parsed.RepairWarnings));

        var objStmStreams = parsed.Objects
            .Where(kv => kv.Value is PdfStream s && s.Dictionary.GetName("Type") == "ObjStm")
            .Select(kv => (Id: kv.Key, Stream: (PdfStream)kv.Value))
            .ToList();

        Assert.True(objStmStreams.Count >= 6, $"Expected at least 6 /ObjStm chunks with MaxObjectsPerObjectStream=5, got {objStmStreams.Count}.");

        foreach (var (_, stm) in objStmStreams)
        {
            long n = stm.Dictionary.GetInt("N") ?? 0;
            Assert.InRange(n, 1, 5);
            Assert.True((stm.Dictionary.GetInt("First") ?? 0) > 0);
            Assert.Equal("FlateDecode", stm.Dictionary.GetName("Filter"));
        }

        // Verify all Type 2 XRef entries reference valid /ObjStm IDs and in-bounds indices
        var objStmCounts = objStmStreams.ToDictionary(x => x.Id, x => (int)(x.Stream.Dictionary.GetInt("N") ?? 0));
        foreach (var kv in parsed.XRef)
        {
            if (kv.Value.Type != 2) continue;
            int stmId = (int)kv.Value.Field2;
            int idx = kv.Value.Field3;
            Assert.True(objStmCounts.TryGetValue(stmId, out int count));
            Assert.InRange(idx, 0, count - 1);
            Assert.True(parsed.Objects.ContainsKey(kv.Key));
        }

        using var reopened = PdfDocument.Open(bytes);
        Assert.False(reopened.WasRepaired);
        Assert.Equal(10, reopened.PageCount);
        for (int i = 0; i < 10; i++)
            Assert.Contains($"Page {i + 1} of 10", reopened.ExtractPageText(i));
    }

    [Fact]
    public void GarbageCollection_And_DeterministicOutput_AreByteForByteIdentical()
    {
        using var doc = BuildRichMultiPageDocument(pageCount: 6);

        // Add unreachable orphan objects (both eligible dict and non-eligible stream)
        var orphanDict = new PdfDictionary();
        orphanDict.SetString("SecretOrphan", "SHOULD-BE-GARBAGE-COLLECTED");
        var orphanDictRef = doc.AddObject(orphanDict);

        var orphanStream = new PdfStream(new PdfDictionary(), Encoding.ASCII.GetBytes("ORPHAN_STREAM_DATA"));
        var orphanStreamRef = doc.AddObject(orphanStream);

        var options = new PdfSaveOptions
        {
            UseObjectStreams = true,
            GarbageCollectUnusedObjects = true,
            Deterministic = true,
            EnsureFileId = true
        };

        byte[] first = doc.ToArray(options);
        byte[] second = doc.ToArray(options);

        Assert.Equal(first, second);

        using var reopened = PdfDocument.Open(first);
        Assert.False(reopened.WasRepaired);
        Assert.Equal(6, reopened.PageCount);
        Assert.False(reopened.Objects.ContainsKey(orphanDictRef.ObjectNumber));
        Assert.False(reopened.Objects.ContainsKey(orphanStreamRef.ObjectNumber));

        // Verify deterministic /ID was embedded on the /XRef stream
        var idArr = Assert.IsType<PdfArray>(reopened.Trailer["ID"]);
        Assert.Equal(2, idArr.Count);
        Assert.Equal(((PdfString)idArr[0]).Bytes, ((PdfString)idArr[1]).Bytes);
    }

    [Theory]
    [InlineData("1.3", true, false, "1.5")]
    [InlineData("1.4", true, false, "1.5")]
    [InlineData("1.4", false, true, "1.5")]
    [InlineData("1.5", true, true, "1.5")]
    [InlineData("1.7", true, true, "1.7")]
    [InlineData("2.0", true, true, "2.0")]
    [InlineData("1.4", false, false, "1.4")]
    public void HeaderVersion_AutoBumpsTo15OnlyWhenXRefOrObjectStreamsEnabled(
        string requestedVersion,
        bool useXRefStream,
        bool useObjectStreams,
        string expectedHeaderVersion)
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage();

        byte[] bytes = doc.ToArray(new PdfSaveOptions
        {
            Version = requestedVersion,
            UseXRefStream = useXRefStream,
            UseObjectStreams = useObjectStreams
        });

        string header = Encoding.ASCII.GetString(bytes, 0, 8);
        Assert.Equal($"%PDF-{expectedHeaderVersion}", header);

        using var reopened = PdfDocument.Open(bytes);
        Assert.False(reopened.WasRepaired);
        Assert.Equal(expectedHeaderVersion, reopened.Version);
    }

    [Fact]
    public void StrictEligibilityRules_EnforcedForSpecialObjectsAndAllPrimitiveTypes()
    {
        // Unit-level eligibility assertions
        Assert.False(PdfObjectStreamWriter.IsEligibleForObjectStream(0, 0, new PdfDictionary()));
        Assert.False(PdfObjectStreamWriter.IsEligibleForObjectStream(-1, 0, new PdfDictionary()));
        Assert.False(PdfObjectStreamWriter.IsEligibleForObjectStream(5, 1, new PdfDictionary()));
        Assert.False(PdfObjectStreamWriter.IsEligibleForObjectStream(5, 0, new PdfStream(new PdfDictionary(), Array.Empty<byte>())));
        Assert.False(PdfObjectStreamWriter.IsEligibleForObjectStream(7, 0, new PdfDictionary(), encryptObjectNumber: 7));

        var linDict = new PdfDictionary();
        linDict.SetInt("Linearized", 1);
        Assert.False(PdfObjectStreamWriter.IsEligibleForObjectStream(1, 0, linDict));

        var xrefDict = new PdfDictionary();
        xrefDict.SetName("Type", "XRef");
        Assert.False(PdfObjectStreamWriter.IsEligibleForObjectStream(10, 0, xrefDict));

        var indirectLengthSet = new HashSet<int> { 12 };
        Assert.False(PdfObjectStreamWriter.IsEligibleForObjectStream(12, 0, new PdfInt(42), indirectLengthObjectNumbers: indirectLengthSet));

        // Eligible types
        Assert.True(PdfObjectStreamWriter.IsEligibleForObjectStream(2, 0, new PdfDictionary()));
        Assert.True(PdfObjectStreamWriter.IsEligibleForObjectStream(3, 0, new PdfArray()));
        Assert.True(PdfObjectStreamWriter.IsEligibleForObjectStream(4, 0, new PdfInt(42)));
        Assert.True(PdfObjectStreamWriter.IsEligibleForObjectStream(5, 0, new PdfReal(3.14)));
        Assert.True(PdfObjectStreamWriter.IsEligibleForObjectStream(6, 0, new PdfName("TestName")));
        Assert.True(PdfObjectStreamWriter.IsEligibleForObjectStream(7, 0, new PdfString("Hello")));
        Assert.True(PdfObjectStreamWriter.IsEligibleForObjectStream(8, 0, PdfBool.True));
        Assert.True(PdfObjectStreamWriter.IsEligibleForObjectStream(9, 0, PdfNull.Instance));
        Assert.True(PdfObjectStreamWriter.IsEligibleForObjectStream(10, 0, new PdfIndirectRef(2, 0)));

        // End-to-end test: all primitive types packed into /ObjStm + /Linearized dictionary excluded
        using var doc = PdfDocument.Create();
        doc.AddBlankPage();

        var customHolder = new PdfDictionary();
        var intRef = doc.AddObject(new PdfInt(123456));
        var realRef = doc.AddObject(new PdfReal(2.7183));
        var nameRef = doc.AddObject(new PdfName("CustomTag"));
        var strRef = doc.AddObject(new PdfString("Packed (string) \\ test"));
        var boolRef = doc.AddObject(PdfBool.True);
        var nullRef = doc.AddObject(PdfNull.Instance);
        var arrRef = doc.AddObject(new PdfArray(new PdfInt(1), new PdfName("Two"), new PdfString("Three")));
        var indirRef = doc.AddObject(new PdfIndirectRef(intRef.ObjectNumber, 0));
        var linRef = doc.AddObject(linDict);

        customHolder["IntObj"] = intRef;
        customHolder["RealObj"] = realRef;
        customHolder["NameObj"] = nameRef;
        customHolder["StrObj"] = strRef;
        customHolder["BoolObj"] = boolRef;
        customHolder["NullObj"] = nullRef;
        customHolder["ArrObj"] = arrRef;
        customHolder["IndirObj"] = indirRef;
        customHolder["LinObj"] = linRef;
        doc.Catalog!["PdfXTestHolder"] = doc.AddObject(customHolder);

        byte[] bytes = doc.ToArray(new PdfSaveOptions { UseObjectStreams = true });
        var parsed = new PdfParser(bytes).ParseAll();
        Assert.False(parsed.WasRepaired, string.Join("; ", parsed.RepairWarnings));

        // /Linearized dictionary MUST be uncompressed (Type 1)
        Assert.Equal((byte)1, parsed.XRef[linRef.ObjectNumber].Type);

        // All eligible primitive/composite objects MUST be compressed (Type 2)
        int[] expectedCompressed =
        [
            intRef.ObjectNumber, realRef.ObjectNumber, nameRef.ObjectNumber, strRef.ObjectNumber,
            boolRef.ObjectNumber, nullRef.ObjectNumber, arrRef.ObjectNumber, indirRef.ObjectNumber
        ];
        foreach (int id in expectedCompressed)
            Assert.Equal((byte)2, parsed.XRef[id].Type);

        using var reopened = PdfDocument.Open(bytes);
        Assert.False(reopened.WasRepaired);
        var holder = Assert.IsType<PdfDictionary>(reopened.Resolve(reopened.Catalog!["PdfXTestHolder"]));
        Assert.Equal(123456, Assert.IsType<PdfInt>(reopened.Resolve(holder["IntObj"])).Value);
        Assert.Equal(2.7183, Assert.IsType<PdfReal>(reopened.Resolve(holder["RealObj"])).Value, 4);
        Assert.Equal("CustomTag", Assert.IsType<PdfName>(reopened.Resolve(holder["NameObj"])).Value);
        Assert.Equal("Packed (string) \\ test", Assert.IsType<PdfString>(reopened.Resolve(holder["StrObj"])).DecodeText());
        Assert.True(Assert.IsType<PdfBool>(reopened.Resolve(holder["BoolObj"])).Value);
        Assert.IsType<PdfNull>(reopened.Resolve(holder["NullObj"]));
        Assert.Equal(3, Assert.IsType<PdfArray>(reopened.Resolve(holder["ArrObj"])).Count);
        Assert.Equal(123456, Assert.IsType<PdfInt>(reopened.Resolve(holder["IndirObj"])).Value);
        Assert.Equal(1, Assert.IsType<PdfDictionary>(reopened.Resolve(holder["LinObj"])).GetInt("Linearized"));
    }

    [Fact]
    public void IncrementalDocument_And_ClassicRoundTrip_CanBeRewrittenWithObjStmAndBackToClassic()
    {
        // 1. Rewrite a multi-/Prev incrementally updated PDF with UseObjectStreams = true
        var incSample = RealWorldPdfFactory.CreateMultiPrevIncrementalUpdates();
        using var fromInc = PdfDocument.Open(incSample.Bytes);
        Assert.Equal("Rev 3", fromInc.GetMetadata().Title);
        Assert.Contains("Revision Three Final", fromInc.ExtractText());

        byte[] rewrittenObjStm = fromInc.ToArray(new PdfSaveOptions { UseObjectStreams = true });
        using var reopenedObjStm = PdfDocument.Open(rewrittenObjStm);
        Assert.False(reopenedObjStm.WasRepaired, string.Join("; ", reopenedObjStm.RepairWarnings));
        Assert.Equal(1, reopenedObjStm.PageCount);
        Assert.Equal("Rev 3", reopenedObjStm.GetMetadata().Title);
        Assert.Contains("Revision Three Final", reopenedObjStm.ExtractText());

        // 2. Also test a PdfX incremental save rewritten with UseObjectStreams = true
        using var baseDoc = PdfDocument.Create();
        baseDoc.SetMetadata(new PdfMetadata { Title = "Initial Title" });
        baseDoc.AddBlankPage();
        baseDoc.SetPageContentBytes(0, Encoding.Latin1.GetBytes("BT /F1 12 Tf 72 720 Td (Original Text) Tj ET\n"));
        byte[] baseBytes = baseDoc.ToArray();

        using var incDoc = PdfDocument.Open(baseBytes);
        incDoc.SetMetadata(new PdfMetadata { Title = "Incrementally Updated Title" });
        incDoc.AppendPageContent(0, "BT /F1 12 Tf 72 680 Td (Appended Incrementally) Tj ET");
        var incSave = incDoc.SaveDetailed(new PdfSaveOptions { Incremental = true });
        Assert.True(incSave.UsedIncrementalSave);

        using var afterInc = PdfDocument.Open(incSave.Bytes);
        byte[] compacted = afterInc.ToArray(new PdfSaveOptions { UseObjectStreams = true });
        using var reopenedCompacted = PdfDocument.Open(compacted);
        Assert.False(reopenedCompacted.WasRepaired);
        Assert.Equal("Incrementally Updated Title", reopenedCompacted.GetMetadata().Title);
        string compactedText = reopenedCompacted.ExtractText();
        Assert.Contains("Original Text", compactedText);
        Assert.Contains("Appended Incrementally", compactedText);

        // 3. Rewrite from /ObjStm + /XRef back to classic XRef table (ensuring no stale /Type /XRef leaks into trailer)
        byte[] backToClassic = reopenedCompacted.ToArray(new PdfSaveOptions
        {
            UseObjectStreams = false,
            UseXRefStream = false
        });
        string classicRaw = Encoding.Latin1.GetString(backToClassic);
        Assert.Contains("\nxref\n", classicRaw);
        Assert.Contains("\ntrailer\n", classicRaw);
        Assert.DoesNotContain("/Type /XRef", classicRaw);
        Assert.DoesNotContain("/Type /ObjStm", classicRaw);

        using var reopenedClassic = PdfDocument.Open(backToClassic);
        Assert.False(reopenedClassic.WasRepaired);
        Assert.Equal("Incrementally Updated Title", reopenedClassic.GetMetadata().Title);
        Assert.Contains("Appended Incrementally", reopenedClassic.ExtractText());
    }

    [Fact]
    public void UncompressedObjectAndXRefStreams_AndExplicitFileId_RoundTripCleanly()
    {
        using var doc = BuildRichMultiPageDocument(pageCount: 3);
        byte[] explicitId = [0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF, 0x10, 0x32, 0x54, 0x76, 0x98, 0xBA, 0xDC, 0xFE];

        byte[] bytes = doc.ToArray(new PdfSaveOptions
        {
            UseObjectStreams = true,
            CompressStreams = false,
            FileId = explicitId
        });

        var parsed = new PdfParser(bytes).ParseAll();
        Assert.False(parsed.WasRepaired, string.Join("; ", parsed.RepairWarnings));

        var xrefStm = Assert.IsType<PdfStream>(parsed.Objects.Values.Single(o => o is PdfStream s && s.Dictionary.GetName("Type") == "XRef"));
        Assert.Null(xrefStm.Dictionary["Filter"]);
        Assert.Null(xrefStm.Dictionary["DecodeParms"]);

        var objStm = Assert.IsType<PdfStream>(parsed.Objects.Values.First(o => o is PdfStream s && s.Dictionary.GetName("Type") == "ObjStm"));
        Assert.Null(objStm.Dictionary["Filter"]);

        var idArr = Assert.IsType<PdfArray>(parsed.Trailer["ID"]);
        Assert.Equal(explicitId, ((PdfString)idArr[0]).Bytes);
        Assert.Equal(explicitId, ((PdfString)idArr[1]).Bytes);

        using var reopened = PdfDocument.Open(bytes);
        Assert.False(reopened.WasRepaired);
        Assert.Equal(3, reopened.PageCount);
        Assert.Contains("Page 2 of 3", reopened.ExtractPageText(1));
    }

    private static PdfDocument BuildRichMultiPageDocument(int pageCount)
    {
        var doc = PdfDocument.Create();
        doc.SetMetadata(new PdfMetadata
        {
            Title = "PdfX Object Stream Benchmark",
            Author = "PdfX Core Team",
            Subject = "ISO 32000-2 ObjStm + XRef Stream",
            Keywords = "pdf,objstm,xref,aot",
            Creator = "ObjectStreamWriterTests",
            Producer = "PdfX"
        });

        for (int i = 0; i < pageCount; i++)
        {
            doc.AddBlankPage();
            string ops = $"BT /F1 12 Tf 72 740 Td (Page {i + 1} of {pageCount} - Object Stream Verification) Tj ET\n";
            doc.SetPageContentBytes(i, Encoding.Latin1.GetBytes(ops));
        }

        // Add AcroForm fields on page 0
        PdfAcroForm.AddTextField(doc, 0, "SignerName", 72, 650, 200, 22, "Alice Engineer");
        PdfAcroForm.AddTextField(doc, 0, "DocumentCode", 72, 610, 200, 22, "DOC-2026-001");

        // Add Outlines (bookmarks)
        var pageRefs = doc.GetPageRefs();
        var item3 = new PdfDictionary();
        item3.SetString("Title", "Appendix");
        item3["Dest"] = new PdfArray(pageRefs[^1], new PdfName("Fit"));
        var item3Ref = doc.AddObject(item3);

        var item2 = new PdfDictionary();
        item2.SetString("Title", "Chapter 2");
        item2["Dest"] = new PdfArray(pageRefs[Math.Min(1, pageRefs.Count - 1)], new PdfName("Fit"));
        item2["Next"] = item3Ref;
        var item2Ref = doc.AddObject(item2);
        item3["Prev"] = item2Ref;

        var item1 = new PdfDictionary();
        item1.SetString("Title", "Chapter 1");
        item1["Dest"] = new PdfArray(pageRefs[0], new PdfName("Fit"));
        item1["Next"] = item2Ref;
        var item1Ref = doc.AddObject(item1);
        item2["Prev"] = item1Ref;

        var outlines = new PdfDictionary();
        outlines.SetName("Type", "Outlines");
        outlines["First"] = item1Ref;
        outlines["Last"] = item3Ref;
        outlines.SetInt("Count", 3);
        var outlinesRef = doc.AddObject(outlines);

        item1["Parent"] = outlinesRef;
        item2["Parent"] = outlinesRef;
        item3["Parent"] = outlinesRef;
        doc.Catalog!["Outlines"] = outlinesRef;

        // Add OCG layers and an attachment
        doc.AddLayer("Base Content", visibleByDefault: true);
        doc.AddLayer("Annotations", visibleByDefault: true);
        doc.AddAttachment("notes.txt", Encoding.UTF8.GetBytes("Attached notes for ObjStm round-trip."), "text/plain");

        return doc;
    }
}
