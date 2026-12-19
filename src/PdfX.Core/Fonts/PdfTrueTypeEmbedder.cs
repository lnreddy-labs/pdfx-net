using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Syntax;

namespace PdfX.Core.Fonts;

/// <summary>
/// Represents an embedded ISO 32000-2 Type 0 (<c>/Subtype /Type0</c>, <c>/Encoding /Identity-H</c>)
/// composite TrueType (<c>/CIDFontType2</c>) font registered inside a <see cref="PdfDocument"/>.
/// </summary>
public sealed class EmbeddedTrueTypeFont
{
    public required PdfIndirectRef FontRef { get; init; }
    public string ResourceName { get; init; } = "F10";
    public string BaseFontName { get; init; } = "";
    public bool IsSubset { get; init; }
    public int OriginalBytesLength { get; init; }
    public int EmbeddedBytesLength { get; init; }
    public TrueTypeFontMetrics Metrics { get; init; } = new();
    public IReadOnlyDictionary<int, ushort> CodePointToGlyphId { get; init; } = new Dictionary<int, ushort>();
    public IReadOnlySet<ushort> EmbeddedGlyphIds { get; init; } = new HashSet<ushort>();

    /// <summary>
    /// Encodes Unicode text (including UTF-16 surrogate pairs via <see cref="Rune"/>) into a 2-byte
    /// big-endian GID PDF hex string (<c>&lt;XXXX...&gt;</c>) ready for <c>Tj</c> or <c>TJ</c> operators.
    /// </summary>
    public string EncodeHexString(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "<>";

        var sb = new StringBuilder(text.Length * 4 + 2);
        sb.Append('<');
        foreach (Rune rune in text.EnumerateRunes())
        {
            ushort gid = ResolveGlyphId(rune.Value);
            sb.Append(gid.ToString("X4", CultureInfo.InvariantCulture));
        }
        sb.Append('>');
        return sb.ToString();
    }

    /// <summary>
    /// Encodes Unicode text into raw 2-byte big-endian GID bytes for Identity-H composite font strings.
    /// </summary>
    public byte[] EncodeBytes(string text)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<byte>();

        var gids = new List<ushort>(text.Length);
        foreach (Rune rune in text.EnumerateRunes())
            gids.Add(ResolveGlyphId(rune.Value));

        byte[] bytes = new byte[gids.Count * 2];
        for (int i = 0; i < gids.Count; i++)
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2, 2), gids[i]);
        return bytes;
    }

    /// <summary>
    /// Accurately measures the horizontal advance width of <paramref name="text"/> in PDF points
    /// at <paramref name="fontSize"/> using the embedded TrueType glyph advance widths.
    /// </summary>
    public double MeasureText(string text, double fontSize)
    {
        if (string.IsNullOrEmpty(text))
            return 0.0;

        int upem = Metrics.UnitsPerEm == 0 ? 1000 : Metrics.UnitsPerEm;
        int[] rawWidths = Metrics.GlyphAdvanceWidths;
        double totalFontUnits = 0.0;

        foreach (Rune rune in text.EnumerateRunes())
        {
            ushort gid = ResolveGlyphId(rune.Value);
            int adv;
            if (gid < rawWidths.Length)
                adv = rawWidths[gid];
            else if (rawWidths.Length > 0)
                adv = rawWidths[0];
            else
                adv = TrueTypeFontMetrics.EstimateHelveticaWidth(rune.IsBmp ? (char)rune.Value : '?');

            totalFontUnits += adv;
        }

        return (totalFontUnits / upem) * fontSize;
    }

    private ushort ResolveGlyphId(int codePoint)
    {
        if (CodePointToGlyphId.TryGetValue(codePoint, out ushort gid))
            return gid;
        if (Metrics.CodePointToGlyphId.TryGetValue(codePoint, out ushort fullGid) &&
            (EmbeddedGlyphIds.Count == 0 || EmbeddedGlyphIds.Contains(fullGid)))
            return fullGid;
        return 0;
    }
}

/// <summary>
/// Embeds TrueType (<c>.ttf</c>) fonts into a <see cref="PdfDocument"/> as ISO 32000-2 compliant
/// Type 0 (<c>/Subtype /Type0</c>) composite fonts with descendant <c>/CIDFontType2</c>,
/// <c>/CIDToGIDMap /Identity</c>, compressed <c>/FontFile2</c> with <c>/Length1</c>,
/// compact 1000-unit <c>/W</c> width arrays, and UTF-16BE <c>/ToUnicode</c> CMaps.
/// </summary>
public static class PdfTrueTypeEmbedder
{
    private const int MaxBfCharChunkSize = 100;

    /// <summary>
    /// Embeds a TrueType font (optionally subsetted to the Unicode characters in <paramref name="textUsed"/>)
    /// into <paramref name="doc"/> and returns an <see cref="EmbeddedTrueTypeFont"/> handle.
    /// </summary>
    public static EmbeddedTrueTypeFont EmbedType0Font(
        PdfDocument doc,
        ReadOnlySpan<byte> ttfBytes,
        string textUsed,
        bool subset = true,
        string resourceName = "F10",
        string? fallbackName = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (ttfBytes.Length < 12)
            throw new InvalidDataException("TrueType font data is invalid or truncated.");

        string effectiveResourceName = string.IsNullOrWhiteSpace(resourceName)
            ? "F10"
            : resourceName.TrimStart('/');
        string effectiveFallbackName = TrueTypeSubsetter.SanitizePostScriptName(fallbackName, "EmbeddedTTF");

        var usedCodePoints = CollectCodePoints(textUsed);

        byte[] embeddedFontBytes;
        string baseFontName;
        TrueTypeFontMetrics metrics;
        IReadOnlyDictionary<int, ushort> cpToGid;
        Dictionary<ushort, int> gidToCp;
        HashSet<ushort> embeddedGids;

        if (subset)
        {
            var subsetResult = TrueTypeSubsetter.Subset(ttfBytes, usedCodePoints, effectiveFallbackName);
            embeddedFontBytes = subsetResult.SubsetBytes;
            baseFontName = subsetResult.SubsetFontName;
            metrics = subsetResult.Metrics;
            cpToGid = subsetResult.CodePointToGlyphId;
            gidToCp = new Dictionary<ushort, int>(subsetResult.GlyphIdToCodePoint);
            embeddedGids = new HashSet<ushort>(subsetResult.RetainedGlyphIds);
        }
        else
        {
            metrics = TrueTypeSubsetter.ParseMetrics(ttfBytes, effectiveFallbackName);
            embeddedFontBytes = ttfBytes.ToArray();
            baseFontName = TrueTypeSubsetter.SanitizePostScriptName(metrics.PostScriptName, effectiveFallbackName);
            cpToGid = new Dictionary<int, ushort>(metrics.CodePointToGlyphId);
            gidToCp = new Dictionary<ushort, int>(metrics.GlyphToCodePoint);

            // Ensure characters explicitly used in textUsed take precedence for GID->Unicode mapping
            foreach (int cp in usedCodePoints)
            {
                if (metrics.CodePointToGlyphId.TryGetValue(cp, out ushort gid))
                    gidToCp[gid] = cp;
            }

            embeddedGids = new HashSet<ushort>();
            int glyphCount = Math.Min(metrics.GlyphCount, ushort.MaxValue + 1);
            for (int g = 0; g < glyphCount; g++)
                embeddedGids.Add((ushort)g);
        }

        // 1. /FontFile2 stream with /Length1 = uncompressed TTF byte count (required for PDF/A-2b)
        var fontFileDict = new PdfDictionary();
        fontFileDict.SetInt("Length1", embeddedFontBytes.Length);
        var fontFileStream = new PdfStream(fontFileDict, Array.Empty<byte>());
        fontFileStream.SetUncompressedBytes(embeddedFontBytes, compress: true);
        var fontFileRef = doc.AddObject(fontFileStream);

        // 2. /FontDescriptor dictionary
        int[] bbox = metrics.FontBBox.Length == 4
            ? metrics.FontBBox
            : [0, metrics.PdfDescent, 1000, metrics.PdfAscent];

        var descriptor = new PdfDictionary();
        descriptor.SetName("Type", "FontDescriptor");
        descriptor.SetName("FontName", baseFontName);
        descriptor.SetInt("Flags", metrics.Flags);
        descriptor["FontBBox"] = new PdfArray(
            new PdfInt(bbox[0]),
            new PdfInt(bbox[1]),
            new PdfInt(bbox[2]),
            new PdfInt(bbox[3]));
        descriptor.SetReal("ItalicAngle", Math.Round(metrics.ItalicAngle, 2));
        descriptor.SetInt("Ascent", metrics.PdfAscent);
        descriptor.SetInt("Descent", metrics.PdfDescent);
        descriptor.SetInt("CapHeight", metrics.PdfCapHeight);
        descriptor.SetInt("StemV", metrics.StemV);
        descriptor["FontFile2"] = fontFileRef;
        var descriptorRef = doc.AddObject(descriptor);

        // 3. Descendant /CIDFontType2 dictionary with /CIDSystemInfo, /DW, compact /W, /CIDToGIDMap /Identity
        int defaultWidth = metrics.NormalizedGlyphWidths.Length > 0
            ? metrics.NormalizedGlyphWidths[0]
            : 1000;

        var wArray = BuildCidWidthsArray(metrics, embeddedGids, defaultWidth, includeDefaultWidthEntries: subset);

        var cidSystemInfo = new PdfDictionary();
        cidSystemInfo.SetString("Registry", "Adobe");
        cidSystemInfo.SetString("Ordering", "Identity");
        cidSystemInfo.SetInt("Supplement", 0);

        var cidFont = new PdfDictionary();
        cidFont.SetName("Type", "Font");
        cidFont.SetName("Subtype", "CIDFontType2");
        cidFont.SetName("BaseFont", baseFontName);
        cidFont["CIDSystemInfo"] = cidSystemInfo;
        cidFont["FontDescriptor"] = descriptorRef;
        cidFont.SetInt("DW", defaultWidth);
        if (wArray.Count > 0)
            cidFont["W"] = wArray;
        cidFont.SetName("CIDToGIDMap", "Identity");
        var cidFontRef = doc.AddObject(cidFont);

        // 4. /ToUnicode CMap compressed stream
        string cmapText = BuildToUnicodeCMap(gidToCp);
        byte[] cmapBytes = Encoding.ASCII.GetBytes(cmapText);
        var toUnicodeStream = new PdfStream(new PdfDictionary(), Array.Empty<byte>());
        toUnicodeStream.SetUncompressedBytes(cmapBytes, compress: true);
        var toUnicodeRef = doc.AddObject(toUnicodeStream);

        // 5. Parent /Type0 composite font dictionary
        var type0Font = new PdfDictionary();
        type0Font.SetName("Type", "Font");
        type0Font.SetName("Subtype", "Type0");
        type0Font.SetName("BaseFont", baseFontName);
        type0Font.SetName("Encoding", "Identity-H");
        type0Font["DescendantFonts"] = new PdfArray(cidFontRef);
        type0Font["ToUnicode"] = toUnicodeRef;
        var type0Ref = doc.AddObject(type0Font);

        return new EmbeddedTrueTypeFont
        {
            FontRef = type0Ref,
            ResourceName = effectiveResourceName,
            BaseFontName = baseFontName,
            IsSubset = subset,
            OriginalBytesLength = ttfBytes.Length,
            EmbeddedBytesLength = embeddedFontBytes.Length,
            Metrics = metrics,
            CodePointToGlyphId = cpToGid,
            EmbeddedGlyphIds = embeddedGids
        };
    }

    /// <summary>
    /// Attaches an <see cref="EmbeddedTrueTypeFont"/> to the specified page's <c>/Resources /Font</c> dictionary
    /// under <see cref="EmbeddedTrueTypeFont.ResourceName"/>.
    /// </summary>
    public static void AttachToPage(PdfDocument doc, int pageIndex, EmbeddedTrueTypeFont font)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(font);

        var pageRefs = doc.GetPageRefs();
        if (pageIndex < 0 || pageIndex >= pageRefs.Count)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        var pageRef = pageRefs[pageIndex];
        var pageDict = doc.Resolve(pageRef) as PdfDictionary
            ?? throw new InvalidOperationException($"Page {pageIndex} dictionary could not be resolved.");

        var resources = doc.Resolve(pageDict["Resources"]) as PdfDictionary;
        if (resources is null)
        {
            resources = new PdfDictionary();
            pageDict["Resources"] = resources;
        }
        else if (pageDict["Resources"] is PdfIndirectRef resRef)
        {
            doc.MarkDirty(resRef);
        }

        var fonts = doc.Resolve(resources["Font"]) as PdfDictionary;
        if (fonts is null)
        {
            fonts = new PdfDictionary();
            resources["Font"] = fonts;
        }
        else if (resources["Font"] is PdfIndirectRef fontsRef)
        {
            doc.MarkDirty(fontsRef);
        }

        fonts[font.ResourceName] = font.FontRef;
        doc.MarkDirty(pageRef);
    }

    /// <summary>
    /// Generates an ISO 32000-2 §9.10.3 compliant <c>/ToUnicode</c> CMap with 2-byte codespace
    /// (<c>&lt;0000&gt; &lt;FFFF&gt;</c>) and chunked <c>beginbfchar</c> blocks (&lt;= 100 entries each)
    /// encoding BMP and astral Unicode scalar values in UTF-16BE (including surrogate pairs).
    /// </summary>
    public static string BuildToUnicodeCMap(IReadOnlyDictionary<ushort, int> glyphToCodePoint)
    {
        var entries = new List<(ushort Gid, int CodePoint)>(glyphToCodePoint.Count);
        foreach (var kv in glyphToCodePoint)
        {
            if (kv.Value is >= 0 and <= 0x10FFFF && !(kv.Value is >= 0xD800 and <= 0xDFFF))
                entries.Add((kv.Key, kv.Value));
        }
        entries.Sort((a, b) => a.Gid.CompareTo(b.Gid));

        var sb = new StringBuilder(512 + entries.Count * 20);
        sb.Append("/CIDInit /ProcSet findresource begin\n");
        sb.Append("12 dict begin\n");
        sb.Append("begincmap\n");
        sb.Append("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n");
        sb.Append("/CMapName /Adobe-Identity-UCS def\n");
        sb.Append("/CMapType 2 def\n");
        sb.Append("1 begincodespacerange\n");
        sb.Append("<0000> <FFFF>\n");
        sb.Append("endcodespacerange\n");

        for (int offset = 0; offset < entries.Count; offset += MaxBfCharChunkSize)
        {
            int count = Math.Min(MaxBfCharChunkSize, entries.Count - offset);
            sb.Append(count.ToString(CultureInfo.InvariantCulture));
            sb.Append(" beginbfchar\n");

            for (int i = 0; i < count; i++)
            {
                var (gid, cp) = entries[offset + i];
                sb.Append('<');
                sb.Append(gid.ToString("X4", CultureInfo.InvariantCulture));
                sb.Append("> <");
                AppendUtf16BeHex(sb, cp);
                sb.Append(">\n");
            }

            sb.Append("endbfchar\n");
        }

        sb.Append("endcmap\n");
        sb.Append("CMapName currentdict /CMap defineresource pop\n");
        sb.Append("end\n");
        sb.Append("end\n");
        return sb.ToString();
    }

    private static List<int> CollectCodePoints(string? text)
    {
        var result = new List<int>();
        if (string.IsNullOrEmpty(text))
            return result;

        var seen = new HashSet<int>();
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (seen.Add(rune.Value))
                result.Add(rune.Value);
        }
        return result;
    }

    private static PdfArray BuildCidWidthsArray(
        TrueTypeFontMetrics metrics,
        HashSet<ushort> glyphIds,
        int defaultWidth,
        bool includeDefaultWidthEntries)
    {
        var wArray = new PdfArray();
        if (glyphIds.Count == 0)
            return wArray;

        var sortedGids = new List<ushort>(glyphIds.Count);
        foreach (ushort gid in glyphIds)
        {
            int w = metrics.GetPdfGlyphWidth(gid);
            if (includeDefaultWidthEntries || w != defaultWidth)
                sortedGids.Add(gid);
        }
        sortedGids.Sort();

        int i = 0;
        while (i < sortedGids.Count)
        {
            ushort startGid = sortedGids[i];
            var runWidths = new PdfArray();
            runWidths.Add(new PdfInt(metrics.GetPdfGlyphWidth(startGid)));

            ushort prevGid = startGid;
            i++;
            while (i < sortedGids.Count && sortedGids[i] == prevGid + 1)
            {
                prevGid = sortedGids[i];
                runWidths.Add(new PdfInt(metrics.GetPdfGlyphWidth(prevGid)));
                i++;
            }

            wArray.Add(new PdfInt(startGid));
            wArray.Add(runWidths);
        }

        return wArray;
    }

    private static void AppendUtf16BeHex(StringBuilder sb, int codePoint)
    {
        if (codePoint <= 0xFFFF)
        {
            sb.Append(codePoint.ToString("X4", CultureInfo.InvariantCulture));
            return;
        }

        int adj = codePoint - 0x10000;
        ushort hi = (ushort)(0xD800 + (adj >> 10));
        ushort lo = (ushort)(0xDC00 + (adj & 0x3FF));
        sb.Append(hi.ToString("X4", CultureInfo.InvariantCulture));
        sb.Append(lo.ToString("X4", CultureInfo.InvariantCulture));
    }
}
