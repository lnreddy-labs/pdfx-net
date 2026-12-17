using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Syntax;

namespace PdfX.Core.Text;

/// <summary>
/// A single decoded glyph from a PDF text-showing operand, including its raw character code,
/// byte length in the content stream, decoded Unicode text, and advance width in 1/1000 em units.
/// </summary>
public readonly record struct DecodedGlyph(uint Code, int ByteLength, string Unicode, double WidthThousandths);

/// <summary>
/// Resolved PDF font metadata, Unicode decoding tables (ToUnicode CMap, WinAnsi/MacRoman/Standard,
/// /Differences), and glyph width metrics (/Widths, Standard-14, /W, /DW) for both Simple and Type0/CID fonts.
/// </summary>
public sealed class PdfFontInfo
{
    private readonly record struct WidthRange(uint First, uint Last, double Width);

    public string ResourceName { get; }
    public string BaseFont { get; }
    public string Subtype { get; }
    public bool IsComposite { get; }
    public bool IsVertical { get; }
    public string EncodingName { get; }
    public ToUnicodeCMap? ToUnicode { get; }
    public double DefaultWidth { get; }
    public double Ascent { get; }
    public double Descent { get; }

    // Simple-font decoding
    private readonly char[]? _baseEncodingTable;
    private readonly string[]? _differencesTable;
    private readonly double[]? _simpleWidths;
    private readonly double _simpleWidthScale = 1.0;

    // Composite (Type0/CIDFont) widths
    private readonly Dictionary<uint, double>? _cidWidths;
    private readonly List<WidthRange>? _cidWidthRanges;
    private readonly int _defaultCodeBytes;

    private PdfFontInfo(
        string resourceName,
        string baseFont,
        string subtype,
        bool isComposite,
        bool isVertical,
        string encodingName,
        ToUnicodeCMap? toUnicode,
        double defaultWidth,
        double ascent,
        double descent,
        char[]? baseEncodingTable,
        string[]? differencesTable,
        double[]? simpleWidths,
        double simpleWidthScale,
        Dictionary<uint, double>? cidWidths,
        List<WidthRange>? cidWidthRanges,
        int defaultCodeBytes)
    {
        ResourceName = resourceName;
        BaseFont = baseFont;
        Subtype = subtype;
        IsComposite = isComposite;
        IsVertical = isVertical;
        EncodingName = encodingName;
        ToUnicode = toUnicode;
        DefaultWidth = defaultWidth;
        Ascent = ascent;
        Descent = descent;
        _baseEncodingTable = baseEncodingTable;
        _differencesTable = differencesTable;
        _simpleWidths = simpleWidths;
        _simpleWidthScale = simpleWidthScale;
        _cidWidths = cidWidths;
        _cidWidthRanges = cidWidthRanges;
        _defaultCodeBytes = defaultCodeBytes;
    }

    public static PdfFontInfo Fallback(string resourceName = "Default") => new(
        resourceName: resourceName,
        baseFont: "Helvetica",
        subtype: "Type1",
        isComposite: false,
        isVertical: false,
        encodingName: "WinAnsiEncoding",
        toUnicode: null,
        defaultWidth: 556,
        ascent: 750,
        descent: -250,
        baseEncodingTable: PdfEncodings.GetBaseEncodingTable("WinAnsiEncoding"),
        differencesTable: null,
        simpleWidths: ToDoubleArray(Standard14Widths.GetWidthsForBaseFont("Helvetica")),
        simpleWidthScale: 1.0,
        cidWidths: null,
        cidWidthRanges: null,
        defaultCodeBytes: 1);

    public static PdfFontInfo Load(PdfDocument doc, string resourceName, PdfDictionary fontDict)
    {
        string subtype = fontDict.GetName("Subtype") ?? "Type1";
        string baseFont = fontDict.GetName("BaseFont") ?? resourceName;
        bool isComposite = string.Equals(subtype, "Type0", StringComparison.Ordinal);

        // Parse /ToUnicode stream if present
        ToUnicodeCMap? toUnicode = null;
        if (doc.Resolve(fontDict["ToUnicode"]) is PdfStream toUniStream)
        {
            byte[] decoded = toUniStream.GetDecodedBytes();
            if (decoded.Length > 0)
                toUnicode = ToUnicodeCMap.Parse(decoded);
        }

        if (isComposite)
            return LoadCompositeFont(doc, resourceName, baseFont, subtype, fontDict, toUnicode);

        return LoadSimpleFont(doc, resourceName, baseFont, subtype, fontDict, toUnicode);
    }

    private static PdfFontInfo LoadCompositeFont(
        PdfDocument doc,
        string resourceName,
        string baseFont,
        string subtype,
        PdfDictionary fontDict,
        ToUnicodeCMap? toUnicode)
    {
        string encodingName = doc.Resolve(fontDict["Encoding"]) switch
        {
            PdfName n => n.Value,
            PdfStream s => s.Dictionary.GetName("CMapName") ?? "CustomCMap",
            _ => "Identity-H"
        };

        bool isVertical = encodingName.EndsWith("-V", StringComparison.Ordinal);
        int defaultCodeBytes = 2; // Identity-H / Identity-V and standard CID CMaps use 2-byte codes

        double defaultWidth = 1000.0;
        double ascent = 800.0;
        double descent = -200.0;
        Dictionary<uint, double>? cidWidths = null;
        List<WidthRange>? cidWidthRanges = null;

        if (doc.Resolve(fontDict["DescendantFonts"]) is PdfArray descendants && descendants.Count > 0)
        {
            if (doc.Resolve(descendants[0]) is PdfDictionary cidFont)
            {
                if (cidFont.GetNumber("DW") is double dw)
                    defaultWidth = dw;

                if (doc.Resolve(cidFont["W"]) is PdfArray wArr && wArr.Count > 0)
                {
                    cidWidths = [];
                    cidWidthRanges = [];
                    ParseCidWidthsArray(doc, wArr, cidWidths, cidWidthRanges);
                }

                if (doc.Resolve(cidFont["FontDescriptor"]) is PdfDictionary desc)
                {
                    if (desc.GetNumber("Ascent") is double a && a > 0) ascent = a;
                    if (desc.GetNumber("Descent") is double d && d < 0) descent = d;
                    if (cidFont.GetNumber("DW") is null && desc.GetNumber("MissingWidth") is double mw && mw > 0)
                        defaultWidth = mw;
                }
            }
        }

        return new PdfFontInfo(
            resourceName,
            baseFont,
            subtype,
            isComposite: true,
            isVertical: isVertical,
            encodingName: encodingName,
            toUnicode: toUnicode,
            defaultWidth: defaultWidth,
            ascent: ascent,
            descent: descent,
            baseEncodingTable: null,
            differencesTable: null,
            simpleWidths: null,
            simpleWidthScale: 1.0,
            cidWidths: cidWidths,
            cidWidthRanges: cidWidthRanges,
            defaultCodeBytes: defaultCodeBytes);
    }

    private static PdfFontInfo LoadSimpleFont(
        PdfDocument doc,
        string resourceName,
        string baseFont,
        string subtype,
        PdfDictionary fontDict,
        ToUnicodeCMap? toUnicode)
    {
        string encodingName = "WinAnsiEncoding";
        string[]? differences = null;

        var encObj = doc.Resolve(fontDict["Encoding"]);
        if (encObj is PdfName encName)
        {
            encodingName = encName.Value;
        }
        else if (encObj is PdfDictionary encDict)
        {
            encodingName = encDict.GetName("BaseEncoding") ?? "WinAnsiEncoding";
            if (doc.Resolve(encDict["Differences"]) is PdfArray diffArr && diffArr.Count > 0)
            {
                differences = new string[256];
                int curCode = 0;
                foreach (var item in diffArr.Items)
                {
                    if (item is PdfInt pi)
                    {
                        curCode = (int)pi.Value;
                    }
                    else if (item is PdfName gn)
                    {
                        if (curCode is >= 0 and <= 255)
                        {
                            string? uni = PdfEncodings.GlyphNameToUnicode(gn.Value);
                            if (uni is not null)
                                differences[curCode] = uni;
                        }
                        curCode++;
                    }
                }
            }
        }

        char[] baseTable = PdfEncodings.GetBaseEncodingTable(encodingName);

        // Metrics from /FontDescriptor
        double ascent = 750.0;
        double descent = -250.0;
        double missingWidth = 0.0;
        bool hasMissingWidth = false;

        if (doc.Resolve(fontDict["FontDescriptor"]) is PdfDictionary descriptor)
        {
            if (descriptor.GetNumber("Ascent") is double a && a > 0) ascent = a;
            if (descriptor.GetNumber("Descent") is double d && d < 0) descent = d;
            if (descriptor.GetNumber("MissingWidth") is double mw)
            {
                missingWidth = mw;
                hasMissingWidth = true;
            }
        }

        // Scale for Type3 /FontMatrix if present
        double widthScale = 1.0;
        if (string.Equals(subtype, "Type3", StringComparison.Ordinal)
            && doc.Resolve(fontDict["FontMatrix"]) is PdfArray fm && fm.Count >= 1)
        {
            double sx = fm.ToDoubleArray()[0];
            if (Math.Abs(sx) > 1e-9)
                widthScale = Math.Abs(sx) * 1000.0;
        }

        // Widths from /FirstChar + /Widths, falling back to Standard-14 table
        double[]? simpleWidths = null;
        int[]? std14 = Standard14Widths.GetWidthsForBaseFont(baseFont);
        double defaultWidth = hasMissingWidth && missingWidth > 0
            ? missingWidth
            : (std14 is not null ? std14[0x20] : 500.0);

        if (doc.Resolve(fontDict["Widths"]) is PdfArray widthsArr && widthsArr.Count > 0)
        {
            int firstChar = (int)(fontDict.GetInt("FirstChar") ?? 0);
            simpleWidths = new double[256];
            Array.Fill(simpleWidths, hasMissingWidth ? missingWidth : defaultWidth);

            for (int i = 0; i < widthsArr.Count; i++)
            {
                int code = firstChar + i;
                if (code is < 0 or > 255) continue;
                var elem = doc.Resolve(widthsArr[i]);
                double w = elem switch
                {
                    PdfInt pi => pi.Value,
                    PdfReal pr => pr.Value,
                    _ => defaultWidth
                };
                simpleWidths[code] = w;
            }
        }
        else if (std14 is not null)
        {
            simpleWidths = ToDoubleArray(std14);
            defaultWidth = std14[0x20];
        }

        return new PdfFontInfo(
            resourceName,
            baseFont,
            subtype,
            isComposite: false,
            isVertical: false,
            encodingName: encodingName,
            toUnicode: toUnicode,
            defaultWidth: defaultWidth,
            ascent: ascent,
            descent: descent,
            baseEncodingTable: baseTable,
            differencesTable: differences,
            simpleWidths: simpleWidths,
            simpleWidthScale: widthScale,
            cidWidths: null,
            cidWidthRanges: null,
            defaultCodeBytes: 1);
    }

    public double GetGlyphWidth(uint code)
    {
        if (IsComposite)
        {
            if (_cidWidths is not null && _cidWidths.TryGetValue(code, out double w))
                return w;
            if (_cidWidthRanges is not null)
            {
                for (int i = 0; i < _cidWidthRanges.Count; i++)
                {
                    var r = _cidWidthRanges[i];
                    if (code >= r.First && code <= r.Last)
                        return r.Width;
                }
            }
            return DefaultWidth;
        }

        if (_simpleWidths is not null && code <= 255)
            return _simpleWidths[code] * _simpleWidthScale;

        return DefaultWidth * _simpleWidthScale;
    }

    /// <summary>
    /// Decodes a raw PDF content-stream string byte sequence into Unicode text,
    /// optionally appending per-glyph code/width entries to <paramref name="glyphs"/>.
    /// </summary>
    public string DecodeString(ReadOnlySpan<byte> rawBytes, List<DecodedGlyph>? glyphs = null)
    {
        if (rawBytes.Length == 0) return "";

        var sb = new StringBuilder(rawBytes.Length);
        int offset = 0;

        if (IsComposite)
        {
            while (offset < rawBytes.Length)
            {
                uint code;
                int byteLen;
                if (ToUnicode is not null)
                {
                    (code, byteLen) = ToUnicode.ReadNextCode(rawBytes, offset, _defaultCodeBytes);
                }
                else
                {
                    byteLen = Math.Min(_defaultCodeBytes, rawBytes.Length - offset);
                    code = 0;
                    for (int i = 0; i < byteLen; i++)
                        code = (code << 8) | rawBytes[offset + i];
                }

                if (byteLen <= 0) break;
                offset += byteLen;

                string unicode;
                if (ToUnicode is not null && ToUnicode.TryMapCode(code, byteLen, out var mapped))
                {
                    unicode = mapped;
                }
                else if (code > 0 && code <= 0x10FFFF && !(code >= 0xD800 && code <= 0xDFFF))
                {
                    unicode = char.ConvertFromUtf32((int)code);
                }
                else
                {
                    unicode = "";
                }

                double width = GetGlyphWidth(code);
                sb.Append(unicode);
                glyphs?.Add(new DecodedGlyph(code, byteLen, unicode, width));
            }
        }
        else
        {
            while (offset < rawBytes.Length)
            {
                byte b = rawBytes[offset++];
                uint code = b;
                string unicode;

                if (ToUnicode is not null && ToUnicode.TryMapCode(code, 1, out var mapped))
                {
                    unicode = mapped;
                }
                else
                {
                    unicode = PdfEncodings.DecodeByte(b, _differencesTable, _baseEncodingTable!);
                }

                double width = GetGlyphWidth(code);
                sb.Append(unicode);
                glyphs?.Add(new DecodedGlyph(code, 1, unicode, width));
            }
        }

        return sb.ToString();
    }

    private static void ParseCidWidthsArray(
        PdfDocument doc,
        PdfArray wArr,
        Dictionary<uint, double> singleWidths,
        List<WidthRange> rangeWidths)
    {
        int i = 0;
        while (i < wArr.Count)
        {
            var firstObj = doc.Resolve(wArr[i]);
            if (firstObj is not PdfInt firstInt || i + 1 >= wArr.Count)
            {
                i++;
                continue;
            }

            uint c1 = (uint)Math.Max(0, firstInt.Value);
            var secondObj = doc.Resolve(wArr[i + 1]);

            if (secondObj is PdfArray widths)
            {
                // Format 1: c [w1 w2 ... wn]
                for (int k = 0; k < widths.Count; k++)
                {
                    var wObj = doc.Resolve(widths[k]);
                    double w = wObj switch
                    {
                        PdfInt pi => pi.Value,
                        PdfReal pr => pr.Value,
                        _ => 0.0
                    };
                    singleWidths[c1 + (uint)k] = w;
                }
                i += 2;
            }
            else if (secondObj is PdfInt lastInt && i + 2 < wArr.Count)
            {
                // Format 2: c_first c_last w
                uint c2 = (uint)Math.Max(0, lastInt.Value);
                var wObj = doc.Resolve(wArr[i + 2]);
                double w = wObj switch
                {
                    PdfInt pi => pi.Value,
                    PdfReal pr => pr.Value,
                    _ => 0.0
                };
                if (c2 >= c1)
                    rangeWidths.Add(new WidthRange(c1, c2, w));
                i += 3;
            }
            else
            {
                i++;
            }
        }
    }

    private static double[]? ToDoubleArray(int[]? values)
    {
        if (values is null) return null;
        var result = new double[values.Length];
        for (int i = 0; i < values.Length; i++)
            result[i] = values[i];
        return result;
    }
}
