using System.IO.Compression;
using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Filters;
using PdfX.Core.IO;
using PdfX.Core.Syntax;
using PdfX.Layout.Fluent;
using Xunit;

namespace PdfX.Tests;

public sealed class ParserRobustnessTests
{
    // =========================================================================
    // 1. Stream Filters: Vectors, Round-Trips, Predictors, Chains, Pass-Through
    // =========================================================================

    [Fact]
    public void AsciiHexDecode_KnownVector_AndAbbreviatedName_AndOddNibble()
    {
        var dict = new PdfDictionary();
        dict.SetName("Filter", "AHx");
        // "Hello" = 48 65 6C 6C 6F, plus odd nibble 'A' -> 0xA0, with whitespace & EOD '>'
        var stm = new PdfStream(dict, Encoding.ASCII.GetBytes("48 65\r\n6c 6C 6f A>ignored"));

        byte[] decoded = stm.GetDecodedBytes();
        Assert.Equal(new byte[] { 0x48, 0x65, 0x6C, 0x6C, 0x6F, 0xA0 }, decoded);
    }

    [Fact]
    public void Ascii85Decode_StandardRfcVector_AndZeroShortcut_AndRoundTrip()
    {
        // Classic Adobe / Wikipedia ASCII85 vector
        const string expected = "Man is distinguished, not only by his reason, but by this singular passion from other animals, which is a lust of the mind, that by a perseverance of delight in the continued and indefatigable generation of knowledge, exceeds the short vehemence of any carnal pleasure.";
        const string encoded =
            "9jqo^BlbD-BleB1DJ+*+F(f,q/0JhKF<GL>Cj@.4Gp$d7F!,L7@<6@)/0JDEF<G%<+EV:2F!,O<DJ+*.@<*K0@<6L(Df-\\0Ec5e;DffZ(EZee.Bl.9pF\"AGXBPCsi+DGm>@3BB/F*&OCAfu2/AKYi(DIb:@FD,*)+C]U=@3BN#EcYf8ATD3s@q?d$AftVqCh[NqF<G:8+EV:.+Cf>-FD5W8ARlolDIal(DId<j@<?3r@:F%a+D58'ATD4$Bl@l3De:,-DJs`8ARoFb/0JMK@qB4^F!,R<AKZ&-DfTqBG%G>uD.RTpAKYo'+CT/5+Cei#DII?(E,9)oF*2M7/c~>";

        var dict = new PdfDictionary();
        dict.SetName("Filter", "A85");
        var stm = new PdfStream(dict, Encoding.ASCII.GetBytes(encoded));
        Assert.Equal(expected, Encoding.ASCII.GetString(stm.GetDecodedBytes()));

        // 'z' shortcut + trailing partial groups (1, 2, 3 bytes)
        foreach (int len in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 13 })
        {
            byte[] data = new byte[len];
            for (int i = 0; i < len; i++) data[i] = i < 4 ? (byte)0 : (byte)(i * 37);
            byte[] a85 = Ascii85Filter.Encode(data);
            if (len >= 4) Assert.Contains((byte)'z', a85);
            Assert.Equal(data, Ascii85Filter.Decode(a85));
        }
    }

    [Fact]
    public void LzwDecode_RoundTrip_EarlyChange1_And_EarlyChange0_AcrossBitWidthTransitions()
    {
        // Build a 12 KB payload with enough distinct substrings to cross 9->10->11->12 bit widths and table resets
        var payload = new byte[12288];
        uint rng = 0x12345678;
        for (int i = 0; i < payload.Length; i++)
        {
            rng = rng * 1664525 + 1013904223;
            payload[i] = (i % 7 == 0) ? (byte)(rng >> 24) : (byte)((i * 13 + (i / 17)) & 0x3F);
        }

        foreach (bool earlyChange in new[] { true, false })
        {
            byte[] encoded = LzwFilter.Encode(payload, earlyChange);
            var dict = new PdfDictionary();
            dict.SetName("Filter", "LZW");
            var parms = new PdfDictionary();
            parms.SetInt("EarlyChange", earlyChange ? 1 : 0);
            dict["DecodeParms"] = parms;

            var stm = new PdfStream(dict, encoded);
            byte[] decoded = stm.GetDecodedBytes();
            Assert.Equal(payload, decoded);
        }
    }

    [Fact]
    public void RunLengthDecode_RoundTrip_AndKnownVector()
    {
        // Known vector: 2 literal bytes (1, 'A', 'B'), 4 repeated 'C' (253, 'C'), EOD (128)
        byte[] vector = [1, (byte)'A', (byte)'B', 253, (byte)'C', 128, 99];
        var dict = new PdfDictionary();
        dict.SetName("Filter", "RL");
        var stm = new PdfStream(dict, vector);
        Assert.Equal("ABCCCC", Encoding.ASCII.GetString(stm.GetDecodedBytes()));

        // Round-trip mixed runs and literals
        byte[] original = Encoding.ASCII.GetBytes("AAAAAAABBCDEFGGGGGGGGGGGGGG1234567890ZZZZZZ");
        byte[] encoded = RunLengthFilter.Encode(original);
        Assert.Equal(original, RunLengthFilter.Decode(encoded));
    }

    [Fact]
    public void TiffPredictor2_Decodes8BitRgb_And_16Bit_And_4Bit()
    {
        // 8-bit RGB, 3 columns, 2 rows:
        // Row 0: [10, 20, 30], [15, 25, 35], [25, 20, 40]
        // Diffs: [10, 20, 30], [ 5,  5,  5], [10, 251, 5]
        byte[] expected8 = [10, 20, 30, 15, 25, 35, 25, 20, 40, 100, 50, 0, 110, 60, 10, 120, 70, 20];
        byte[] diffed8 = [10, 20, 30, 5, 5, 5, 10, 251, 5, 100, 50, 0, 10, 10, 10, 10, 10, 10];

        var parms8 = new PdfDictionary();
        parms8.SetInt("Predictor", 2);
        parms8.SetInt("Columns", 3);
        parms8.SetInt("Colors", 3);
        parms8.SetInt("BitsPerComponent", 8);

        var dict = new PdfDictionary();
        dict.SetName("Filter", "Fl");
        dict["DecodeParms"] = parms8;
        var stm = new PdfStream(dict, CompressZlib(diffed8));
        Assert.Equal(expected8, stm.GetDecodedBytes());

        // 16-bit grayscale, 3 columns, 1 row: 0x0100, 0x0150, 0x0200 -> diffs 0x0100, 0x0050, 0x00B0
        byte[] diffed16 = [0x01, 0x00, 0x00, 0x50, 0x00, 0xB0];
        byte[] expected16 = [0x01, 0x00, 0x01, 0x50, 0x02, 0x00];
        var parms16 = new PdfDictionary();
        parms16.SetInt("Predictor", 2);
        parms16.SetInt("Columns", 3);
        parms16.SetInt("Colors", 1);
        parms16.SetInt("BitsPerComponent", 16);
        Assert.Equal(expected16, PdfPredictor.Decode(diffed16, parms16));

        // 4-bit grayscale, 4 columns, 1 row: samples [2, 5, 1, 9] -> diffs [2, 3, 12, 8] -> bytes [0x23, 0xC8]
        byte[] diffed4 = [0x23, 0xC8];
        byte[] expected4 = [0x25, 0x19];
        var parms4 = new PdfDictionary();
        parms4.SetInt("Predictor", 2);
        parms4.SetInt("Columns", 4);
        parms4.SetInt("Colors", 1);
        parms4.SetInt("BitsPerComponent", 4);
        Assert.Equal(expected4, PdfPredictor.Decode(diffed4, parms4));
    }

    [Fact]
    public void FilterChain_WithAlignedDecodeParmsArray_DecodesAllStages()
    {
        // Encode order: RunLength -> PNG Predictor 12 (Up) -> Flate -> ASCII85
        // Decode order: [A85, Fl (with Predictor 12), RL]
        byte[] original = Encoding.ASCII.GetBytes("AAAAAAAABBBBBBBBCCCCCCCCDDDDDDDD");
        byte[] rle = RunLengthFilter.Encode(original);

        // Pad rle to multiple of 4 columns for PNG Up predictor
        int cols = 4;
        int paddedLen = ((rle.Length + cols - 1) / cols) * cols;
        byte[] padded = new byte[paddedLen];
        Buffer.BlockCopy(rle, 0, padded, 0, rle.Length);
        if (paddedLen > rle.Length)
            padded[rle.Length] = 128; // EOD

        // Apply PNG Up (filterType = 2) per 4-byte row
        int rows = paddedLen / cols;
        var pngEncoded = new byte[rows * (cols + 1)];
        for (int r = 0; r < rows; r++)
        {
            pngEncoded[r * (cols + 1)] = 2; // Up
            for (int c = 0; c < cols; c++)
            {
                byte cur = padded[r * cols + c];
                byte up = r > 0 ? padded[(r - 1) * cols + c] : (byte)0;
                pngEncoded[r * (cols + 1) + 1 + c] = (byte)(cur - up);
            }
        }

        byte[] flated = CompressZlib(pngEncoded);
        byte[] a85 = Ascii85Filter.Encode(flated);

        var dict = new PdfDictionary();
        dict["Filter"] = new PdfArray(new PdfName("A85"), new PdfName("Fl"), new PdfName("RL"));
        var flParms = new PdfDictionary();
        flParms.SetInt("Predictor", 12);
        flParms.SetInt("Columns", cols);
        dict["DecodeParms"] = new PdfArray(PdfNull.Instance, flParms, PdfNull.Instance);

        var stm = new PdfStream(dict, a85);
        var res = stm.GetDecodedResult();
        Assert.True(res.IsFullyDecoded);
        Assert.Null(res.HaltedAtFilter);
        Assert.Equal(original, res.Bytes);
    }

    [Theory]
    [InlineData("DCTDecode", "DCTDecode")]
    [InlineData("DCT", "DCTDecode")]
    [InlineData("JPXDecode", "JPXDecode")]
    [InlineData("CCITTFaxDecode", "CCITTFaxDecode")]
    [InlineData("JBIG2Decode", "JBIG2Decode")]
    public void ImageCodecs_PassThrough_HaltsChainAndExposesFilterName(string codecName, string expectedCanonical)
    {
        byte[] fakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9];
        byte[] a85Wrapped = Ascii85Filter.Encode(fakeJpeg);

        var dict = new PdfDictionary();
        dict["Filter"] = new PdfArray(new PdfName("A85"), new PdfName(codecName));
        var stm = new PdfStream(dict, a85Wrapped);

        var result = stm.GetDecodedResult();
        Assert.False(result.IsFullyDecoded);
        Assert.Equal(expectedCanonical, result.HaltedAtFilter);
        Assert.Equal(fakeJpeg, result.Bytes);
        // Backward-compatible GetDecodedBytes returns the pass-through bytes without throwing
        Assert.Equal(fakeJpeg, stm.GetDecodedBytes());
    }

    [Fact]
    public void UnknownFilter_ThrowsPdfFilterException()
    {
        var dict = new PdfDictionary();
        dict.SetName("Filter", "FutureQuantumCodec");
        var stm = new PdfStream(dict, [1, 2, 3]);

        var ex = Assert.Throws<PdfFilterException>(() => stm.GetDecodedBytes());
        Assert.Equal("FutureQuantumCodec", ex.FilterName);
    }

    // =========================================================================
    // 2. XRef Recovery & Damaged-File Tolerance
    // =========================================================================

    [Fact]
    public void BrokenXRefOffsets_RebuildsXRef_SetsWasRepaired_AndRecoversDocument()
    {
        byte[] valid = DocumentBuilder.Create(d => d
            .Meta("Recovered Title", "Author")
            .Heading("Hello Recovery")
            .Paragraph("Body text stays readable.")).GeneratePdfBytes();

        // Corrupt the xref table offsets by replacing every 10-digit offset with 0000099999
        string text = Encoding.Latin1.GetString(valid);
        int xrefIdx = text.LastIndexOf("\nxref\n", StringComparison.Ordinal);
        if (xrefIdx < 0) xrefIdx = text.LastIndexOf("\r\nxref\r\n", StringComparison.Ordinal);
        Assert.True(xrefIdx > 0);
        string head = text[..xrefIdx];
        string tail = text[xrefIdx..];
        string corruptedTail = System.Text.RegularExpressions.Regex.Replace(
            tail, @"\b\d{10} 00000 n\b", "0000099999 00000 n");
        Assert.NotEqual(tail, corruptedTail);
        byte[] broken = Encoding.Latin1.GetBytes(head + corruptedTail);

        using var doc = PdfDocument.Open(broken);
        Assert.True(doc.WasRepaired);
        Assert.NotEmpty(doc.RepairWarnings);
        Assert.False(doc.CanIncrementalSave);
        Assert.Equal(1, doc.PageCount);
        Assert.Equal("Recovered Title", doc.GetMetadata().Title);
    }

    [Fact]
    public void MissingXRef_AndMissingTrailer_RecoversCatalog_AndPicksLatestObjectDefinition()
    {
        // Construct a raw PDF with NO xref table, NO trailer, NO startxref, missing endobj,
        // CRLF variants, and object 3 redefined later in the file.
        string rawPdf =
            "%PDF-1.7\r\n" +
            "1 0 obj\r\n<< /Type /Catalog /Pages 2 0 R >>\r\n" + // missing endobj
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n" +
            "3 0 obj\r<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>\rendobj\r" +
            "3 0 obj\r\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Rotate 90 >>\r\nendobj\r\n";

        using var doc = PdfDocument.Open(Encoding.Latin1.GetBytes(rawPdf));
        Assert.True(doc.WasRepaired);
        Assert.NotEmpty(doc.RepairWarnings);
        Assert.Equal(1, doc.PageCount);

        var page = doc.GetPagesInfo()[0];
        Assert.Equal(612, page.Width);
        Assert.Equal(792, page.Height);
        Assert.Equal(90, page.Rotation);
    }

    [Fact]
    public void MissingXRef_WithObjectStream_RecoversCompressedObjects()
    {
        // Object 4 is an /ObjStm containing compressed object 2 (/Pages) and object 3 (/Page)
        string header = "2 0 3 45 ";
        string obj2 = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>    "; // 45 bytes
        string obj3 = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 400] >>";
        byte[] objStmBytes = Encoding.Latin1.GetBytes(header + obj2 + obj3);
        byte[] compressed = CompressZlib(objStmBytes);

        using var ms = new MemoryStream();
        void WriteAscii(string s) => ms.Write(Encoding.Latin1.GetBytes(s));
        WriteAscii("%PDF-1.5\n");
        WriteAscii("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        WriteAscii($"4 0 obj\n<< /Type /ObjStm /N 2 /First {header.Length} /Filter /FlateDecode /Length {compressed.Length} >>\nstream\n");
        ms.Write(compressed);
        WriteAscii("\nendstream\nendobj\n");

        using var doc = PdfDocument.Open(ms.ToArray());
        Assert.True(doc.WasRepaired);
        Assert.Equal(1, doc.PageCount);
        var page = doc.GetPagesInfo()[0];
        Assert.Equal(300, page.Width);
        Assert.Equal(400, page.Height);
    }

    [Fact]
    public void LeadingGarbageBeforePdfHeader_IsToleratedAndFlaggedAsRepaired()
    {
        byte[] valid = DocumentBuilder.Create(d => d.Meta("Prefixed Doc").Heading("Test")).GeneratePdfBytes();
        byte[] garbage = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/pdf\r\n\r\nGARBAGE!!!");
        byte[] prefixed = new byte[garbage.Length + valid.Length];
        Buffer.BlockCopy(garbage, 0, prefixed, 0, garbage.Length);
        Buffer.BlockCopy(valid, 0, prefixed, garbage.Length, valid.Length);

        using var doc = PdfDocument.Open(prefixed);
        Assert.True(doc.WasRepaired);
        Assert.Contains(doc.RepairWarnings, w => w.Contains("leading garbage", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, doc.PageCount);
        Assert.Equal("Prefixed Doc", doc.GetMetadata().Title);
    }

    [Fact]
    public void WrongStreamLength_FallsBackToEndstreamScan()
    {
        string streamBody = "BT /F1 12 Tf 72 720 Td (Recovered Stream) Tj ET";
        // Declare wrong /Length 3 (too short) and another with /Length 99999 (too long)
        foreach (int wrongLength in new[] { 3, 99999 })
        {
            string rawPdf =
                "%PDF-1.7\r\n" +
                "1 0 obj\r\n<< /Type /Catalog /Pages 2 0 R >>\r\nendobj\r\n" +
                "2 0 obj\r\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\r\nendobj\r\n" +
                "3 0 obj\r\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R >>\r\nendobj\r\n" +
                $"4 0 obj\r\n<< /Length {wrongLength} >>\r\nstream\r\n{streamBody}\r\nendstream\r\nendobj\r\n" +
                "trailer\r\n<< /Root 1 0 R >>\r\n";

            using var doc = PdfDocument.Open(Encoding.Latin1.GetBytes(rawPdf));
            Assert.True(doc.WasRepaired);
            string content = Encoding.Latin1.GetString(doc.GetPageContentBytes(0));
            Assert.Equal(streamBody, content);
        }
    }

    // =========================================================================
    // 3. Hostile-Input Hardening Limits
    // =========================================================================

    [Fact]
    public void DeeplyNestedArrays_ThrowsPdfLimitException_InsteadOfStackOverflow()
    {
        int depth = 1500;
        var sb = new StringBuilder(depth * 2 + 128);
        sb.Append("%PDF-1.7\n1 0 obj\n");
        sb.Append('[', depth);
        sb.Append('1');
        sb.Append(']', depth);
        sb.Append("\nendobj\n");

        var ex = Assert.Throws<PdfLimitException>(() =>
            PdfDocument.Open(Encoding.ASCII.GetBytes(sb.ToString())));
        Assert.Equal(nameof(PdfParserOptions.MaxNestingDepth), ex.LimitName);
    }

    [Fact]
    public void SelfReferencingIndirectObjects_ThrowsPdfLimitException_InsteadOfInfiniteLoop()
    {
        // Direct self-cycle: 1 0 obj -> 1 0 R
        string selfCyclePdf =
            "%PDF-1.7\n" +
            "1 0 obj\n1 0 R\nendobj\n" +
            "trailer\n<< /Root 1 0 R >>\n";

        using var doc1 = PdfDocument.Open(Encoding.ASCII.GetBytes(selfCyclePdf));
        var ex1 = Assert.Throws<PdfLimitException>(() => doc1.Resolve(new PdfIndirectRef(1, 0)));
        Assert.Equal(nameof(PdfParserOptions.MaxIndirectRefDepth), ex1.LimitName);

        // Mutual cycle: 1 -> 2 -> 1
        string mutualCyclePdf =
            "%PDF-1.7\n" +
            "1 0 obj\n2 0 R\nendobj\n" +
            "2 0 obj\n1 0 R\nendobj\n" +
            "trailer\n<< /Root 1 0 R >>\n";

        using var doc2 = PdfDocument.Open(Encoding.ASCII.GetBytes(mutualCyclePdf));
        var ex2 = Assert.Throws<PdfLimitException>(() => doc2.Resolve(new PdfIndirectRef(1, 0)));
        Assert.Equal(nameof(PdfParserOptions.MaxIndirectRefDepth), ex2.LimitName);

        // Stream /Length self-referencing cycle during parsing
        string streamLenCyclePdf =
            "%PDF-1.7\n" +
            "1 0 obj\n<< /Length 1 0 R >>\nstream\nabc\nendstream\nendobj\n" +
            "xref\n0 2\n0000000000 65535 f \n0000000009 00000 n \n" +
            "trailer\n<< /Size 2 /Root 1 0 R >>\nstartxref\n68\n%%EOF\n";

        var ex3 = Assert.Throws<PdfLimitException>(() =>
            PdfDocument.Open(Encoding.ASCII.GetBytes(streamLenCyclePdf)));
        Assert.Equal(nameof(PdfParserOptions.MaxIndirectRefDepth), ex3.LimitName);
    }

    [Fact]
    public void DecompressionBomb_BlockedByRatioAndSizeLimits()
    {
        // 4 MB of zeros compresses to ~4 KB (~1000:1 ratio)
        byte[] zeros = new byte[4 * 1024 * 1024];
        byte[] bomb = CompressZlib(zeros);
        Assert.True(bomb.Length < 16384);

        var dict = new PdfDictionary();
        dict.SetName("Filter", "FlateDecode");
        var stm = new PdfStream(dict, bomb);

        // Blocked by default decompression-ratio guard
        var ratioEx = Assert.Throws<PdfLimitException>(() => stm.GetDecodedBytes());
        Assert.Equal(nameof(PdfParserOptions.MaxDecompressionRatio), ratioEx.LimitName);

        // Blocked by explicit MaxDecompressedBytes limit even when ratio guard is relaxed
        var sizeOpts = new PdfParserOptions
        {
            MaxDecompressedBytes = 64 * 1024,
            MaxDecompressionRatio = 100_000.0
        };
        var sizeEx = Assert.Throws<PdfLimitException>(() => stm.GetDecodedBytes(sizeOpts));
        Assert.Equal(nameof(PdfParserOptions.MaxDecompressedBytes), sizeEx.LimitName);
    }

    [Fact]
    public void MaxObjectStreamsLimit_ThrowsPdfLimitException()
    {
        var sb = new StringBuilder();
        sb.Append("%PDF-1.5\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        sb.Append("2 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n");
        for (int i = 0; i < 4; i++)
        {
            string body = $"{100 + i} 0 null";
            sb.Append($"{10 + i} 0 obj\n<< /Type /ObjStm /N 1 /First 6 /Length {body.Length} >>\nstream\n{body}\nendstream\nendobj\n");
        }

        var opts = new PdfParserOptions { MaxObjectStreams = 2 };
        var ex = Assert.Throws<PdfLimitException>(() =>
            PdfDocument.Open(Encoding.ASCII.GetBytes(sb.ToString()), opts));
        Assert.Equal(nameof(PdfParserOptions.MaxObjectStreams), ex.LimitName);
    }

    private static byte[] CompressZlib(byte[] plain)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(plain, 0, plain.Length);
        return ms.ToArray();
    }
}
