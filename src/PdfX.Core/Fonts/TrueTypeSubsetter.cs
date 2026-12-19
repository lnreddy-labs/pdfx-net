using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace PdfX.Core.Fonts;

/// <summary>
/// Parsed TrueType / OpenType (SFNT) font metrics, glyph advance widths, and Unicode-to-GID mappings.
/// </summary>
public sealed class TrueTypeFontMetrics
{
    public string PostScriptName { get; init; } = "Helvetica";
    public ushort UnitsPerEm { get; init; } = 1000;
    public short Ascender { get; init; } = 750;
    public short Descender { get; init; } = -250;
    public short CapHeight { get; init; } = 700;
    public short XMin { get; init; }
    public short YMin { get; init; } = -250;
    public short XMax { get; init; } = 1000;
    public short YMax { get; init; } = 750;

    /// <summary>
    /// Font bounding box <c>[llx, lly, urx, ury]</c> normalized to 1000-unit PDF glyph space.
    /// </summary>
    public int[] FontBBox { get; init; } = [0, -250, 1000, 750];

    public double ItalicAngle { get; init; }
    public bool IsFixedPitch { get; init; }
    public bool IsSymbolic { get; init; }
    public ushort WeightClass { get; init; } = 400;
    public int StemV { get; init; } = 88;
    public int Flags { get; init; } = 32;
    public int GlyphCount { get; init; }
    public short IndexToLocFormat { get; init; }
    public ushort NumberOfHMetrics { get; init; }

    /// <summary>
    /// Unicode code point to advance width in raw font units (backward-compatible map).
    /// </summary>
    public Dictionary<int, int> CharWidths { get; } = [];

    /// <summary>
    /// Unicode scalar value (BMP and astral) to original TrueType Glyph ID (GID).
    /// </summary>
    public Dictionary<int, ushort> CodePointToGlyphId { get; } = [];

    /// <summary>
    /// Canonical mapping from TrueType Glyph ID (GID) to Unicode scalar value.
    /// </summary>
    public Dictionary<ushort, int> GlyphToCodePoint { get; } = [];

    /// <summary>
    /// Per-glyph horizontal advance widths in raw font units, indexed by GID (<c>0..GlyphCount-1</c>).
    /// </summary>
    public int[] GlyphAdvanceWidths { get; init; } = [];

    /// <summary>
    /// Per-glyph horizontal advance widths normalized to 1000-unit PDF glyph space, indexed by GID.
    /// </summary>
    public int[] NormalizedGlyphWidths { get; init; } = [];

    public int PdfAscent => NormalizeToPdfUnits(Ascender);
    public int PdfDescent => NormalizeToPdfUnits(Descender);
    public int PdfCapHeight => NormalizeToPdfUnits(CapHeight);

    public int NormalizeToPdfUnits(int fontUnits)
    {
        int upem = UnitsPerEm == 0 ? 1000 : UnitsPerEm;
        return (int)Math.Round(fontUnits * 1000.0 / upem, MidpointRounding.AwayFromZero);
    }

    public int GetPdfGlyphWidth(ushort glyphId)
    {
        if (glyphId < NormalizedGlyphWidths.Length)
            return NormalizedGlyphWidths[glyphId];
        if (NormalizedGlyphWidths.Length > 0)
            return NormalizedGlyphWidths[0];
        return 1000;
    }

    public double MeasureText(string text, double fontSize)
    {
        if (string.IsNullOrEmpty(text))
            return 0.0;

        int upem = UnitsPerEm == 0 ? 1000 : UnitsPerEm;
        double total = 0;

        foreach (Rune rune in text.EnumerateRunes())
        {
            int cp = rune.Value;
            int w;
            if (CharWidths.TryGetValue(cp, out int cw))
            {
                w = cw;
            }
            else if (CodePointToGlyphId.TryGetValue(cp, out ushort gid) && gid < GlyphAdvanceWidths.Length)
            {
                w = GlyphAdvanceWidths[gid];
            }
            else if (GlyphAdvanceWidths.Length > 0 && CodePointToGlyphId.Count > 0)
            {
                w = GlyphAdvanceWidths[0];
            }
            else
            {
                w = EstimateHelveticaWidth(rune.IsBmp ? (char)cp : '?');
            }
            total += w;
        }

        return (total / upem) * fontSize;
    }

    public static int EstimateHelveticaWidth(char c) => c switch
    {
        ' ' => 278,
        'i' or 'l' or '!' or '|' or '.' or ',' or ':' or ';' or '\'' => 278,
        'I' or 'j' or 't' or 'r' or 'f' or '(' or ')' or '[' or ']' => 333,
        'm' or 'w' or 'M' or 'W' => 833,
        'A' or 'B' or 'C' or 'D' or 'E' or 'G' or 'H' or 'K' or 'N' or 'O' or 'P' or 'Q' or 'R' or 'S' or 'U' or 'V' or 'X' or 'Y' => 680,
        >= '0' and <= '9' => 556,
        _ => 556
    };
}

/// <summary>
/// Output of <see cref="TrueTypeSubsetter.Subset(ReadOnlySpan{byte}, IEnumerable{int})"/>.
/// Preserves original GID indexing (<c>CID == original GID</c>) while compacting <c>glyf</c>,
/// rebuilding <c>loca</c>, trimming trailing unused glyph slots, and recomputing SFNT checksums.
/// </summary>
public sealed class TrueTypeSubsetResult
{
    public byte[] SubsetBytes { get; init; } = Array.Empty<byte>();
    public string SubsetTag { get; init; } = "";
    public string SubsetFontName { get; init; } = "";
    public TrueTypeFontMetrics Metrics { get; init; } = new();
    public IReadOnlySet<ushort> RetainedGlyphIds { get; init; } = new HashSet<ushort>();
    public IReadOnlyDictionary<int, ushort> CodePointToGlyphId { get; init; } = new Dictionary<int, ushort>();
    public IReadOnlyDictionary<ushort, int> GlyphIdToCodePoint { get; init; } = new Dictionary<ushort, int>();
    public int OriginalSize { get; init; }
    public int SubsetSize => SubsetBytes.Length;
}

/// <summary>
/// Reflection-free TrueType (SFNT) font parser and glyph subsetter supporting <c>cmap</c> Format 4 (BMP)
/// and Format 12 (full Unicode), composite glyph dependency resolution, GID-preserving <c>glyf</c>/<c>loca</c>
/// compaction, deterministic ISO 32000-2 §9.6.4 subset tagging, and SFNT checksum recomputation.
/// </summary>
public static class TrueTypeSubsetter
{
    private const uint SfntVersionTrueType = 0x00010000u;
    private const uint SfntChecksumMagic = 0xB1B0AFBAu;

    // Composite glyph component flags (OpenType glyf table spec)
    private const ushort Arg1And2AreWords = 0x0001;
    private const ushort WeHaveAScale = 0x0008;
    private const ushort MoreComponents = 0x0020;
    private const ushort WeHaveAnXAndYScale = 0x0040;
    private const ushort WeHaveATwoByTwo = 0x0080;

    private readonly record struct TableRecord(int Offset, int Length, uint Checksum);

    public static TrueTypeFontMetrics ParseMetrics(ReadOnlySpan<byte> ttfBytes, string fallbackName = "EmbeddedTTF")
    {
        if (ttfBytes.Length < 12)
            return new TrueTypeFontMetrics { PostScriptName = SanitizePostScriptName(fallbackName, "EmbeddedTTF") };

        var tables = ParseTableDirectory(ttfBytes);

        ushort unitsPerEm = 1000;
        short xMin = 0;
        short yMin = -250;
        short xMax = 1000;
        short yMax = 750;
        ushort macStyle = 0;
        short indexToLocFormat = 0;
        bool hasHeadBBox = false;

        if (tables.TryGetValue("head", out var head) && head.Offset + 20 <= ttfBytes.Length)
        {
            ushort rawUpem = BinaryPrimitives.ReadUInt16BigEndian(ttfBytes.Slice(head.Offset + 18, 2));
            if (rawUpem != 0)
                unitsPerEm = rawUpem;

            if (head.Length >= 54 && head.Offset + 54 <= ttfBytes.Length)
            {
                xMin = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(head.Offset + 36, 2));
                yMin = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(head.Offset + 38, 2));
                xMax = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(head.Offset + 40, 2));
                yMax = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(head.Offset + 42, 2));
                macStyle = BinaryPrimitives.ReadUInt16BigEndian(ttfBytes.Slice(head.Offset + 44, 2));
                indexToLocFormat = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(head.Offset + 50, 2));
                hasHeadBBox = true;
            }
        }

        short ascender = 750;
        short descender = -250;
        ushort numberOfHMetrics = 0;
        bool hasHhea = false;

        if (tables.TryGetValue("hhea", out var hhea) && hhea.Length >= 36 && hhea.Offset + 36 <= ttfBytes.Length)
        {
            ascender = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(hhea.Offset + 4, 2));
            descender = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(hhea.Offset + 6, 2));
            numberOfHMetrics = BinaryPrimitives.ReadUInt16BigEndian(ttfBytes.Slice(hhea.Offset + 34, 2));
            hasHhea = true;
        }

        ushort weightClass = 400;
        short capHeight = 0;
        if (tables.TryGetValue("OS/2", out var os2) && os2.Length >= 6 && os2.Offset + os2.Length <= ttfBytes.Length)
        {
            ushort os2Version = BinaryPrimitives.ReadUInt16BigEndian(ttfBytes.Slice(os2.Offset, 2));
            ushort rawWeight = BinaryPrimitives.ReadUInt16BigEndian(ttfBytes.Slice(os2.Offset + 4, 2));
            if (rawWeight > 0)
                weightClass = rawWeight;

            if (!hasHhea && os2.Length >= 72)
            {
                ascender = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(os2.Offset + 68, 2));
                descender = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(os2.Offset + 70, 2));
            }

            if (os2Version >= 2 && os2.Length >= 90)
            {
                capHeight = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(os2.Offset + 88, 2));
            }
        }

        if (capHeight <= 0)
            capHeight = ascender > 0 ? ascender : (short)(unitsPerEm * 7 / 10);

        double italicAngle = 0.0;
        bool isFixedPitch = false;
        if (tables.TryGetValue("post", out var post) && post.Length >= 16 && post.Offset + 16 <= ttfBytes.Length)
        {
            int rawItalic = BinaryPrimitives.ReadInt32BigEndian(ttfBytes.Slice(post.Offset + 4, 4));
            italicAngle = rawItalic / 65536.0;
            uint rawFixed = BinaryPrimitives.ReadUInt32BigEndian(ttfBytes.Slice(post.Offset + 12, 4));
            isFixedPitch = rawFixed != 0;
        }

        int glyphCount = 0;
        if (tables.TryGetValue("maxp", out var maxp) && maxp.Length >= 6 && maxp.Offset + 6 <= ttfBytes.Length)
        {
            glyphCount = BinaryPrimitives.ReadUInt16BigEndian(ttfBytes.Slice(maxp.Offset + 4, 2));
        }

        int[] rawAdvanceWidths = Array.Empty<int>();
        int[] normalizedWidths = Array.Empty<int>();
        if (glyphCount > 0 && tables.TryGetValue("hmtx", out var hmtx) && hmtx.Offset + hmtx.Length <= ttfBytes.Length)
        {
            rawAdvanceWidths = ParseAdvanceWidths(ttfBytes.Slice(hmtx.Offset, hmtx.Length), glyphCount, numberOfHMetrics);
            normalizedWidths = new int[glyphCount];
            for (int i = 0; i < glyphCount; i++)
                normalizedWidths[i] = Normalize(rawAdvanceWidths[i], unitsPerEm);
        }

        string psName = fallbackName;
        if (tables.TryGetValue("name", out var nameTbl) && nameTbl.Offset + nameTbl.Length <= ttfBytes.Length)
        {
            string? parsedPsName = ParsePostScriptName(ttfBytes.Slice(nameTbl.Offset, nameTbl.Length));
            if (!string.IsNullOrEmpty(parsedPsName))
                psName = parsedPsName;
        }

        var cpToGid = new Dictionary<int, ushort>();
        var gidToCp = new Dictionary<ushort, int>();
        bool isSymbolic = false;
        if (tables.TryGetValue("cmap", out var cmapTbl) && cmapTbl.Offset + cmapTbl.Length <= ttfBytes.Length)
        {
            ParseCmap(ttfBytes.Slice(cmapTbl.Offset, cmapTbl.Length), glyphCount, cpToGid, gidToCp, out isSymbolic);
        }

        int[] fontBBox = hasHeadBBox
            ? [Normalize(xMin, unitsPerEm), Normalize(yMin, unitsPerEm), Normalize(xMax, unitsPerEm), Normalize(yMax, unitsPerEm)]
            : [0, Normalize(descender, unitsPerEm), 1000, Normalize(ascender, unitsPerEm)];

        int stemV = Math.Clamp((int)Math.Round(50.0 + Math.Pow(weightClass / 65.0, 2.0), MidpointRounding.AwayFromZero), 40, 250);

        int flags = isSymbolic ? 4 : 32; // Symbolic (4) vs Nonsymbolic (32)
        if (isFixedPitch) flags |= 1;    // FixedPitch
        if (Math.Abs(italicAngle) > 0.01 || (macStyle & 0x0002) != 0) flags |= 64; // Italic

        var metrics = new TrueTypeFontMetrics
        {
            PostScriptName = psName,
            UnitsPerEm = unitsPerEm,
            Ascender = ascender,
            Descender = descender,
            CapHeight = capHeight,
            XMin = xMin,
            YMin = yMin,
            XMax = xMax,
            YMax = yMax,
            FontBBox = fontBBox,
            ItalicAngle = italicAngle,
            IsFixedPitch = isFixedPitch,
            IsSymbolic = isSymbolic,
            WeightClass = weightClass,
            StemV = stemV,
            Flags = flags,
            GlyphCount = glyphCount,
            IndexToLocFormat = indexToLocFormat,
            NumberOfHMetrics = numberOfHMetrics,
            GlyphAdvanceWidths = rawAdvanceWidths,
            NormalizedGlyphWidths = normalizedWidths
        };

        foreach (var kv in cpToGid)
        {
            metrics.CodePointToGlyphId[kv.Key] = kv.Value;
            if (kv.Value < rawAdvanceWidths.Length)
                metrics.CharWidths[kv.Key] = rawAdvanceWidths[kv.Value];
        }

        foreach (var kv in gidToCp)
            metrics.GlyphToCodePoint[kv.Key] = kv.Value;

        return metrics;
    }

    public static TrueTypeSubsetResult Subset(ReadOnlySpan<byte> ttfBytes, IEnumerable<int> unicodeCodePoints) =>
        Subset(ttfBytes, unicodeCodePoints, "EmbeddedTTF");

    public static TrueTypeSubsetResult Subset(
        ReadOnlySpan<byte> ttfBytes,
        IEnumerable<int> unicodeCodePoints,
        string fallbackName)
    {
        ArgumentNullException.ThrowIfNull(unicodeCodePoints);

        if (ttfBytes.Length < 12)
            throw new InvalidDataException("TrueType font data is truncated (fewer than 12 bytes).");

        uint sfntVersion = BinaryPrimitives.ReadUInt32BigEndian(ttfBytes.Slice(0, 4));
        if (sfntVersion == 0x4F54544Fu) // 'OTTO' (CFF/OpenType)
            throw new InvalidDataException("CFF-based OpenType ('OTTO') fonts are not TrueType ('glyf') fonts and cannot be subsetted by TrueTypeSubsetter.");

        var tables = ParseTableDirectory(ttfBytes);
        RequireTable(tables, ttfBytes.Length, "head", 54);
        RequireTable(tables, ttfBytes.Length, "hhea", 36);
        RequireTable(tables, ttfBytes.Length, "maxp", 6);
        RequireTable(tables, ttfBytes.Length, "hmtx", 4);
        RequireTable(tables, ttfBytes.Length, "loca", 2);
        RequireTable(tables, ttfBytes.Length, "glyf", 0);

        var metrics = ParseMetrics(ttfBytes, fallbackName);
        if (metrics.GlyphCount <= 0)
            throw new InvalidDataException("TrueType 'maxp' table declares zero glyphs.");

        int origNumGlyphs = metrics.GlyphCount;
        var locaRec = tables["loca"];
        var glyfRec = tables["glyf"];
        ReadOnlySpan<byte> locaSpan = ttfBytes.Slice(locaRec.Offset, locaRec.Length);
        ReadOnlySpan<byte> glyfSpan = ttfBytes.Slice(glyfRec.Offset, glyfRec.Length);

        int[] origGlyphOffsets = ParseLocaOffsets(locaSpan, origNumGlyphs, metrics.IndexToLocFormat, glyfSpan.Length);

        // 1. Collect used GIDs (always retain GID 0 = .notdef)
        var retainedGids = new HashSet<ushort> { 0 };
        var usedCpToGid = new Dictionary<int, ushort>();
        var usedGidToCp = new Dictionary<ushort, int>();

        foreach (int cp in unicodeCodePoints)
        {
            if (cp < 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
                continue;

            if (metrics.CodePointToGlyphId.TryGetValue(cp, out ushort gid) && gid < origNumGlyphs)
            {
                retainedGids.Add(gid);
                usedCpToGid[cp] = gid;
                if (!usedGidToCp.ContainsKey(gid))
                    usedGidToCp[gid] = cp;
            }
        }

        // 2. Recursively resolve composite glyph component dependencies in glyf
        var queue = new Queue<ushort>(retainedGids);
        while (queue.Count > 0)
        {
            ushort gid = queue.Dequeue();
            int start = origGlyphOffsets[gid];
            int end = origGlyphOffsets[gid + 1];
            int len = end - start;
            if (len < 10)
                continue;

            short numberOfContours = BinaryPrimitives.ReadInt16BigEndian(glyfSpan.Slice(start, 2));
            if (numberOfContours >= 0)
                continue;

            int pos = start + 10;
            while (pos + 4 <= end)
            {
                ushort flags = BinaryPrimitives.ReadUInt16BigEndian(glyfSpan.Slice(pos, 2));
                ushort componentGid = BinaryPrimitives.ReadUInt16BigEndian(glyfSpan.Slice(pos + 2, 2));
                pos += 4;

                if (componentGid < origNumGlyphs && retainedGids.Add(componentGid))
                    queue.Enqueue(componentGid);

                // Skip component offset arguments
                pos += (flags & Arg1And2AreWords) != 0 ? 4 : 2;

                // Skip optional affine transform matrix
                if ((flags & WeHaveAScale) != 0)
                    pos += 2;
                else if ((flags & WeHaveAnXAndYScale) != 0)
                    pos += 4;
                else if ((flags & WeHaveATwoByTwo) != 0)
                    pos += 8;

                if ((flags & MoreComponents) == 0)
                    break;
            }
        }

        // 3. Keep original GIDs intact (CID == original GID) while trimming trailing unused GIDs above maxRetainedGid
        ushort maxRetainedGid = 0;
        foreach (ushort gid in retainedGids)
        {
            if (gid > maxRetainedGid)
                maxRetainedGid = gid;
        }
        int newNumGlyphs = maxRetainedGid + 1;

        // 4. Compact glyf to only retained glyphs (4-byte aligned per glyph) and build new loca offsets
        int[] newGlyphOffsets = new int[newNumGlyphs + 1];
        int estimatedGlyfSize = 0;
        foreach (ushort gid in retainedGids)
        {
            int rawLen = origGlyphOffsets[gid + 1] - origGlyphOffsets[gid];
            if (rawLen > 0)
                estimatedGlyfSize += Align4(rawLen);
        }

        byte[] newGlyf = new byte[Math.Max(4, estimatedGlyfSize)];
        int glyfCursor = 0;
        for (int gid = 0; gid < newNumGlyphs; gid++)
        {
            newGlyphOffsets[gid] = glyfCursor;
            if (retainedGids.Contains((ushort)gid))
            {
                int origStart = origGlyphOffsets[gid];
                int rawLen = origGlyphOffsets[gid + 1] - origStart;
                if (rawLen > 0)
                {
                    glyfSpan.Slice(origStart, rawLen).CopyTo(newGlyf.AsSpan(glyfCursor, rawLen));
                    glyfCursor += Align4(rawLen);
                }
            }
        }
        newGlyphOffsets[newNumGlyphs] = glyfCursor;

        // Ensure non-empty glyf payload (at least 4 zero bytes if all retained glyphs were empty)
        int finalGlyfLength = glyfCursor == 0 ? 4 : glyfCursor;
        if (newGlyf.Length != finalGlyfLength)
            Array.Resize(ref newGlyf, finalGlyfLength);

        // Choose compact short loca (format 0) when offsets fit in uint16 * 2, otherwise long loca (format 1)
        bool useShortLoca = (glyfCursor / 2) <= ushort.MaxValue;
        short newIndexToLocFormat = useShortLoca ? (short)0 : (short)1;
        byte[] newLoca = BuildLocaTable(newGlyphOffsets, useShortLoca);

        // 5. Rebuild head, hhea, maxp, hmtx, post, cmap, name + preserve hinting/OS2 tables
        var headRec = tables["head"];
        byte[] newHead = ttfBytes.Slice(headRec.Offset, headRec.Length).ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(newHead.AsSpan(8, 4), 0u); // checkSumAdjustment = 0 before assembly
        BinaryPrimitives.WriteInt16BigEndian(newHead.AsSpan(50, 2), newIndexToLocFormat);

        var maxpRec = tables["maxp"];
        byte[] newMaxp = ttfBytes.Slice(maxpRec.Offset, maxpRec.Length).ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(newMaxp.AsSpan(4, 2), (ushort)newNumGlyphs);

        var hheaRec = tables["hhea"];
        byte[] newHhea = ttfBytes.Slice(hheaRec.Offset, hheaRec.Length).ToArray();
        var hmtxRec = tables["hmtx"];
        byte[] newHmtx = TrimHmtxTable(
            ttfBytes.Slice(hmtxRec.Offset, hmtxRec.Length),
            origNumGlyphs,
            metrics.NumberOfHMetrics,
            newNumGlyphs,
            out ushort newNumberOfHMetrics);
        BinaryPrimitives.WriteUInt16BigEndian(newHhea.AsSpan(34, 2), newNumberOfHMetrics);

        string cleanPsName = StripSubsetPrefix(SanitizePostScriptName(metrics.PostScriptName, fallbackName));
        string subsetTag = ComputeSubsetTag(retainedGids, cleanPsName);
        string subsetFontName = $"{subsetTag}+{cleanPsName}";

        var outTables = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["head"] = newHead,
            ["hhea"] = newHhea,
            ["maxp"] = newMaxp,
            ["hmtx"] = newHmtx,
            ["loca"] = newLoca,
            ["glyf"] = newGlyf,
            ["cmap"] = BuildMinimalCmapTable(usedCpToGid),
            ["name"] = BuildMinimalNameTable(cleanPsName),
            ["post"] = BuildFormat3PostTable(tables, ttfBytes)
        };

        // Preserve TrueType hinting & OS/2 tables when present
        foreach (string optionalTag in new[] { "OS/2", "cvt ", "fpgm", "prep" })
        {
            if (tables.TryGetValue(optionalTag, out var rec) && rec.Length > 0 && rec.Offset + rec.Length <= ttfBytes.Length)
                outTables[optionalTag] = ttfBytes.Slice(rec.Offset, rec.Length).ToArray();
        }

        byte[] subsetBytes = AssembleSfnt(outTables);

        return new TrueTypeSubsetResult
        {
            SubsetBytes = subsetBytes,
            SubsetTag = subsetTag,
            SubsetFontName = subsetFontName,
            Metrics = metrics,
            RetainedGlyphIds = retainedGids,
            CodePointToGlyphId = usedCpToGid,
            GlyphIdToCodePoint = usedGidToCp,
            OriginalSize = ttfBytes.Length
        };
    }

    /// <summary>
    /// Computes the OpenType/TrueType big-endian uint32 table or file checksum (zero-padding trailing 1-3 bytes).
    /// </summary>
    public static uint ComputeSfntChecksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int fullWords = data.Length & ~3;
        for (int i = 0; i < fullWords; i += 4)
        {
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4)));
        }

        int rem = data.Length - fullWords;
        if (rem > 0)
        {
            uint tail = 0;
            for (int i = 0; i < rem; i++)
                tail |= (uint)data[fullWords + i] << (24 - i * 8);
            sum = unchecked(sum + tail);
        }

        return sum;
    }

    /// <summary>
    /// Verifies that an SFNT binary has sorted table tags, 4-byte aligned tables, valid per-table checksums,
    /// and a valid whole-file <c>head.checkSumAdjustment</c> (<c>totalChecksum == 0xB1B0AFBA</c>).
    /// </summary>
    public static bool VerifySfntChecksums(ReadOnlySpan<byte> sfntBytes)
    {
        if (sfntBytes.Length < 12 || (sfntBytes.Length & 3) != 0)
            return false;

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(sfntBytes.Slice(4, 2));
        if (numTables == 0 || 12 + numTables * 16 > sfntBytes.Length)
            return false;

        string? prevTag = null;
        bool sawHead = false;

        for (int i = 0; i < numTables; i++)
        {
            int dirPos = 12 + i * 16;
            string tag = Encoding.ASCII.GetString(sfntBytes.Slice(dirPos, 4));
            if (prevTag is not null && string.CompareOrdinal(prevTag, tag) >= 0)
                return false;
            prevTag = tag;

            uint expectedChecksum = BinaryPrimitives.ReadUInt32BigEndian(sfntBytes.Slice(dirPos + 4, 4));
            uint offsetU = BinaryPrimitives.ReadUInt32BigEndian(sfntBytes.Slice(dirPos + 8, 4));
            uint lengthU = BinaryPrimitives.ReadUInt32BigEndian(sfntBytes.Slice(dirPos + 12, 4));

            if ((offsetU & 3) != 0 || offsetU > (uint)sfntBytes.Length || lengthU > (uint)sfntBytes.Length - offsetU)
                return false;

            int offset = (int)offsetU;
            int length = (int)lengthU;
            ReadOnlySpan<byte> tableSlice = sfntBytes.Slice(offset, length);

            uint actualChecksum;
            if (tag == "head")
            {
                sawHead = true;
                if (length < 12) return false;
                uint adj = BinaryPrimitives.ReadUInt32BigEndian(tableSlice.Slice(8, 4));
                actualChecksum = unchecked(ComputeSfntChecksum(tableSlice) - adj);
            }
            else
            {
                actualChecksum = ComputeSfntChecksum(tableSlice);
            }

            if (actualChecksum != expectedChecksum)
                return false;
        }

        if (!sawHead)
            return false;

        return ComputeSfntChecksum(sfntBytes) == SfntChecksumMagic;
    }

    private static Dictionary<string, TableRecord> ParseTableDirectory(ReadOnlySpan<byte> ttfBytes)
    {
        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(ttfBytes.Slice(4, 2));
        var tables = new Dictionary<string, TableRecord>(numTables, StringComparer.Ordinal);

        int dirPos = 12;
        for (int i = 0; i < numTables && dirPos + 16 <= ttfBytes.Length; i++)
        {
            string tag = Encoding.ASCII.GetString(ttfBytes.Slice(dirPos, 4));
            uint checksum = BinaryPrimitives.ReadUInt32BigEndian(ttfBytes.Slice(dirPos + 4, 4));
            uint offsetU = BinaryPrimitives.ReadUInt32BigEndian(ttfBytes.Slice(dirPos + 8, 4));
            uint lengthU = BinaryPrimitives.ReadUInt32BigEndian(ttfBytes.Slice(dirPos + 12, 4));
            dirPos += 16;

            if (offsetU <= (uint)ttfBytes.Length && lengthU <= (uint)ttfBytes.Length - offsetU)
                tables[tag] = new TableRecord((int)offsetU, (int)lengthU, checksum);
        }

        return tables;
    }

    private static void RequireTable(Dictionary<string, TableRecord> tables, int totalLength, string tag, int minLength)
    {
        if (!tables.TryGetValue(tag, out var rec) || rec.Length < minLength || rec.Offset + rec.Length > totalLength)
            throw new InvalidDataException($"TrueType font is missing required '{tag}' table (minimum {minLength} bytes).");
    }

    private static int[] ParseAdvanceWidths(ReadOnlySpan<byte> hmtx, int glyphCount, ushort numberOfHMetrics)
    {
        var widths = new int[glyphCount];
        if (glyphCount == 0 || hmtx.Length < 2)
            return widths;

        int fullCount = Math.Min(glyphCount, Math.Min((int)numberOfHMetrics, hmtx.Length / 4));
        if (fullCount == 0)
            return widths;

        int lastWidth = 0;
        for (int i = 0; i < fullCount; i++)
        {
            lastWidth = BinaryPrimitives.ReadUInt16BigEndian(hmtx.Slice(i * 4, 2));
            widths[i] = lastWidth;
        }

        for (int i = fullCount; i < glyphCount; i++)
            widths[i] = lastWidth;

        return widths;
    }

    private static int[] ParseLocaOffsets(ReadOnlySpan<byte> loca, int numGlyphs, short indexToLocFormat, int glyfLength)
    {
        var offsets = new int[numGlyphs + 1];
        if (indexToLocFormat == 0)
        {
            int requiredBytes = (numGlyphs + 1) * 2;
            if (loca.Length < requiredBytes)
                throw new InvalidDataException($"TrueType short 'loca' table truncated: expected {requiredBytes} bytes, found {loca.Length}.");

            for (int i = 0; i <= numGlyphs; i++)
            {
                int off = BinaryPrimitives.ReadUInt16BigEndian(loca.Slice(i * 2, 2)) * 2;
                offsets[i] = Math.Clamp(off, 0, glyfLength);
            }
        }
        else if (indexToLocFormat == 1)
        {
            int requiredBytes = (numGlyphs + 1) * 4;
            if (loca.Length < requiredBytes)
                throw new InvalidDataException($"TrueType long 'loca' table truncated: expected {requiredBytes} bytes, found {loca.Length}.");

            for (int i = 0; i <= numGlyphs; i++)
            {
                uint offU = BinaryPrimitives.ReadUInt32BigEndian(loca.Slice(i * 4, 4));
                offsets[i] = offU > (uint)glyfLength ? glyfLength : (int)offU;
            }
        }
        else
        {
            throw new InvalidDataException($"Unsupported TrueType head.indexToLocFormat value: {indexToLocFormat}.");
        }

        // Enforce monotonic non-decreasing offsets to safely handle slightly quirky real-world fonts
        for (int i = 1; i <= numGlyphs; i++)
        {
            if (offsets[i] < offsets[i - 1])
                offsets[i] = offsets[i - 1];
        }

        return offsets;
    }

    private static byte[] BuildLocaTable(int[] glyphOffsets, bool useShortFormat)
    {
        if (useShortFormat)
        {
            byte[] buf = new byte[glyphOffsets.Length * 2];
            for (int i = 0; i < glyphOffsets.Length; i++)
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(i * 2, 2), (ushort)(glyphOffsets[i] / 2));
            return buf;
        }
        else
        {
            byte[] buf = new byte[glyphOffsets.Length * 4];
            for (int i = 0; i < glyphOffsets.Length; i++)
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(i * 4, 4), (uint)glyphOffsets[i]);
            return buf;
        }
    }

    private static byte[] TrimHmtxTable(
        ReadOnlySpan<byte> origHmtx,
        int origNumGlyphs,
        ushort origNumHMetrics,
        int newNumGlyphs,
        out ushort newNumHMetrics)
    {
        int clampedOrigMetrics = Math.Clamp((int)origNumHMetrics, 1, Math.Max(1, Math.Min(origNumGlyphs, origHmtx.Length / 4)));
        int targetMetrics = Math.Min(clampedOrigMetrics, newNumGlyphs);
        newNumHMetrics = (ushort)targetMetrics;

        int trailingLsbCount = newNumGlyphs - targetMetrics;
        byte[] result = new byte[targetMetrics * 4 + trailingLsbCount * 2];

        int fullBytes = targetMetrics * 4;
        int copyFull = Math.Min(fullBytes, origHmtx.Length);
        origHmtx.Slice(0, copyFull).CopyTo(result);

        if (trailingLsbCount > 0)
        {
            int origLsbStart = clampedOrigMetrics * 4;
            int trailingBytes = trailingLsbCount * 2;
            if (origLsbStart < origHmtx.Length)
            {
                int avail = Math.Min(trailingBytes, origHmtx.Length - origLsbStart);
                origHmtx.Slice(origLsbStart, avail).CopyTo(result.AsSpan(fullBytes, avail));
            }
        }

        return result;
    }

    private static void ParseCmap(
        ReadOnlySpan<byte> cmap,
        int glyphCount,
        Dictionary<int, ushort> cpToGid,
        Dictionary<ushort, int> gidToCp,
        out bool isSymbolic)
    {
        isSymbolic = false;
        if (cmap.Length < 4)
            return;

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(2, 2));
        int bestFormat4Offset = -1;
        int bestFormat4Priority = int.MaxValue;
        bool bestFormat4IsSymbol = false;

        int bestFormat12Offset = -1;
        int bestFormat12Priority = int.MaxValue;

        for (int i = 0; i < numTables; i++)
        {
            int recPos = 4 + i * 8;
            if (recPos + 8 > cmap.Length)
                break;

            ushort platformId = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(recPos, 2));
            ushort encodingId = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(recPos + 2, 2));
            uint subOffsetU = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(recPos + 4, 4));
            if (subOffsetU + 4 > (uint)cmap.Length)
                continue;

            int subOffset = (int)subOffsetU;
            ushort format = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(subOffset, 2));

            if (format == 12)
            {
                int prio = (platformId, encodingId) switch
                {
                    (3, 10) => 0,
                    (0, 4) => 1,
                    (0, 6) => 2,
                    _ => 10
                };
                if (prio < bestFormat12Priority)
                {
                    bestFormat12Priority = prio;
                    bestFormat12Offset = subOffset;
                }
            }
            else if (format == 4)
            {
                int prio = (platformId, encodingId) switch
                {
                    (3, 1) => 0,
                    (0, 3) => 1,
                    (0, 4) => 2,
                    (0, 0) or (0, 1) or (0, 2) => 3,
                    (3, 0) => 9, // Windows Symbol
                    _ => 20
                };
                if (prio < bestFormat4Priority)
                {
                    bestFormat4Priority = prio;
                    bestFormat4Offset = subOffset;
                    bestFormat4IsSymbol = platformId == 3 && encodingId == 0;
                }
            }
        }

        if (bestFormat4Offset >= 0)
        {
            ParseCmapFormat4(cmap.Slice(bestFormat4Offset), glyphCount, cpToGid, gidToCp);
            if (bestFormat4IsSymbol && bestFormat12Offset < 0)
                isSymbolic = true;
        }

        if (bestFormat12Offset >= 0)
        {
            ParseCmapFormat12(cmap.Slice(bestFormat12Offset), glyphCount, cpToGid, gidToCp);
        }
    }

    private static void ParseCmapFormat4(
        ReadOnlySpan<byte> sub,
        int glyphCount,
        Dictionary<int, ushort> cpToGid,
        Dictionary<ushort, int> gidToCp)
    {
        if (sub.Length < 16)
            return;

        ushort declaredLen = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(2, 2));
        int limit = Math.Min(sub.Length, Math.Max(16, (int)declaredLen));
        ushort segCountX2 = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(6, 2));
        int segCount = segCountX2 / 2;

        int endCodeOffset = 14;
        int startCodeOffset = endCodeOffset + segCount * 2 + 2; // +2 for reservedPad
        int idDeltaOffset = startCodeOffset + segCount * 2;
        int idRangeOffsetOffset = idDeltaOffset + segCount * 2;

        if (idRangeOffsetOffset + segCount * 2 > limit)
            return;

        for (int i = 0; i < segCount; i++)
        {
            ushort endCode = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(endCodeOffset + i * 2, 2));
            ushort startCode = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(startCodeOffset + i * 2, 2));
            short idDelta = BinaryPrimitives.ReadInt16BigEndian(sub.Slice(idDeltaOffset + i * 2, 2));
            ushort idRangeOffset = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(idRangeOffsetOffset + i * 2, 2));

            if (startCode == 0xFFFF && endCode == 0xFFFF)
                break;
            if (startCode > endCode)
                continue;

            for (int cp = startCode; cp <= endCode; cp++)
            {
                ushort gid;
                if (idRangeOffset == 0)
                {
                    gid = unchecked((ushort)(cp + idDelta));
                }
                else
                {
                    int glyphIndexAddr = idRangeOffsetOffset + i * 2 + idRangeOffset + (cp - startCode) * 2;
                    if (glyphIndexAddr < 0 || glyphIndexAddr + 2 > limit)
                        continue;

                    ushort rawGid = BinaryPrimitives.ReadUInt16BigEndian(sub.Slice(glyphIndexAddr, 2));
                    gid = rawGid == 0 ? (ushort)0 : unchecked((ushort)(rawGid + idDelta));
                }

                if (gid != 0 && (glyphCount == 0 || gid < glyphCount))
                {
                    cpToGid[cp] = gid;
                    if (!gidToCp.ContainsKey(gid))
                        gidToCp[gid] = cp;
                }
            }
        }
    }

    private static void ParseCmapFormat12(
        ReadOnlySpan<byte> sub,
        int glyphCount,
        Dictionary<int, ushort> cpToGid,
        Dictionary<ushort, int> gidToCp)
    {
        if (sub.Length < 16)
            return;

        uint numGroups = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(12, 4));
        int maxGroups = (sub.Length - 16) / 12;
        int groupCount = (int)Math.Min(numGroups, (uint)maxGroups);

        for (int i = 0; i < groupCount; i++)
        {
            int pos = 16 + i * 12;
            uint startChar = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(pos, 4));
            uint endChar = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(pos + 4, 4));
            uint startGlyph = BinaryPrimitives.ReadUInt32BigEndian(sub.Slice(pos + 8, 4));

            if (startChar > 0x10FFFF || startChar > endChar)
                continue;
            if (endChar > 0x10FFFF)
                endChar = 0x10FFFF;

            // Cap pathological span against invalid glyph IDs
            uint span = endChar - startChar;
            if (span > 65536)
                endChar = startChar + 65536;

            for (uint cp = startChar; cp <= endChar; cp++)
            {
                if (cp is >= 0xD800 and <= 0xDFFF)
                    continue;

                uint gidU = startGlyph + (cp - startChar);
                if (gidU == 0 || gidU > ushort.MaxValue)
                    continue;
                if (glyphCount > 0 && gidU >= (uint)glyphCount)
                    break;

                ushort gid = (ushort)gidU;
                cpToGid[(int)cp] = gid;
                if (!gidToCp.ContainsKey(gid))
                    gidToCp[gid] = (int)cp;
            }
        }
    }

    private static string? ParsePostScriptName(ReadOnlySpan<byte> nameTable)
    {
        if (nameTable.Length < 6)
            return null;

        ushort count = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(2, 2));
        ushort stringOffset = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(4, 2));
        if (stringOffset > nameTable.Length)
            return null;

        string? bestName = null;
        int bestPriority = int.MaxValue;

        for (int i = 0; i < count; i++)
        {
            int recPos = 6 + i * 12;
            if (recPos + 12 > nameTable.Length)
                break;

            ushort platformId = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(recPos, 2));
            ushort encodingId = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(recPos + 2, 2));
            ushort languageId = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(recPos + 4, 2));
            ushort nameId = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(recPos + 6, 2));
            ushort length = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(recPos + 8, 2));
            ushort offset = BinaryPrimitives.ReadUInt16BigEndian(nameTable.Slice(recPos + 10, 2));

            if (nameId != 6 || length == 0)
                continue;

            int strStart = stringOffset + offset;
            if (strStart + length > nameTable.Length)
                continue;

            int prio;
            bool isUtf16Be;
            if (platformId == 3 && encodingId == 1 && languageId == 0x0409)
            {
                prio = 0;
                isUtf16Be = true;
            }
            else if (platformId == 3 && (encodingId == 1 || encodingId == 10))
            {
                prio = 1;
                isUtf16Be = true;
            }
            else if (platformId == 0)
            {
                prio = 2;
                isUtf16Be = true;
            }
            else if (platformId == 1 && encodingId == 0 && languageId == 0)
            {
                prio = 3;
                isUtf16Be = false;
            }
            else if (platformId == 1 && encodingId == 0)
            {
                prio = 4;
                isUtf16Be = false;
            }
            else
            {
                continue;
            }

            if (prio >= bestPriority)
                continue;

            ReadOnlySpan<byte> raw = nameTable.Slice(strStart, length);
            string decoded = isUtf16Be
                ? Encoding.BigEndianUnicode.GetString(raw)
                : Encoding.Latin1.GetString(raw);
            string sanitized = SanitizePostScriptName(decoded, "");
            if (!string.IsNullOrEmpty(sanitized))
            {
                bestName = sanitized;
                bestPriority = prio;
            }
        }

        return bestName;
    }

    private static byte[] BuildMinimalCmapTable(Dictionary<int, ushort> usedCpToGid)
    {
        var bmpEntries = new List<(int Cp, ushort Gid)>();
        var allEntries = new List<(int Cp, ushort Gid)>();
        bool hasAstral = false;

        foreach (var kv in usedCpToGid)
        {
            if (kv.Key is >= 0 and <= 0xFFFF)
                bmpEntries.Add((kv.Key, kv.Value));
            else if (kv.Key > 0xFFFF)
                hasAstral = true;

            allEntries.Add((kv.Key, kv.Value));
        }

        bmpEntries.Sort((a, b) => a.Cp.CompareTo(b.Cp));
        allEntries.Sort((a, b) => a.Cp.CompareTo(b.Cp));

        byte[] format4 = BuildCmapFormat4Subtable(bmpEntries);
        byte[]? format12 = hasAstral ? BuildCmapFormat12Subtable(allEntries) : null;

        int numSubtables = format12 is not null ? 2 : 1;
        int headerSize = 4 + numSubtables * 8;
        int totalSize = headerSize + format4.Length + (format12?.Length ?? 0);

        byte[] cmap = new byte[totalSize];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(0, 2), 0); // version
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2, 2), (ushort)numSubtables);

        // Record 0: Platform 3, Encoding 1 (Windows Unicode BMP) -> Format 4
        int f4Offset = headerSize;
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8, 4), (uint)f4Offset);
        format4.CopyTo(cmap.AsSpan(f4Offset));

        if (format12 is not null)
        {
            // Record 1: Platform 3, Encoding 10 (Windows Unicode full) -> Format 12
            int f12Offset = f4Offset + format4.Length;
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(12, 2), 3);
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(14, 2), 10);
            BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(16, 4), (uint)f12Offset);
            format12.CopyTo(cmap.AsSpan(f12Offset));
        }

        return cmap;
    }

    private static byte[] BuildCmapFormat4Subtable(List<(int Cp, ushort Gid)> sortedBmp)
    {
        var segments = new List<(ushort Start, ushort End, short Delta)>();

        int i = 0;
        while (i < sortedBmp.Count)
        {
            int startCp = sortedBmp[i].Cp;
            ushort startGid = sortedBmp[i].Gid;
            int endCp = startCp;
            int expectedGid = startGid;

            while (i + 1 < sortedBmp.Count &&
                   sortedBmp[i + 1].Cp == endCp + 1 &&
                   sortedBmp[i + 1].Gid == expectedGid + 1 &&
                   sortedBmp[i + 1].Cp < 0xFFFF)
            {
                i++;
                endCp = sortedBmp[i].Cp;
                expectedGid = sortedBmp[i].Gid;
            }

            if (startCp < 0xFFFF)
            {
                short delta = unchecked((short)(startGid - startCp));
                segments.Add(((ushort)startCp, (ushort)endCp, delta));
            }
            i++;
        }

        // Mandatory Format 4 sentinel segment
        segments.Add((0xFFFF, 0xFFFF, 1));

        int segCount = segments.Count;
        int segCountX2 = segCount * 2;
        int maxPow2 = 1 << BitOperations.Log2((uint)segCount);
        ushort searchRange = (ushort)(maxPow2 * 2);
        ushort entrySelector = (ushort)BitOperations.Log2((uint)maxPow2);
        ushort rangeShift = (ushort)(segCountX2 - searchRange);

        int length = 16 + segCount * 8;
        byte[] buf = new byte[length];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)length);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 0); // language
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), (ushort)segCountX2);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), rangeShift);

        int endOff = 14;
        int startOff = endOff + segCount * 2 + 2; // +2 reservedPad = 0
        int deltaOff = startOff + segCount * 2;
        // idRangeOffset entries remain 0 (all segments use idDelta directly)

        for (int s = 0; s < segCount; s++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(endOff + s * 2, 2), segments[s].End);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(startOff + s * 2, 2), segments[s].Start);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(deltaOff + s * 2, 2), segments[s].Delta);
        }

        return buf;
    }

    private static byte[] BuildCmapFormat12Subtable(List<(int Cp, ushort Gid)> sortedAll)
    {
        var groups = new List<(uint StartChar, uint EndChar, uint StartGlyph)>();

        int i = 0;
        while (i < sortedAll.Count)
        {
            uint startCp = (uint)sortedAll[i].Cp;
            uint startGid = sortedAll[i].Gid;
            uint endCp = startCp;
            uint expectedGid = startGid;

            while (i + 1 < sortedAll.Count &&
                   (uint)sortedAll[i + 1].Cp == endCp + 1 &&
                   sortedAll[i + 1].Gid == expectedGid + 1)
            {
                i++;
                endCp = (uint)sortedAll[i].Cp;
                expectedGid = sortedAll[i].Gid;
            }

            groups.Add((startCp, endCp, startGid));
            i++;
        }

        int length = 16 + groups.Count * 12;
        byte[] buf = new byte[length];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 12);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), 0); // reserved
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), (uint)length);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), 0); // language
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), (uint)groups.Count);

        for (int g = 0; g < groups.Count; g++)
        {
            int pos = 16 + g * 12;
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(pos, 4), groups[g].StartChar);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(pos + 4, 4), groups[g].EndChar);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(pos + 8, 4), groups[g].StartGlyph);
        }

        return buf;
    }

    private static byte[] BuildMinimalNameTable(string postScriptName)
    {
        // Format 0 name table with Platform 3, Encoding 1, Language 0x0409 (UTF-16BE) for NameIDs 1, 2, 4, 6
        (ushort NameId, string Value)[] entries =
        [
            (1, postScriptName),
            (2, "Regular"),
            (4, postScriptName),
            (6, postScriptName)
        ];

        byte[][] encoded = new byte[entries.Length][];
        int stringDataLen = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            encoded[i] = Encoding.BigEndianUnicode.GetBytes(entries[i].Value);
            stringDataLen += encoded[i].Length;
        }

        int stringOffset = 6 + entries.Length * 12;
        byte[] buf = new byte[stringOffset + stringDataLen];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 0); // format 0
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)entries.Length);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), (ushort)stringOffset);

        int strCursor = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            int recPos = 6 + i * 12;
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(recPos, 2), 3);      // Windows
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(recPos + 2, 2), 1);  // Unicode BMP
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(recPos + 4, 2), 0x0409); // English US
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(recPos + 6, 2), entries[i].NameId);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(recPos + 8, 2), (ushort)encoded[i].Length);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(recPos + 10, 2), (ushort)strCursor);

            encoded[i].CopyTo(buf.AsSpan(stringOffset + strCursor));
            strCursor += encoded[i].Length;
        }

        return buf;
    }

    private static byte[] BuildFormat3PostTable(Dictionary<string, TableRecord> tables, ReadOnlySpan<byte> ttfBytes)
    {
        byte[] post = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(post.AsSpan(0, 4), 0x00030000u); // Format 3.0 (no glyph name table)

        if (tables.TryGetValue("post", out var origPost) && origPost.Length >= 32 && origPost.Offset + 32 <= ttfBytes.Length)
        {
            ttfBytes.Slice(origPost.Offset + 4, 28).CopyTo(post.AsSpan(4, 28));
        }

        return post;
    }

    private static byte[] AssembleSfnt(Dictionary<string, byte[]> tables)
    {
        var sortedTags = new List<string>(tables.Keys);
        sortedTags.Sort(StringComparer.Ordinal);

        int numTables = sortedTags.Count;
        int maxPow2 = 1 << BitOperations.Log2((uint)numTables);
        ushort searchRange = (ushort)(maxPow2 * 16);
        ushort entrySelector = (ushort)BitOperations.Log2((uint)maxPow2);
        ushort rangeShift = (ushort)(numTables * 16 - searchRange);

        int headerLength = 12 + numTables * 16;
        int totalLength = headerLength;
        for (int i = 0; i < numTables; i++)
            totalLength += Align4(tables[sortedTags[i]].Length);

        byte[] output = new byte[totalLength];
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0, 4), SfntVersionTrueType);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(4, 2), (ushort)numTables);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(6, 2), searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(8, 2), entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(10, 2), rangeShift);

        int dataCursor = headerLength;
        int headOffset = -1;

        for (int i = 0; i < numTables; i++)
        {
            string tag = sortedTags[i];
            byte[] tableData = tables[tag];

            if (tag == "head")
            {
                headOffset = dataCursor;
                BinaryPrimitives.WriteUInt32BigEndian(tableData.AsSpan(8, 4), 0u);
            }

            uint checksum = ComputeSfntChecksum(tableData);
            int dirPos = 12 + i * 16;
            Encoding.ASCII.GetBytes(tag, output.AsSpan(dirPos, 4));
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(dirPos + 4, 4), checksum);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(dirPos + 8, 4), (uint)dataCursor);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(dirPos + 12, 4), (uint)tableData.Length);

            tableData.CopyTo(output.AsSpan(dataCursor));
            dataCursor += Align4(tableData.Length);
        }

        if (headOffset >= 0)
        {
            uint totalChecksum = ComputeSfntChecksum(output);
            uint checkSumAdjustment = unchecked(SfntChecksumMagic - totalChecksum);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(headOffset + 8, 4), checkSumAdjustment);
        }

        return output;
    }

    private static string ComputeSubsetTag(HashSet<ushort> retainedGids, string postScriptName)
    {
        var sorted = new ushort[retainedGids.Count];
        retainedGids.CopyTo(sorted);
        Array.Sort(sorted);

        byte[] nameBytes = Encoding.UTF8.GetBytes(postScriptName);
        byte[] payload = new byte[sorted.Length * 2 + nameBytes.Length];
        for (int i = 0; i < sorted.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(i * 2, 2), sorted[i]);
        nameBytes.CopyTo(payload.AsSpan(sorted.Length * 2));

        byte[] hash = SHA256.HashData(payload);
        Span<char> tag = stackalloc char[6];
        for (int i = 0; i < 6; i++)
            tag[i] = (char)('A' + (hash[i] % 26));
        return new string(tag);
    }

    private static string StripSubsetPrefix(string name)
    {
        if (name.Length > 7 && name[6] == '+')
        {
            bool allUpper = true;
            for (int i = 0; i < 6; i++)
            {
                if (name[i] < 'A' || name[i] > 'Z')
                {
                    allUpper = false;
                    break;
                }
            }
            if (allUpper)
                return name[7..];
        }
        return name;
    }

    internal static string SanitizePostScriptName(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c is > ' ' and <= '~' &&
                c is not '(' and not ')' and not '<' and not '>' and not '[' and not ']'
                and not '{' and not '}' and not '/' and not '%' and not '#')
            {
                sb.Append(c);
            }
        }
        return sb.Length > 0 ? sb.ToString() : fallback;
    }

    private static int Normalize(int value, ushort unitsPerEm)
    {
        int upem = unitsPerEm == 0 ? 1000 : unitsPerEm;
        return (int)Math.Round(value * 1000.0 / upem, MidpointRounding.AwayFromZero);
    }

    private static int Align4(int length) => (length + 3) & ~3;
}
