using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Filters;
using PdfX.Core.IO;
using PdfX.Core.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace PdfX.Tests;

public sealed class LazyLoadingAndZeroCopyTests
{
    private readonly ITestOutputHelper _output;

    public LazyLoadingAndZeroCopyTests(ITestOutputHelper output) => _output = output;

    private static (byte[] PdfBytes, int BinaryStreamObjectId, byte[] BinaryPayload) BuildTenPagePdfWith4MbBinaryStream()
    {
        using var doc = PdfDocument.Create();
        doc.SetMetadata(new PdfMetadata
        {
            Title = "Benchmark 1d 4MB Binary Stream",
            Author = "PdfX Lazy Test",
            Subject = "Lazy Parsing & Zero-Copy"
        });

        for (int i = 0; i < 10; i++)
        {
            doc.AddBlankPage();
            doc.SetPageContentBytes(i, Encoding.Latin1.GetBytes(
                $"BT /F1 12 Tf 72 720 Td (Page {i + 1} of 10) Tj ET\n"), compress: false);
        }

        // Attach a 4 MB uncompressed binary stream referenced from Page 0 Resources /XObject
        byte[] payload = new byte[4 * 1024 * 1024];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)((i * 31 + 17) & 0xFF);

        var binDict = new PdfDictionary();
        binDict.SetName("Type", "XObject");
        binDict.SetName("Subtype", "Image");
        binDict.SetInt("Width", 1024);
        binDict.SetInt("Height", 1024);
        binDict.SetInt("BitsPerComponent", 8);
        binDict.SetName("ColorSpace", "DeviceCMYK");
        binDict.SetInt("Length", payload.Length);

        var binStream = new PdfStream(binDict, payload);
        var binRef = doc.AddObject(binStream);

        var page0 = (PdfDictionary)doc.Resolve(doc.GetPageRefs()[0])!;
        var resources = (PdfDictionary)doc.Resolve(page0["Resources"])!;
        var xobjects = new PdfDictionary();
        xobjects["Im4MB"] = binRef;
        resources["XObject"] = xobjects;

        byte[] pdfBytes = doc.ToArray(new PdfSaveOptions
        {
            Incremental = false,
            GarbageCollectUnusedObjects = true
        });

        // Locate the actual object ID of the 4 MB stream in the saved PDF
        using var verify = PdfDocument.Open(pdfBytes);
        var verifyPage0 = (PdfDictionary)verify.Resolve(verify.GetPageRefs()[0])!;
        var verifyRes = (PdfDictionary)verify.Resolve(verifyPage0["Resources"])!;
        var verifyXObj = (PdfDictionary)verify.Resolve(verifyRes["XObject"])!;
        int binObjId = ((PdfIndirectRef)verifyXObj["Im4MB"]!).ObjectNumber;

        return (pdfBytes, binObjId, payload);
    }

    [Fact]
    public void Open_TenPagePdfWith4MbStream_Keeps4MbStreamUnloaded_AndAllocatesUnder256Kb()
    {
        var (pdfBytes, binaryObjId, _) = BuildTenPagePdfWith4MbBinaryStream();
        Assert.True(pdfBytes.Length > 4 * 1024 * 1024);

        // Warm up JIT/static caches before measuring allocation
        using (var warm = PdfDocument.Open(pdfBytes))
        {
            Assert.Equal(10, warm.PageCount);
            Assert.Equal("Benchmark 1d 4MB Binary Stream", warm.GetMetadata().Title);
        }

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        int loadedCount;
        bool binaryStreamLoaded;
        int pageCount;
        string? title;
        using (var doc = PdfDocument.Open(pdfBytes))
        {
            pageCount = doc.PageCount;
            // Second PageCount call hits page cache
            Assert.Equal(pageCount, doc.PageCount);
            title = doc.GetMetadata().Title;
            loadedCount = doc.LoadedObjectCount;
            binaryStreamLoaded = doc.IsObjectLoaded(binaryObjId);
        }
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        _output.WriteLine($"Warm Open + PageCount + GetMetadata on {pdfBytes.Length:N0}-byte PDF: " +
                          $"loadedObjects={loadedCount}, binaryObjLoaded={binaryStreamLoaded}, allocated={allocatedBytes:N0} bytes");

        Assert.Equal(10, pageCount);
        Assert.Equal("Benchmark 1d 4MB Binary Stream", title);
        Assert.False(binaryStreamLoaded, $"Expected 4 MB stream object {binaryObjId} to remain unloaded.");
        Assert.True(loadedCount <= 20, $"Expected tiny LoadedObjectCount (<= 20), got {loadedCount}.");
        Assert.True(allocatedBytes < 256 * 1024,
            $"Expected < 256 KB managed allocations on warm open, got {allocatedBytes:N0} bytes.");
    }

    [Fact]
    public void IncrementalSave_WithUntouched4MbStream_DoesNotLoad4MbStream_AndPreservesOriginalBytes()
    {
        var (pdfBytes, binaryObjId, expectedPayload) = BuildTenPagePdfWith4MbBinaryStream();

        using var doc = PdfDocument.Open(pdfBytes);
        Assert.True(doc.CanIncrementalSave);
        Assert.False(doc.IsObjectLoaded(binaryObjId));

        // Modify metadata and rotate page 0 — never touch the 4 MB stream
        doc.SetMetadata(new PdfMetadata
        {
            Title = "Incrementally Updated 4MB Doc",
            Author = "PdfX Lazy Test"
        });
        PdfPageOperations.RotatePages(doc, 90, [0]);

        var save = doc.SaveDetailed(new PdfSaveOptions { Incremental = true });

        Assert.True(save.UsedIncrementalSave);
        Assert.False(doc.IsObjectLoaded(binaryObjId),
            "Incremental save must NOT materialize untouched 4 MB stream object.");
        Assert.Equal(pdfBytes.Length, save.PreservedOriginalBytes);
        Assert.True(save.Bytes.AsSpan(0, pdfBytes.Length).SequenceEqual(pdfBytes));
        Assert.True(save.AppendedBytes > 0 && save.AppendedBytes < 16 * 1024);

        // Reopen and verify edits + untouched 4 MB stream payload integrity
        using var reopened = PdfDocument.Open(save.Bytes);
        Assert.False(reopened.WasRepaired);
        Assert.Equal(10, reopened.PageCount);
        Assert.Equal("Incrementally Updated 4MB Doc", reopened.GetMetadata().Title);
        Assert.Equal(90, reopened.GetPagesInfo()[0].Rotation);

        var reopenedStream = Assert.IsType<PdfStream>(reopened.Resolve(new PdfIndirectRef(binaryObjId, 0)));
        Assert.True(reopenedStream.RawMemory.Span.SequenceEqual(expectedPayload));
    }

    [Fact]
    public void PdfStream_DeepClone_SharesMemoryZeroCopy_AndMutationDoesNotAffectOriginal()
    {
        byte[] backing = new byte[1024];
        for (int i = 0; i < backing.Length; i++) backing[i] = (byte)(i & 0xFF);

        // Create a stream backed by a sub-slice of backing array
        ReadOnlyMemory<byte> slice = backing.AsMemory(100, 512);
        var dict = new PdfDictionary();
        dict.SetInt("Length", slice.Length);
        var original = new PdfStream(dict, slice);

        var clone = Assert.IsType<PdfStream>(original.DeepClone());

        // Verify zero-copy: both RawMemory values reference the exact same array and offset
        Assert.True(MemoryMarshal.TryGetArray(original.RawMemory, out ArraySegment<byte> origSeg));
        Assert.True(MemoryMarshal.TryGetArray(clone.RawMemory, out ArraySegment<byte> cloneSeg));
        Assert.Same(origSeg.Array, cloneSeg.Array);
        Assert.Equal(origSeg.Offset, cloneSeg.Offset);
        Assert.Equal(origSeg.Count, cloneSeg.Count);

        // Mutate clone via SetUncompressedBytes — original must remain completely intact
        byte[] replacement = Encoding.ASCII.GetBytes("Completely new cloned content stream payload for testing isolation.");
        clone.SetUncompressedBytes(replacement, compress: true);

        Assert.Equal(512, original.RawMemory.Length);
        Assert.True(original.RawMemory.Span.SequenceEqual(backing.AsSpan(100, 512)));
        Assert.Null(original.Dictionary["Filter"]);

        Assert.Equal("FlateDecode", clone.Dictionary.GetName("Filter"));
        Assert.Equal(replacement, clone.GetDecodedBytes());
    }

    [Fact]
    public void ParsedStream_SharesOriginalPdfBufferZeroCopy_AndMergeSharesWithoutCopying()
    {
        var (pdfBytes, binaryObjId, expectedPayload) = BuildTenPagePdfWith4MbBinaryStream();

        using var doc1 = PdfDocument.Open(pdfBytes);
        var stream1 = Assert.IsType<PdfStream>(doc1.Resolve(new PdfIndirectRef(binaryObjId, 0)));

        // Parsed stream must slice the original pdfBytes array directly (zero copy!)
        Assert.True(MemoryMarshal.TryGetArray(stream1.RawMemory, out ArraySegment<byte> parsedSeg));
        Assert.Same(pdfBytes, parsedSeg.Array);
        Assert.Equal(expectedPayload.Length, parsedSeg.Count);

        // Merge doc1 with a second document and verify the merged stream STILL shares pdfBytes zero-copy!
        using var doc2 = PdfDocument.Create();
        doc2.AddBlankPage();
        using var merged = PdfPageOperations.Merge([doc1, doc2]);

        Assert.Equal(11, merged.PageCount);
        var mergedPage0 = (PdfDictionary)merged.Resolve(merged.GetPageRefs()[0])!;
        var mergedRes = (PdfDictionary)merged.Resolve(mergedPage0["Resources"])!;
        var mergedXObj = (PdfDictionary)merged.Resolve(mergedRes["XObject"])!;
        var mergedStream = Assert.IsType<PdfStream>(merged.Resolve(mergedXObj["Im4MB"]));

        Assert.True(MemoryMarshal.TryGetArray(mergedStream.RawMemory, out ArraySegment<byte> mergedSeg));
        Assert.Same(pdfBytes, mergedSeg.Array);
        Assert.Equal(parsedSeg.Offset, mergedSeg.Offset);
        Assert.Equal(parsedSeg.Count, mergedSeg.Count);
    }

    [Fact]
    public void SlicedCompressedStream_DecodesDirectlyWithoutMaterializingRawBytes()
    {
        byte[] plain = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Zero-copy FlateDecode stream payload! ", 64)));
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(plain, 0, plain.Length);
            compressed = ms.ToArray();
        }

        // Embed compressed bytes inside a larger buffer with prefix & suffix padding
        byte[] container = new byte[compressed.Length + 64];
        Buffer.BlockCopy(compressed, 0, container, 32, compressed.Length);

        var dict = new PdfDictionary();
        dict.SetName("Filter", "FlateDecode");
        var stm = new PdfStream(dict, container.AsMemory(32, compressed.Length));

        Assert.Equal(plain, stm.GetDecodedBytes());
        Assert.Equal(plain, PdfFilterPipeline.Decode(dict, container.AsSpan(32, compressed.Length)).Bytes);
    }

    [Fact]
    public void CachedPageRefs_ReflectsAddBlankPage_RemovePage_RearrangePages_AndMerge_AndProtectsInternalCache()
    {
        using var doc = PdfDocument.Create();
        Assert.Empty(doc.GetPageRefs());
        Assert.Equal(0, doc.PageCount);

        // 1. AddBlankPage invalidates cache
        for (int i = 0; i < 4; i++)
        {
            doc.AddBlankPage();
            doc.SetPageContentBytes(i, Encoding.Latin1.GetBytes($"BT /F1 12 Tf 72 720 Td (PAGE-{i + 1}) Tj ET"), compress: false);
            Assert.Equal(i + 1, doc.PageCount);
            Assert.Equal(i + 1, doc.GetPageRefs().Count);
        }

        // Mutating caller snapshot must NOT corrupt internal cache
        var snapshot = doc.GetPageRefs();
        var originalOrder = snapshot.Select(r => r.ObjectNumber).ToArray();
        snapshot.Clear();
        Assert.Equal(4, doc.PageCount);
        Assert.Equal(originalOrder, doc.GetPageRefs().Select(r => r.ObjectNumber).ToArray());

        // 2. RearrangePages [3, 1, 0, 2] -> PAGE-4, PAGE-2, PAGE-1, PAGE-3
        doc.RearrangePages([3, 1, 0, 2]);
        Assert.Equal(4, doc.PageCount);
        Assert.Equal(
            [originalOrder[3], originalOrder[1], originalOrder[0], originalOrder[2]],
            doc.GetPageRefs().Select(r => r.ObjectNumber).ToArray());
        Assert.Contains("PAGE-4", Encoding.Latin1.GetString(doc.GetPageContentBytes(0)));
        Assert.Contains("PAGE-2", Encoding.Latin1.GetString(doc.GetPageContentBytes(1)));
        Assert.Contains("PAGE-1", Encoding.Latin1.GetString(doc.GetPageContentBytes(2)));
        Assert.Contains("PAGE-3", Encoding.Latin1.GetString(doc.GetPageContentBytes(3)));

        // 3. RemovePage(1) removes PAGE-2 -> remaining: PAGE-4, PAGE-1, PAGE-3
        doc.RemovePage(1);
        Assert.Equal(3, doc.PageCount);
        Assert.Equal(
            [originalOrder[3], originalOrder[0], originalOrder[2]],
            doc.GetPageRefs().Select(r => r.ObjectNumber).ToArray());
        Assert.Contains("PAGE-4", Encoding.Latin1.GetString(doc.GetPageContentBytes(0)));
        Assert.Contains("PAGE-1", Encoding.Latin1.GetString(doc.GetPageContentBytes(1)));
        Assert.Contains("PAGE-3", Encoding.Latin1.GetString(doc.GetPageContentBytes(2)));

        // Verify persisted through save & reopen
        using var reopened = PdfDocument.Open(doc.ToArray());
        Assert.Equal(3, reopened.PageCount);
        Assert.Contains("PAGE-4", Encoding.Latin1.GetString(reopened.GetPageContentBytes(0)));
        Assert.Contains("PAGE-1", Encoding.Latin1.GetString(reopened.GetPageContentBytes(1)));
        Assert.Contains("PAGE-3", Encoding.Latin1.GetString(reopened.GetPageContentBytes(2)));

        // 4. Merge updates target's cached page refs accurately
        using var extra = PdfDocument.Create();
        extra.AddBlankPage();
        extra.SetPageContentBytes(0, Encoding.Latin1.GetBytes("BT /F1 12 Tf 72 720 Td (EXTRA-PAGE) Tj ET"), compress: false);

        using var merged = PdfPageOperations.Merge([reopened, extra]);
        Assert.Equal(4, merged.PageCount);
        Assert.Equal(4, merged.GetPageRefs().Count);
        Assert.Contains("PAGE-4", Encoding.Latin1.GetString(merged.GetPageContentBytes(0)));
        Assert.Contains("EXTRA-PAGE", Encoding.Latin1.GetString(merged.GetPageContentBytes(3)));
    }

    [Fact]
    public void AccessingDocObjects_MaterializesAllObjectsLazily_AndMatchesFullParse()
    {
        var (pdfBytes, binaryObjId, _) = BuildTenPagePdfWith4MbBinaryStream();

        var fullParsed = new PdfParser(pdfBytes).ParseAll();
        var expectedIds = fullParsed.Objects
            .Where(kv => !(kv.Value is PdfStream s && s.Dictionary.GetName("Type") is "XRef" or "ObjStm"))
            .Select(kv => kv.Key)
            .OrderBy(id => id)
            .ToArray();

        using var doc = PdfDocument.Open(pdfBytes);
        Assert.Equal(0, doc.LoadedObjectCount);
        Assert.False(doc.IsObjectLoaded(binaryObjId));

        // Accessing doc.Objects triggers full materialization transparently
        var allObjects = doc.Objects;
        Assert.True(doc.IsObjectLoaded(binaryObjId));
        Assert.Equal(expectedIds.Length, doc.LoadedObjectCount);
        Assert.Equal(expectedIds, allObjects.Keys.OrderBy(id => id).ToArray());
    }

    [Fact]
    public void DamagedXRef_MissingStartXRef_AndLeadingGarbage_StillRecoverCleanly()
    {
        using var src = PdfDocument.Create();
        src.SetMetadata(new PdfMetadata { Title = "Recovery Verification" });
        src.AddBlankPage();
        src.SetPageContentBytes(0, Encoding.Latin1.GetBytes("BT /F1 12 Tf 72 720 Td (Intact Text) Tj ET"), compress: false);
        byte[] valid = src.ToArray();

        // Case 1: Broken XRef offsets
        string text = Encoding.Latin1.GetString(valid);
        int xrefIdx = text.LastIndexOf("\nxref\n", StringComparison.Ordinal);
        Assert.True(xrefIdx > 0);
        string corruptedXref = text[..xrefIdx] + System.Text.RegularExpressions.Regex.Replace(
            text[xrefIdx..], @"\b\d{10} 00000 n\b", "0000088888 00000 n");
        using (var doc = PdfDocument.Open(Encoding.Latin1.GetBytes(corruptedXref)))
        {
            Assert.True(doc.WasRepaired);
            Assert.False(doc.CanIncrementalSave);
            Assert.Equal(1, doc.PageCount);
            Assert.Equal("Recovery Verification", doc.GetMetadata().Title);
        }

        // Case 2: Missing startxref
        int startXrefIdx = text.LastIndexOf("startxref", StringComparison.Ordinal);
        Assert.True(startXrefIdx > 0);
        using (var doc = PdfDocument.Open(Encoding.Latin1.GetBytes(text[..startXrefIdx])))
        {
            Assert.True(doc.WasRepaired);
            Assert.False(doc.CanIncrementalSave);
            Assert.Equal(1, doc.PageCount);
            Assert.Equal("Recovery Verification", doc.GetMetadata().Title);
        }

        // Case 3: Leading garbage before %PDF header
        byte[] garbage = Encoding.ASCII.GetBytes("JUNK-HEADER-BYTES-1234567890\r\n");
        byte[] prefixed = new byte[garbage.Length + valid.Length];
        Buffer.BlockCopy(garbage, 0, prefixed, 0, garbage.Length);
        Buffer.BlockCopy(valid, 0, prefixed, garbage.Length, valid.Length);
        using (var doc = PdfDocument.Open(prefixed))
        {
            Assert.True(doc.WasRepaired);
            Assert.False(doc.CanIncrementalSave);
            Assert.Contains(doc.RepairWarnings, w => w.Contains("leading garbage", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1, doc.PageCount);
            Assert.Equal("Recovery Verification", doc.GetMetadata().Title);
        }
    }
}
