using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace PdfX.Tests.Fixtures;

public sealed record RealWorldPdfSample(
    string Name,
    byte[] Bytes,
    bool IsDamaged = false,
    bool IsEncrypted = false,
    int ExpectedMinPages = 1,
    string? ExpectedTextHint = null);

/// <summary>
/// Synthesizes realistic, raw hand-assembled PDF byte streams (without using PdfX's writer)
/// covering real-world producer idioms (PDF 1.5 ObjStm/XRef streams, Word Type0/ToUnicode,
/// LaTeX Type1/Differences, Chrome cm+TJ kerning, Form XObjects, multi-/Prev incremental updates,
/// RC4/AES encryption, ASCII85/LZW filters, linearized layout) plus damaged/adversarial variants.
/// </summary>
public static class RealWorldPdfFactory
{
    private static readonly byte[] BinaryHeaderComment = [(byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n'];

    private static readonly byte[] StandardPadding =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41,
        0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80,
        0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A
    ];

    public static IReadOnlyList<RealWorldPdfSample> CreateAll() =>
    [
        CreatePdf15XRefStreamAndObjStm(),
        CreateWordType0IdentityHToUnicode(),
        CreateLatexType1Differences(),
        CreateChromeCmTransformsAndTjKerning(),
        CreateFormXObjectWithText(),
        CreateMultiPrevIncrementalUpdates(),
        CreateEncryptedRc4_128(),
        CreateEncryptedAes128(),
        CreateAscii85Stream(),
        CreateLzwStream(),
        CreateLinearizedLooking(),
        CreateDamagedWrongXRefOffsets(),
        CreateDamagedMissingStartXRef(),
        CreateDamagedTruncatedFile(),
        CreateDamagedGarbagePrefix(),
        CreateDamagedWrongStreamLength()
    ];

    public static RealWorldPdfSample CreatePdf15XRefStreamAndObjStm()
    {
        using var ms = new MemoryStream();
        WriteAscii(ms, "%PDF-1.5\n");
        ms.Write(BinaryHeaderComment);

        // Objects 1 (Catalog), 2 (Pages), 3 (Page) are packed inside Object Stream 5.
        const string obj1 = "<< /Type /Catalog /Pages 2 0 R >>";
        const string obj2 = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";
        const string obj3 = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 6 0 R >>";

        string body = $"{obj1}\n{obj2}\n{obj3}\n";
        int off1 = 0;
        int off2 = obj1.Length + 1;
        int off3 = off2 + obj2.Length + 1;
        string header = $"1 {off1} 2 {off2} 3 {off3}\n";
        byte[] objStmPlain = Encoding.ASCII.GetBytes(header + body);
        byte[] objStmFlate = FlateCompress(objStmPlain);

        long off4 = ms.Position;
        WriteAscii(ms, "4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");

        long off5 = ms.Position;
        WriteAscii(ms, $"5 0 obj\n<< /Type /ObjStm /N 3 /First {header.Length} /Filter /FlateDecode /Length {objStmFlate.Length} >>\nstream\n");
        ms.Write(objStmFlate);
        WriteAscii(ms, "\nendstream\nendobj\n");

        byte[] contentFlate = FlateCompress(Encoding.ASCII.GetBytes("BT /F1 12 Tf 72 720 Td (Hello from PDF 1.5 ObjStm) Tj ET\n"));
        long off6 = ms.Position;
        WriteAscii(ms, $"6 0 obj\n<< /Filter /FlateDecode /Length {contentFlate.Length} >>\nstream\n");
        ms.Write(contentFlate);
        WriteAscii(ms, "\nendstream\nendobj\n");

        // XRef stream (object 7) with /W [1 2 1] for objects 0..7
        long off7 = ms.Position;
        using var xrefData = new MemoryStream();
        WriteXRefStreamEntry(xrefData, 0, 0, 255);      // obj 0: free
        WriteXRefStreamEntry(xrefData, 2, 5, 0);        // obj 1: in ObjStm 5, index 0
        WriteXRefStreamEntry(xrefData, 2, 5, 1);        // obj 2: in ObjStm 5, index 1
        WriteXRefStreamEntry(xrefData, 2, 5, 2);        // obj 3: in ObjStm 5, index 2
        WriteXRefStreamEntry(xrefData, 1, (int)off4, 0);// obj 4: normal
        WriteXRefStreamEntry(xrefData, 1, (int)off5, 0);// obj 5: ObjStm
        WriteXRefStreamEntry(xrefData, 1, (int)off6, 0);// obj 6: Contents
        WriteXRefStreamEntry(xrefData, 1, (int)off7, 0);// obj 7: XRef stream itself

        byte[] xrefFlate = FlateCompress(xrefData.ToArray());
        WriteAscii(ms, $"7 0 obj\n<< /Type /XRef /Size 8 /W [1 2 1] /Root 1 0 R /Filter /FlateDecode /Length {xrefFlate.Length} >>\nstream\n");
        ms.Write(xrefFlate);
        WriteAscii(ms, "\nendstream\nendobj\n");
        WriteAscii(ms, $"startxref\n{off7}\n%%EOF\n");

        return new RealWorldPdfSample(
            "pdf15_xref_stream_objstm",
            ms.ToArray(),
            ExpectedMinPages: 1,
            ExpectedTextHint: "Hello from PDF 1.5 ObjStm");
    }

    public static RealWorldPdfSample CreateWordType0IdentityHToUnicode()
    {
        string cmap =
            "/CIDInit /ProcSet findresource begin\n" +
            "12 dict begin\n" +
            "begincmap\n" +
            "/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n" +
            "/CMapName /Adobe-Identity-UCS def\n" +
            "/CMapType 2 def\n" +
            "1 begincodespacerange\n" +
            "<0000> <FFFF>\n" +
            "endcodespacerange\n" +
            "9 beginbfchar\n" +
            "<0001> <0048>\n" + // H
            "<0002> <0065>\n" + // e
            "<0003> <006C>\n" + // l
            "<0004> <006F>\n" + // o
            "<0005> <0020>\n" + // space
            "<0006> <0057>\n" + // W
            "<0007> <0072>\n" + // r
            "<0008> <0064>\n" + // d
            "<0009> <0021>\n" + // !
            "endbfchar\n" +
            "1 beginbfrange\n" +
            "<000A> <000C> <0031>\n" + // 1, 2, 3
            "endbfrange\n" +
            "1 beginbfchar\n" +
            "<000D> <20AC>\n" + // €
            "endbfchar\n" +
            "endcmap\n" +
            "CMapName currentdict /CMap defineresource pop\n" +
            "end\n" +
            "end\n";

        byte[] cmapFlate = FlateCompress(Encoding.ASCII.GetBytes(cmap));
        string content =
            "BT\n" +
            "/F1 12 Tf\n" +
            "72 720 Td\n" +
            "<000100020003000300040005000600040007000300080009> Tj\n" +
            "0 -18 Td\n" +
            "<000A000B000C000D> Tj\n" +
            "ET\n";

        var objects = new Dictionary<int, byte[]>
        {
            [1] = Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 8 0 R >>"),
            [4] = Ascii("<< /Type /Font /Subtype /Type0 /BaseFont /ABCDEE+Calibri /Encoding /Identity-H /DescendantFonts [5 0 R] /ToUnicode 7 0 R >>"),
            [5] = Ascii("<< /Type /Font /Subtype /CIDFontType2 /BaseFont /ABCDEE+Calibri /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor 6 0 R /DW 500 >>"),
            [6] = Ascii("<< /Type /FontDescriptor /FontName /ABCDEE+Calibri /Flags 32 /FontBBox [-500 -250 1200 950] /ItalicAngle 0 /Ascent 750 /Descent -250 /CapHeight 700 /StemV 80 >>"),
            [7] = MakeStreamObject("<< /Filter /FlateDecode /Length " + cmapFlate.Length + " >>", cmapFlate),
            [8] = MakeStreamObject("<< /Length " + content.Length + " >>", Ascii(content)),
            [9] = Ascii("<< /Creator (Microsoft Word) /Producer (Microsoft Word for Microsoft 365) /Title (Word Type0 Sample) >>")
        };

        return new RealWorldPdfSample(
            "word_type0_identity_h_tounicode",
            AssembleClassicPdf("1.7", objects, rootId: 1, infoId: 9),
            ExpectedMinPages: 1,
            ExpectedTextHint: "Hello World!");
    }

    public static RealWorldPdfSample CreateLatexType1Differences()
    {
        // Classic LaTeX Type1 font with custom /Differences encoding (ligatures & Euro)
        string content = "BT /F1 11 Tf 72 720 Td (LaTeX \\014le \\015ow \\200100) Tj ET\n";
        var objects = new Dictionary<int, byte[]>
        {
            [1] = Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595.28 841.89] /Resources << /Font << /F1 4 0 R >> >> /Contents 6 0 R >>"),
            [4] = Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /ABCDEF+CMR10 /FirstChar 0 /LastChar 255 /Encoding 5 0 R >>"),
            [5] = Ascii("<< /Type /Encoding /BaseEncoding /WinAnsiEncoding /Differences [12 /fi 13 /fl 39 /quoteright 128 /Euro] >>"),
            [6] = MakeStreamObject("<< /Length " + content.Length + " >>", Ascii(content)),
            [7] = Ascii("<< /Creator (LaTeX with hyperref) /Producer (pdfTeX-1.40.25) >>")
        };

        return new RealWorldPdfSample(
            "latex_type1_differences",
            AssembleClassicPdf("1.5", objects, rootId: 1, infoId: 7),
            ExpectedMinPages: 1,
            ExpectedTextHint: "LaTeX");
    }

    public static RealWorldPdfSample CreateChromeCmTransformsAndTjKerning()
    {
        // Chrome / Skia PDFs routinely scale via 0.75 cm, flip coordinates, and emit TJ kerning arrays
        string content =
            "q\n" +
            "0.75 0 0 0.75 0 0 cm\n" +
            "q\n" +
            "1 0 0 1 40 20 cm\n" +
            "0 0 0 rg\n" +
            "BT\n" +
            "/F1 16 Tf\n" +
            "1 0 0 1 72 900 Tm\n" +
            "[(Chro) -15 (me ) -10 (Ke) 20 (rning ) -250 (Test)] TJ\n" +
            "ET\n" +
            "Q\n" +
            "0.95 0.95 0.95 rg 40 100 200 24 re f\n" +
            "Q\n";

        byte[] flate = FlateCompress(Ascii(content));
        var objects = new Dictionary<int, byte[]>
        {
            [1] = Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"),
            [4] = Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            [5] = MakeStreamObject("<< /Filter /FlateDecode /Length " + flate.Length + " >>", flate),
            [6] = Ascii("<< /Creator (Chromium) /Producer (Skia/PDF m126) >>")
        };

        return new RealWorldPdfSample(
            "chrome_cm_transforms_tj_kerning",
            AssembleClassicPdf("1.4", objects, rootId: 1, infoId: 6),
            ExpectedMinPages: 1,
            ExpectedTextHint: "Chrome Kerning Test");
    }

    public static RealWorldPdfSample CreateFormXObjectWithText()
    {
        string formStream = "BT /F1 12 Tf 10 50 Td (Text inside Form XObject) Tj ET\n";
        string pageStream =
            "BT /F1 12 Tf 72 720 Td (Outer Page Text) Tj ET\n" +
            "q 1 0 0 1 72 600 cm /Fm1 Do Q\n";

        var objects = new Dictionary<int, byte[]>
        {
            [1] = Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> /XObject << /Fm1 6 0 R >> >> /Contents 5 0 R >>"),
            [4] = Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            [5] = MakeStreamObject("<< /Length " + pageStream.Length + " >>", Ascii(pageStream)),
            [6] = MakeStreamObject(
                "<< /Type /XObject /Subtype /Form /BBox [0 0 300 100] /Resources << /Font << /F1 4 0 R >> >> /Length " + formStream.Length + " >>",
                Ascii(formStream))
        };

        return new RealWorldPdfSample(
            "form_xobject_with_text",
            AssembleClassicPdf("1.7", objects, rootId: 1),
            ExpectedMinPages: 1,
            ExpectedTextHint: "Text inside Form XObject");
    }

    public static RealWorldPdfSample CreateMultiPrevIncrementalUpdates()
    {
        // Revision 1
        string rev1Content = "BT /F1 12 Tf 72 720 Td (Revision One) Tj ET\n";
        var rev1Objects = new Dictionary<int, byte[]>
        {
            [1] = Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"),
            [4] = Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            [5] = MakeStreamObject("<< /Length " + rev1Content.Length + " >>", Ascii(rev1Content)),
            [6] = Ascii("<< /Title (Rev 1) /Producer (HandAssembled) >>")
        };

        using var ms = new MemoryStream();
        long xref1 = WriteClassicPdfInto(ms, "1.7", rev1Objects, rootId: 1, infoId: 6);

        // Revision 2: update Info (obj 6)
        long off6Rev2 = ms.Position;
        WriteAscii(ms, "6 0 obj\n<< /Title (Rev 2) /Producer (HandAssembled) >>\nendobj\n");
        long xref2 = ms.Position;
        WriteAscii(ms, "xref\n6 1\n");
        WriteAscii(ms, $"{off6Rev2:D10} 00000 n \n");
        WriteAscii(ms, $"trailer\n<< /Size 7 /Root 1 0 R /Info 6 0 R /Prev {xref1} >>\nstartxref\n{xref2}\n%%EOF\n");

        // Revision 3: update Contents (obj 5) and Info (obj 6)
        string rev3Content = "BT /F1 12 Tf 72 720 Td (Revision Three Final) Tj ET\n";
        long off5Rev3 = ms.Position;
        WriteAscii(ms, "5 0 obj\n");
        ms.Write(MakeStreamObject("<< /Length " + rev3Content.Length + " >>", Ascii(rev3Content)));
        WriteAscii(ms, "\nendobj\n");

        long off6Rev3 = ms.Position;
        WriteAscii(ms, "6 0 obj\n<< /Title (Rev 3) /Producer (HandAssembled) >>\nendobj\n");
        long xref3 = ms.Position;
        WriteAscii(ms, "xref\n5 2\n");
        WriteAscii(ms, $"{off5Rev3:D10} 00000 n \n");
        WriteAscii(ms, $"{off6Rev3:D10} 00000 n \n");
        WriteAscii(ms, $"trailer\n<< /Size 7 /Root 1 0 R /Info 6 0 R /Prev {xref2} >>\nstartxref\n{xref3}\n%%EOF\n");

        return new RealWorldPdfSample(
            "multi_prev_incremental_updates",
            ms.ToArray(),
            ExpectedMinPages: 1,
            ExpectedTextHint: "Revision Three Final");
    }

    public static RealWorldPdfSample CreateEncryptedRc4_128() =>
        CreateEncryptedSample("encrypted_rc4_128", useAes128: false, userPassword: "secret");

    public static RealWorldPdfSample CreateEncryptedAes128() =>
        CreateEncryptedSample("encrypted_aes128", useAes128: true, userPassword: "secret");

    public static RealWorldPdfSample CreateAscii85Stream()
    {
        string plain1 = "BT /F1 12 Tf 72 720 Td (ASCII85 Decoded Text) Tj ET\n";
        byte[] a85 = EncodeAscii85(Ascii(plain1));

        string plain2 = "BT /F1 12 Tf 72 690 Td (Chained ASCII85 Flate Text) Tj ET\n";
        byte[] chained = EncodeAscii85(FlateCompress(Ascii(plain2)));

        var objects = new Dictionary<int, byte[]>
        {
            [1] = Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents [5 0 R 6 0 R] >>"),
            [4] = Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            [5] = MakeStreamObject("<< /Filter /ASCII85Decode /Length " + a85.Length + " >>", a85),
            [6] = MakeStreamObject("<< /Filter [/ASCII85Decode /FlateDecode] /Length " + chained.Length + " >>", chained)
        };

        return new RealWorldPdfSample(
            "ascii85_and_chained_stream",
            AssembleClassicPdf("1.7", objects, rootId: 1),
            ExpectedMinPages: 1,
            ExpectedTextHint: "ASCII85 Decoded Text");
    }

    public static RealWorldPdfSample CreateLzwStream()
    {
        string plain = "BT /F1 12 Tf 72 720 Td (LZW Decoded Text) Tj ET\n";
        byte[] lzw = EncodeLzwMsb(Ascii(plain));

        var objects = new Dictionary<int, byte[]>
        {
            [1] = Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"),
            [4] = Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            [5] = MakeStreamObject("<< /Filter /LZWDecode /Length " + lzw.Length + " >>", lzw)
        };

        return new RealWorldPdfSample(
            "lzw_stream",
            AssembleClassicPdf("1.7", objects, rootId: 1),
            ExpectedMinPages: 1,
            ExpectedTextHint: "LZW Decoded Text");
    }

    public static RealWorldPdfSample CreateLinearizedLooking()
    {
        // Classic linearized PDF structure:
        // Header -> Linearization dict (obj 6) -> First-page XRef -> Body objects -> Main XRef with /Prev
        using var ms = new MemoryStream();
        WriteAscii(ms, "%PDF-1.7\n");
        ms.Write(BinaryHeaderComment);

        long off6 = ms.Position;
        WriteAscii(ms, "6 0 obj\n<< /Linearized 1 /L 1024 /H [200 64] /O 3 /E 600 /N 1 /T 500 >>\nendobj\n");

        long firstXref = ms.Position;
        WriteAscii(ms, "xref\n6 1\n");
        WriteAscii(ms, $"{off6:D10} 00000 n \n");
        WriteAscii(ms, "trailer\n<< /Size 7 /Root 1 0 R >>\nstartxref\n0\n%%EOF\n");

        string content = "BT /F1 12 Tf 72 720 Td (Linearized Fast Web View) Tj ET\n";
        var bodyOffsets = new Dictionary<int, long>();
        void WriteObj(int id, byte[] data)
        {
            bodyOffsets[id] = ms.Position;
            WriteAscii(ms, $"{id} 0 obj\n");
            ms.Write(data);
            WriteAscii(ms, "\nendobj\n");
        }

        WriteObj(1, Ascii("<< /Type /Catalog /Pages 2 0 R >>"));
        WriteObj(2, Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"));
        WriteObj(3, Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"));
        WriteObj(4, Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
        WriteObj(5, MakeStreamObject("<< /Length " + content.Length + " >>", Ascii(content)));

        long mainXref = ms.Position;
        WriteAscii(ms, "xref\n0 6\n0000000000 65535 f \n");
        for (int i = 1; i <= 5; i++)
            WriteAscii(ms, $"{bodyOffsets[i]:D10} 00000 n \n");
        WriteAscii(ms, $"trailer\n<< /Size 7 /Root 1 0 R /Prev {firstXref} >>\nstartxref\n{mainXref}\n%%EOF\n");

        return new RealWorldPdfSample(
            "linearized_looking",
            ms.ToArray(),
            ExpectedMinPages: 1,
            ExpectedTextHint: "Linearized Fast Web View");
    }

    public static RealWorldPdfSample CreateDamagedWrongXRefOffsets()
    {
        byte[] valid = CreateSimpleValidBytes("Wrong XRef Offsets Sample");
        string text = Encoding.Latin1.GetString(valid);
        // Corrupt every 10-digit in-use xref offset by shifting digits
        int xrefIdx = text.LastIndexOf("xref\n", StringComparison.Ordinal);
        string head = text[..xrefIdx];
        string tail = text[xrefIdx..].Replace(" 00000 n ", " 00000 n ").Replace("0000000", "0000999");
        return new RealWorldPdfSample(
            "damaged_wrong_xref_offsets",
            Encoding.Latin1.GetBytes(head + tail),
            IsDamaged: true,
            ExpectedMinPages: 0);
    }

    public static RealWorldPdfSample CreateDamagedMissingStartXRef()
    {
        byte[] valid = CreateSimpleValidBytes("Missing StartXRef Sample");
        string text = Encoding.Latin1.GetString(valid);
        int idx = text.LastIndexOf("startxref", StringComparison.Ordinal);
        return new RealWorldPdfSample(
            "damaged_missing_startxref",
            Encoding.Latin1.GetBytes(text[..idx]),
            IsDamaged: true,
            ExpectedMinPages: 0);
    }

    public static RealWorldPdfSample CreateDamagedTruncatedFile()
    {
        byte[] valid = CreateSimpleValidBytes("Truncated File Sample");
        int cut = Math.Max(32, valid.Length * 55 / 100);
        return new RealWorldPdfSample(
            "damaged_truncated_file",
            valid[..cut],
            IsDamaged: true,
            ExpectedMinPages: 0);
    }

    public static RealWorldPdfSample CreateDamagedGarbagePrefix()
    {
        byte[] valid = CreateSimpleValidBytes("Garbage Prefix Sample");
        byte[] prefix = Ascii("GARBAGE-PREAMBLE-0123456789\0\x01\x02\xFE\xFF" + new string('X', 96) + "\n");
        byte[] combined = new byte[prefix.Length + valid.Length];
        Buffer.BlockCopy(prefix, 0, combined, 0, prefix.Length);
        Buffer.BlockCopy(valid, 0, combined, prefix.Length, valid.Length);
        return new RealWorldPdfSample(
            "damaged_garbage_prefix",
            combined,
            IsDamaged: true,
            ExpectedMinPages: 0);
    }

    public static RealWorldPdfSample CreateDamagedWrongStreamLength()
    {
        string content = "BT /F1 12 Tf 72 720 Td (Wrong Length Stream) Tj ET\n";
        var objects = new Dictionary<int, byte[]>
        {
            [1] = Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents [5 0 R 6 0 R] >>"),
            [4] = Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            [5] = MakeStreamObject("<< /Length 999999 >>", Ascii(content)),
            [6] = MakeStreamObject("<< /Length 3 >>", Ascii(content))
        };

        return new RealWorldPdfSample(
            "damaged_wrong_stream_length",
            AssembleClassicPdf("1.7", objects, rootId: 1),
            IsDamaged: true,
            ExpectedMinPages: 0);
    }

    // ---------- Helpers ----------

    private static RealWorldPdfSample CreateEncryptedSample(string name, bool useAes128, string userPassword)
    {
        byte[] docId = SHA256.HashData(Ascii($"{name}|PdfXCorpus"))[..16];
        const int permissions = -4;

        byte[] ownerPad = PadPassword(userPassword);
        byte[] ownerHash = MD5.HashData(ownerPad);
        for (int i = 0; i < 50; i++) ownerHash = MD5.HashData(ownerHash);
        byte[] oValue = Rc4(ownerHash, PadPassword(userPassword));
        for (int i = 1; i <= 19; i++) oValue = Rc4(XorBytes(ownerHash, (byte)i), oValue);

        byte[] fileKey = DeriveLegacyKey(userPassword, oValue, permissions, docId, 16, revision: useAes128 ? 4 : 3);

        byte[] uInput = new byte[StandardPadding.Length + docId.Length];
        StandardPadding.CopyTo(uInput, 0);
        docId.CopyTo(uInput, StandardPadding.Length);
        byte[] uEnc = Rc4(fileKey, MD5.HashData(uInput));
        for (int i = 1; i <= 19; i++) uEnc = Rc4(XorBytes(fileKey, (byte)i), uEnc);
        byte[] uValue = new byte[32];
        uEnc.CopyTo(uValue, 0);

        byte[] plainContent = Ascii($"BT /F1 12 Tf 72 720 Td (Encrypted {(useAes128 ? "AES-128" : "RC4-128")} Content) Tj ET\n");
        byte[] encContent = EncryptObjectBytes(plainContent, fileKey, objNum: 5, gen: 0, useAes128);
        byte[] encTitle = EncryptObjectBytes(Ascii($"Encrypted {(useAes128 ? "AES" : "RC4")} Title"), fileKey, objNum: 6, gen: 0, useAes128);

        string cfPart = useAes128
            ? " /CF << /StdCF << /CFM /AESV2 /AuthEvent /DocOpen /Length 16 >> >> /StmF /StdCF /StrF /StdCF"
            : "";

        var objects = new Dictionary<int, byte[]>
        {
            [1] = Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"),
            [4] = Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            [5] = MakeStreamObject("<< /Length " + encContent.Length + " >>", encContent),
            [6] = Ascii($"<< /Title <{Convert.ToHexString(encTitle)}> >>"),
            [7] = Ascii($"<< /Filter /Standard /V {(useAes128 ? 4 : 2)} /R {(useAes128 ? 4 : 3)} /Length 128 /P {permissions} /O <{Convert.ToHexString(oValue)}> /U <{Convert.ToHexString(uValue)}>{cfPart} >>")
        };

        string idHex = Convert.ToHexString(docId);
        byte[] bytes = AssembleClassicPdf("1.7", objects, rootId: 1, infoId: 6, extraTrailer: $" /Encrypt 7 0 R /ID [<{idHex}> <{idHex}>]");

        return new RealWorldPdfSample(
            name,
            bytes,
            IsEncrypted: true,
            ExpectedMinPages: 1,
            ExpectedTextHint: useAes128 ? "Encrypted AES-128 Content" : "Encrypted RC4-128 Content");
    }

    private static byte[] CreateSimpleValidBytes(string text)
    {
        string content = $"BT /F1 12 Tf 72 720 Td ({text}) Tj ET\n";
        var objects = new Dictionary<int, byte[]>
        {
            [1] = Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Ascii("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            [3] = Ascii("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"),
            [4] = Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            [5] = MakeStreamObject("<< /Length " + content.Length + " >>", Ascii(content))
        };
        return AssembleClassicPdf("1.7", objects, rootId: 1);
    }

    private static byte[] AssembleClassicPdf(
        string version,
        Dictionary<int, byte[]> objects,
        int rootId,
        int? infoId = null,
        string extraTrailer = "")
    {
        using var ms = new MemoryStream();
        WriteClassicPdfInto(ms, version, objects, rootId, infoId, extraTrailer);
        return ms.ToArray();
    }

    private static long WriteClassicPdfInto(
        MemoryStream ms,
        string version,
        Dictionary<int, byte[]> objects,
        int rootId,
        int? infoId = null,
        string extraTrailer = "")
    {
        WriteAscii(ms, $"%PDF-{version}\n");
        ms.Write(BinaryHeaderComment);

        int maxId = objects.Keys.Max();
        var offsets = new Dictionary<int, long>();
        foreach (int id in objects.Keys.OrderBy(k => k))
        {
            offsets[id] = ms.Position;
            WriteAscii(ms, $"{id} 0 obj\n");
            ms.Write(objects[id]);
            WriteAscii(ms, "\nendobj\n");
        }

        long xrefOffset = ms.Position;
        WriteAscii(ms, $"xref\n0 {maxId + 1}\n0000000000 65535 f \n");
        for (int id = 1; id <= maxId; id++)
        {
            if (offsets.TryGetValue(id, out long off))
                WriteAscii(ms, $"{off:D10} 00000 n \n");
            else
                WriteAscii(ms, "0000000000 65535 f \n");
        }

        string infoPart = infoId.HasValue ? $" /Info {infoId.Value} 0 R" : "";
        WriteAscii(ms, $"trailer\n<< /Size {maxId + 1} /Root {rootId} 0 R{infoPart}{extraTrailer} >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return xrefOffset;
    }

    private static byte[] MakeStreamObject(string dict, byte[] raw)
    {
        using var ms = new MemoryStream();
        WriteAscii(ms, dict);
        WriteAscii(ms, "\nstream\n");
        ms.Write(raw);
        WriteAscii(ms, "\nendstream");
        return ms.ToArray();
    }

    private static void WriteXRefStreamEntry(MemoryStream ms, byte type, int field2, byte field3)
    {
        ms.WriteByte(type);
        ms.WriteByte((byte)((field2 >> 8) & 0xFF));
        ms.WriteByte((byte)(field2 & 0xFF));
        ms.WriteByte(field3);
    }

    private static byte[] FlateCompress(byte[] plain)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(plain, 0, plain.Length);
        return ms.ToArray();
    }

    private static byte[] EncodeAscii85(byte[] data)
    {
        var sb = new StringBuilder(data.Length * 5 / 4 + 4);
        Span<char> chars = stackalloc char[5];
        int i = 0;
        while (i < data.Length)
        {
            int remaining = data.Length - i;
            if (remaining >= 4)
            {
                uint val = ((uint)data[i] << 24) | ((uint)data[i + 1] << 16) | ((uint)data[i + 2] << 8) | data[i + 3];
                if (val == 0)
                {
                    sb.Append('z');
                }
                else
                {
                    for (int k = 4; k >= 0; k--)
                    {
                        chars[k] = (char)('!' + (val % 85));
                        val /= 85;
                    }
                    sb.Append(chars);
                }
                i += 4;
            }
            else
            {
                uint val = 0;
                for (int k = 0; k < 4; k++)
                    val = (val << 8) | (k < remaining ? data[i + k] : 0u);
                for (int k = 4; k >= 0; k--)
                {
                    chars[k] = (char)('!' + (val % 85));
                    val /= 85;
                }
                sb.Append(chars[..(remaining + 1)]);
                i += remaining;
            }
        }
        sb.Append("~>");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    /// <summary>
    /// Minimal valid PDF LZW (MSB-first, EarlyChange=1) encoder emitting clear code 256,
    /// 9-bit literal codes (sufficient for short streams &lt; 250 bytes), and EOD code 257.
    /// </summary>
    private static byte[] EncodeLzwMsb(byte[] data)
    {
        using var ms = new MemoryStream();
        uint bitBuf = 0;
        int bitCount = 0;

        void WriteBits(int code, int width)
        {
            bitBuf = (bitBuf << width) | (uint)code;
            bitCount += width;
            while (bitCount >= 8)
            {
                bitCount -= 8;
                ms.WriteByte((byte)((bitBuf >> bitCount) & 0xFF));
            }
        }

        int codeWidth = 9;
        int nextCode = 258;
        WriteBits(256, codeWidth); // Clear table
        foreach (byte b in data)
        {
            WriteBits(b, codeWidth);
            nextCode++;
            if (nextCode == 511)
            {
                WriteBits(256, codeWidth);
                nextCode = 258;
            }
        }
        WriteBits(257, codeWidth); // EOD
        if (bitCount > 0)
            ms.WriteByte((byte)((bitBuf << (8 - bitCount)) & 0xFF));
        return ms.ToArray();
    }

    private static byte[] EncryptObjectBytes(byte[] plain, byte[] fileKey, int objNum, int gen, bool useAes)
    {
        var keyBuf = new List<byte>(fileKey.Length + 9);
        keyBuf.AddRange(fileKey);
        keyBuf.Add((byte)(objNum & 0xFF));
        keyBuf.Add((byte)((objNum >> 8) & 0xFF));
        keyBuf.Add((byte)((objNum >> 16) & 0xFF));
        keyBuf.Add((byte)(gen & 0xFF));
        keyBuf.Add((byte)((gen >> 8) & 0xFF));
        if (useAes) keyBuf.AddRange("sAlT"u8.ToArray());
        byte[] objKey = MD5.HashData(keyBuf.ToArray())[..Math.Min(16, fileKey.Length + 5)];

        if (!useAes) return Rc4(objKey, plain);

        byte[] iv = SHA256.HashData(objKey)[..16];
        using var aes = Aes.Create();
        aes.Key = objKey;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var enc = aes.CreateEncryptor();
        byte[] cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
        byte[] result = new byte[iv.Length + cipher.Length];
        Buffer.BlockCopy(iv, 0, result, 0, iv.Length);
        Buffer.BlockCopy(cipher, 0, result, iv.Length, cipher.Length);
        return result;
    }

    private static byte[] DeriveLegacyKey(string password, byte[] oValue, int p, byte[] docId, int keyLenBytes, int revision)
    {
        using var ms = new MemoryStream();
        ms.Write(PadPassword(password));
        ms.Write(oValue);
        Span<byte> pBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(pBytes, p);
        ms.Write(pBytes);
        ms.Write(docId);
        byte[] hash = MD5.HashData(ms.ToArray());
        if (revision >= 3)
        {
            for (int i = 0; i < 50; i++)
                hash = MD5.HashData(hash.AsSpan(0, keyLenBytes));
        }
        return hash[..keyLenBytes];
    }

    private static byte[] PadPassword(string password)
    {
        byte[] raw = Encoding.Latin1.GetBytes(password);
        byte[] result = new byte[32];
        int copyLen = Math.Min(32, raw.Length);
        Buffer.BlockCopy(raw, 0, result, 0, copyLen);
        if (copyLen < 32)
            Buffer.BlockCopy(StandardPadding, 0, result, copyLen, 32 - copyLen);
        return result;
    }

    private static byte[] Rc4(byte[] key, byte[] input)
    {
        var s = new byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 255;
            (s[i], s[j]) = (s[j], s[i]);
        }
        var output = new byte[input.Length];
        int a = 0, b = 0;
        for (int k = 0; k < input.Length; k++)
        {
            a = (a + 1) & 255;
            b = (b + s[a]) & 255;
            (s[a], s[b]) = (s[b], s[a]);
            output[k] = (byte)(input[k] ^ s[(s[a] + s[b]) & 255]);
        }
        return output;
    }

    private static byte[] XorBytes(byte[] src, byte mask)
    {
        var dst = new byte[src.Length];
        for (int i = 0; i < src.Length; i++) dst[i] = (byte)(src[i] ^ mask);
        return dst;
    }

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
    private static void WriteAscii(Stream s, string text) => s.Write(Encoding.ASCII.GetBytes(text));
}
