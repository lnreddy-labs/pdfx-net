using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.Redaction;
using PdfX.Core.Security;
using PdfX.Core.Syntax;
using PdfX.Core.Text;
using Xunit;
using Xunit.Abstractions;

namespace PdfX.Tests;

public sealed class TrueTypeEmbeddingTests(ITestOutputHelper output)
{
    [Fact]
    public void ParseMetrics_ReadsAllSfntTables_Cmap4And12_Name_Os2_Post_Hmtx()
    {
        byte[] ttf = SyntheticTrueTypeBuilder.Build(
            postScriptName: "PdfXSynthSans",
            useLongLoca: false,
            italicAngle: -10.5,
            isFixedPitch: false,
            weightClass: 700);

        Assert.True(TrueTypeSubsetter.VerifySfntChecksums(ttf));

        var metrics = TrueTypeSubsetter.ParseMetrics(ttf, "FallbackUnused");

        Assert.Equal("PdfXSynthSans", metrics.PostScriptName);
        Assert.Equal((ushort)2048, metrics.UnitsPerEm);
        Assert.Equal((short)1854, metrics.Ascender);
        Assert.Equal((short)-434, metrics.Descender);
        Assert.Equal((short)1466, metrics.CapHeight);
        Assert.Equal(-10.5, metrics.ItalicAngle, 2);
        Assert.False(metrics.IsFixedPitch);
        Assert.Equal((ushort)700, metrics.WeightClass);
        Assert.True(metrics.StemV >= 150);
        Assert.Equal(32 | 64, metrics.Flags); // Nonsymbolic (32) | Italic (64)
        Assert.Equal(4, metrics.FontBBox.Length);
        Assert.Equal(metrics.NormalizeToPdfUnits(-120), metrics.FontBBox[0]);
        Assert.Equal(metrics.NormalizeToPdfUnits(-420), metrics.FontBBox[1]);
        Assert.Equal(metrics.NormalizeToPdfUnits(2100), metrics.FontBBox[2]);
        Assert.Equal(metrics.NormalizeToPdfUnits(1850), metrics.FontBBox[3]);
        Assert.True(metrics.GlyphCount >= 220);

        // Verify BMP Latin, Euro, Greek Omega, composite E-acute, and astral emoji mappings
        Assert.True(metrics.CodePointToGlyphId.ContainsKey('A'));
        Assert.True(metrics.CodePointToGlyphId.ContainsKey('\u20AC')); // €
        Assert.True(metrics.CodePointToGlyphId.ContainsKey('\u03A9')); // Ω
        Assert.True(metrics.CodePointToGlyphId.ContainsKey('\u00C9')); // É (composite)
        Assert.True(metrics.CodePointToGlyphId.ContainsKey(0x1F600));  // 😀 (astral)
        Assert.True(metrics.CodePointToGlyphId.ContainsKey(0x1F680));  // 🚀 (astral)

        // Verify widths in font units and normalized 1000-unit PDF space
        ushort gidA = metrics.CodePointToGlyphId['A'];
        Assert.Equal(1366, metrics.GlyphAdvanceWidths[gidA]);
        Assert.Equal(667, metrics.NormalizedGlyphWidths[gidA]); // round(1366 * 1000 / 2048) = 667
        Assert.Equal(1366.0 / 2048.0 * 12.0, metrics.MeasureText("A", 12.0), 4);
    }

    [Theory]
    [InlineData(false)] // short loca (indexToLocFormat = 0)
    [InlineData(true)]  // long loca (indexToLocFormat = 1)
    public void Subset_PassesSfntChecksums_ShrinksGlyf_AndRetainsCompositeComponentGlyphs(bool useLongLoca)
    {
        byte[] ttf = SyntheticTrueTypeBuilder.Build(
            postScriptName: "PdfXSynthSans",
            useLongLoca: useLongLoca);
        Assert.True(TrueTypeSubsetter.VerifySfntChecksums(ttf));

        // Request ONLY composite glyphs (É = E + acute, and Ǽ = É + ring -> nested 2-level composite)
        // plus Euro, Greek Omega, and astral 😀. Neither 'E', acute, nor ring is directly requested!
        int[] codePoints = ['H', 'i', ' ', '\u00C9', '\u01FC', '\u20AC', '\u03A9', 0x1F600];
        var subset = TrueTypeSubsetter.Subset(ttf, codePoints);

        // 1. Valid SFNT checksums + head.checkSumAdjustment
        Assert.True(TrueTypeSubsetter.VerifySfntChecksums(subset.SubsetBytes));

        // 2. Dramatic size reduction (200 unused heavy glyphs excised)
        Assert.True(subset.SubsetSize < subset.OriginalSize / 5,
            $"Expected >80% reduction, got {subset.SubsetSize} vs {subset.OriginalSize}");

        // 3. Deterministic 6-letter uppercase subset tag per ISO 32000-2 §9.6.4
        Assert.Matches("^[A-Z]{6}$", subset.SubsetTag);
        Assert.Equal($"{subset.SubsetTag}+PdfXSynthSans", subset.SubsetFontName);
        var subsetRepeat = TrueTypeSubsetter.Subset(ttf, codePoints);
        Assert.Equal(subset.SubsetTag, subsetRepeat.SubsetTag);
        var differentSubset = TrueTypeSubsetter.Subset(ttf, ['A', 'B', 'C']);
        Assert.NotEqual(subset.SubsetTag, differentSubset.SubsetTag);

        // 4. Always retains GID 0 (.notdef) AND recursively retains composite component GIDs
        Assert.Contains((ushort)0, subset.RetainedGlyphIds);
        Assert.Contains(SyntheticTrueTypeBuilder.GidE, subset.RetainedGlyphIds);
        Assert.Contains(SyntheticTrueTypeBuilder.GidAcuteComponent, subset.RetainedGlyphIds);
        Assert.Contains(SyntheticTrueTypeBuilder.GidRingComponent, subset.RetainedGlyphIds);
        Assert.Contains(SyntheticTrueTypeBuilder.GidCompositeEAcute, subset.RetainedGlyphIds);
        Assert.Contains(SyntheticTrueTypeBuilder.GidNestedComposite, subset.RetainedGlyphIds);

        // Unused glyphs should NOT be retained
        Assert.DoesNotContain(SyntheticTrueTypeBuilder.FirstUnusedPaddingGid, subset.RetainedGlyphIds);

        // 5. Re-parsing the subsetted SFNT succeeds and preserves exact PostScript name & requested cmap entries
        var reparsed = TrueTypeSubsetter.ParseMetrics(subset.SubsetBytes);
        Assert.Equal("PdfXSynthSans", reparsed.PostScriptName);
        Assert.Equal((ushort)2048, reparsed.UnitsPerEm);
        Assert.Equal(subset.CodePointToGlyphId['\u00C9'], reparsed.CodePointToGlyphId['\u00C9']);
        Assert.Equal(subset.CodePointToGlyphId[0x1F600], reparsed.CodePointToGlyphId[0x1F600]);
        Assert.False(reparsed.CodePointToGlyphId.ContainsKey('Z'));
    }

    [Fact]
    public void EmbedType0Font_AuditsAsEmbeddedSubset_AndPassesPdfA2bValidation()
    {
        byte[] ttf = SyntheticTrueTypeBuilder.Build(postScriptName: "PdfXSynthSans", useLongLoca: true);
        string text = "Invoice #42: \u20AC199.50 \u03A9 \u00C9 \U0001F600";

        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage(595.28, 841.89);

        var embedded = PdfTrueTypeEmbedder.EmbedType0Font(
            doc,
            ttf,
            textUsed: text,
            subset: true,
            resourceName: "F10");

        Assert.True(embedded.IsSubset);
        Assert.Matches("^[A-Z]{6}\\+PdfXSynthSans$", embedded.BaseFontName);
        Assert.True(embedded.EmbeddedBytesLength < embedded.OriginalBytesLength / 4);

        // Replace page resources with ONLY the embedded Type0 font (no unembedded Standard-14 fonts)
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;
        pageDict["Resources"] = new PdfDictionary();
        PdfTrueTypeEmbedder.AttachToPage(doc, 0, embedded);

        string hex = embedded.EncodeHexString(text);
        string content = $"BT /{embedded.ResourceName} 14 Tf 72 720 Td {hex} Tj ET\n";
        doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes(content), compress: true);

        // Apply PDF/A-2b profile
        var ts = new DateTimeOffset(2026, 5, 10, 9, 0, 0, TimeSpan.Zero);
        PdfA2bProfile.Apply(doc, new PdfA2bOptions
        {
            Title = "Embedded TrueType PDF/A-2b Specimen",
            Author = "PdfX",
            CreateDate = ts,
            ModifyDate = ts,
            MetadataDate = ts
        });

        // Validate before save
        var preValidation = PdfA2bValidator.Validate(doc);
        Assert.True(preValidation.IsCompliant, string.Join("\n", preValidation.Violations));
        Assert.Empty(preValidation.Violations);

        // Save, reopen, and verify font audit + FontFile2 /Length1 + PDF/A-2b compliance
        byte[] pdfBytes = doc.ToArray();
        using var reopened = PdfDocument.Open(pdfBytes);

        var postValidation = PdfA2bValidator.Validate(reopened);
        Assert.True(postValidation.IsCompliant, string.Join("\n", postValidation.Violations));
        Assert.Empty(postValidation.Violations);

        var audit = PdfFontAuditor.AuditFonts(reopened);
        var entry = Assert.Single(audit);
        Assert.Equal(embedded.BaseFontName, entry.BaseFont);
        Assert.Equal("Type0", entry.Subtype);
        Assert.Equal("Identity-H", entry.Encoding);
        Assert.True(entry.IsEmbedded);
        Assert.True(entry.IsSubset);
        Assert.Equal("Embedded (Subset)", entry.Status);

        // Verify /FontFile2 /Length1 matches uncompressed subset TTF length and checksums validate
        var type0 = (PdfDictionary)reopened.Resolve(embedded.FontRef)!;
        var descendants = (PdfArray)reopened.Resolve(type0["DescendantFonts"])!;
        var cidFont = (PdfDictionary)reopened.Resolve(descendants[0])!;
        Assert.Equal("CIDFontType2", cidFont.GetName("Subtype"));
        Assert.Equal("Identity", cidFont.GetName("CIDToGIDMap"));

        var descriptor = (PdfDictionary)reopened.Resolve(cidFont["FontDescriptor"])!;
        var fontFile2 = (PdfStream)reopened.Resolve(descriptor["FontFile2"])!;
        byte[] decodedFont = fontFile2.GetDecodedBytes();
        Assert.Equal(embedded.EmbeddedBytesLength, fontFile2.Dictionary.GetInt("Length1"));
        Assert.Equal(embedded.EmbeddedBytesLength, decodedFont.Length);
        Assert.True(TrueTypeSubsetter.VerifySfntChecksums(decodedFont));
    }

    [Fact]
    public void EmbedType0Font_RoundTrip_ExtractPageText_RecoversExactUnicodeIncludingAstralSurrogates()
    {
        byte[] ttf = SyntheticTrueTypeBuilder.Build(postScriptName: "PdfXSynthSans", useLongLoca: false);
        string unicodeText = "Hello \u20AC500 \u03A9 \u00C9 \U0001F600 \U0001F680";

        using var doc = PdfDocument.Create();
        doc.AddBlankPage();

        var embedded = PdfTrueTypeEmbedder.EmbedType0Font(doc, ttf, unicodeText, subset: true, resourceName: "F10");
        PdfTrueTypeEmbedder.AttachToPage(doc, 0, embedded);

        string hex = embedded.EncodeHexString(unicodeText);
        // 19 Unicode scalar values => 19 * 4 = 76 hex digits + '<' and '>' = 78 chars
        int runeCount = unicodeText.EnumerateRunes().Count();
        Assert.Equal(runeCount * 4 + 2, hex.Length);

        string stream = $"BT /F10 14 Tf 72 700 Td {hex} Tj ET\n";
        doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes(stream), compress: true);

        using var reopened = PdfDocument.Open(doc.ToArray());
        string extracted = PdfTextInterpreter.ExtractPageText(reopened, 0);
        Assert.Equal(unicodeText, extracted);

        // Verify glyph width measurement agrees closely with PdfTextInterpreter layout width
        var interpreted = PdfTextInterpreter.InterpretPage(reopened, 0);
        var run = Assert.Single(interpreted.TextRuns);
        double measured = embedded.MeasureText(unicodeText, 14.0);
        Assert.InRange(Math.Abs(run.Width - measured), 0.0, 0.25);
    }

    [Fact]
    public void EmbedType0Font_FullEmbed_WithoutSubsetting_PreservesFullFontAndRoundTrips()
    {
        byte[] ttf = SyntheticTrueTypeBuilder.Build(postScriptName: "PdfXSynthSans", useLongLoca: false);
        string text = "Full Embed \u20AC \u03A9 \U0001F600";

        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;
        pageDict["Resources"] = new PdfDictionary();

        var embedded = PdfTrueTypeEmbedder.EmbedType0Font(doc, ttf, text, subset: false, resourceName: "F12");
        Assert.False(embedded.IsSubset);
        Assert.Equal("PdfXSynthSans", embedded.BaseFontName);
        Assert.Equal(ttf.Length, embedded.EmbeddedBytesLength);
        Assert.Equal(ttf.Length, embedded.OriginalBytesLength);

        PdfTrueTypeEmbedder.AttachToPage(doc, 0, embedded);
        doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes($"BT /F12 12 Tf 72 720 Td {embedded.EncodeHexString(text)} Tj ET\n"), compress: true);

        using var reopened = PdfDocument.Open(doc.ToArray());
        var audit = PdfFontAuditor.AuditFonts(reopened);
        var entry = Assert.Single(audit);
        Assert.True(entry.IsEmbedded);
        Assert.False(entry.IsSubset);
        Assert.Equal("Embedded (Full)", entry.Status);

        Assert.Equal(text, PdfTextInterpreter.ExtractPageText(reopened, 0));
    }

    [Fact]
    public void ToUnicodeCMap_ChunksMoreThan100Entries_AndRoundTripsThroughParser()
    {
        var map = new Dictionary<ushort, int>();
        for (int i = 0; i < 245; i++)
            map[(ushort)(i + 1)] = 0x0021 + i;
        // Add 5 astral code points for 250 total entries
        for (int i = 0; i < 5; i++)
            map[(ushort)(300 + i)] = 0x1F600 + i;

        string cmapText = PdfTrueTypeEmbedder.BuildToUnicodeCMap(map);

        // Must be split into 3 chunks: 100, 100, 50
        Assert.Equal(3, Regex.Matches(cmapText, @"\bbeginbfchar\b").Count);
        Assert.Contains("100 beginbfchar\n", cmapText);
        Assert.Contains("50 beginbfchar\n", cmapText);

        var parsed = ToUnicodeCMap.Parse(Encoding.ASCII.GetBytes(cmapText));
        Assert.Equal(250, parsed.EntryCount);
        Assert.True(parsed.TryMapCode(1, 2, out string first));
        Assert.Equal("!", first);
        Assert.True(parsed.TryMapCode(300, 2, out string emoji));
        Assert.Equal("\U0001F600", emoji);
        Assert.True(parsed.TryMapCode(304, 2, out string emojiLast));
        Assert.Equal(char.ConvertFromUtf32(0x1F604), emojiLast);
    }

    [Fact]
    public void PdfRedactor_RedactsTextRenderedWithEmbeddedTrueTypeFont()
    {
        byte[] ttf = SyntheticTrueTypeBuilder.Build(postScriptName: "PdfXSynthSans", useLongLoca: false);
        string line1 = "Client Alice SSN 123-45-6789 Amount \u20AC500";
        string line2 = "Public Summary Approved \u03A9 \U0001F600";

        using var doc = PdfDocument.Create();
        doc.AddBlankPage();

        var embedded = PdfTrueTypeEmbedder.EmbedType0Font(
            doc,
            ttf,
            textUsed: line1 + line2,
            subset: true,
            resourceName: "F10");
        PdfTrueTypeEmbedder.AttachToPage(doc, 0, embedded);

        string stream =
            $"BT /F10 12 Tf 72 720 Td {embedded.EncodeHexString(line1)} Tj ET\n" +
            $"BT /F10 12 Tf 72 680 Td {embedded.EncodeHexString(line2)} Tj ET\n";
        doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes(stream), compress: false);

        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = [@"\b123-45-6789\b"],
            ReplacementLabel = "[REDACTED]",
            DrawBlackoutBar = true,
            ScrubMetadata = true
        });

        Assert.Equal(1, report.TextRunsRemoved);
        Assert.Contains("123-45-6789", report.MatchedSamples);

        using var reopened = PdfDocument.Open(doc.ToArray());
        string extracted = PdfTextInterpreter.ExtractPageText(reopened, 0);
        Assert.DoesNotContain("123-45-6789", extracted);
        Assert.Contains("Client Alice SSN", extracted);
        Assert.Contains("Amount \u20AC500", extracted);
        Assert.Contains("Public Summary Approved \u03A9 \U0001F600", extracted);

        // Verify no fake-redaction vulnerability remains
        var fakeAudit = PdfRedactor.AuditFakeRedactions(reopened);
        Assert.False(fakeAudit.HasVulnerabilities,
            string.Join("; ", fakeAudit.Findings.Select(f => f.Reason)));
    }

    [Fact]
    public void RealWorldWindowsFont_Arial_SubsetsDramatically_PassesPdfA2b_AndRoundTrips()
    {
        const string arialPath = @"C:\Windows\Fonts\arial.ttf";
        if (!File.Exists(arialPath))
            return;

        byte[] arialBytes = File.ReadAllBytes(arialPath);
        string sampleText = "Hello World! Price: \u20AC42.99 \u03A9";

        var subset = TrueTypeSubsetter.Subset(arialBytes, sampleText.EnumerateRunes().Select(r => r.Value));
        Assert.True(TrueTypeSubsetter.VerifySfntChecksums(subset.SubsetBytes));
        Assert.True(subset.SubsetSize < arialBytes.Length / 10,
            $"Expected >90% reduction on Arial, got {subset.SubsetSize:N0} bytes vs {arialBytes.Length:N0} bytes");

        double savingsPct = (1.0 - (double)subset.SubsetSize / arialBytes.Length) * 100.0;
        output.WriteLine($"Arial subsetting ('{sampleText}'): {arialBytes.Length:N0} -> {subset.SubsetSize:N0} bytes ({savingsPct:F2}% reduction, {subset.RetainedGlyphIds.Count} retained GIDs, tag={subset.SubsetTag})");

        var helloSubset = TrueTypeSubsetter.Subset(arialBytes, "Hello World".EnumerateRunes().Select(r => r.Value));
        Assert.True(TrueTypeSubsetter.VerifySfntChecksums(helloSubset.SubsetBytes));
        double helloSavingsPct = (1.0 - (double)helloSubset.SubsetSize / arialBytes.Length) * 100.0;
        output.WriteLine($"Arial subsetting ('Hello World'): {arialBytes.Length:N0} -> {helloSubset.SubsetSize:N0} bytes ({helloSavingsPct:F2}% reduction, {helloSubset.RetainedGlyphIds.Count} retained GIDs)");

        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;
        pageDict["Resources"] = new PdfDictionary();

        var embedded = PdfTrueTypeEmbedder.EmbedType0Font(doc, arialBytes, sampleText, subset: true, resourceName: "F10");
        PdfTrueTypeEmbedder.AttachToPage(doc, 0, embedded);
        doc.SetPageContentBytes(
            0,
            Encoding.ASCII.GetBytes($"BT /F10 14 Tf 72 720 Td {embedded.EncodeHexString(sampleText)} Tj ET\n"),
            compress: true);

        var ts = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        PdfA2bProfile.Apply(doc, new PdfA2bOptions
        {
            Title = "Arial Subset PDF/A-2b Test",
            Author = "PdfX",
            CreateDate = ts,
            ModifyDate = ts,
            MetadataDate = ts
        });

        using var reopened = PdfDocument.Open(doc.ToArray());
        var validation = PdfA2bValidator.Validate(reopened);
        Assert.True(validation.IsCompliant, string.Join("\n", validation.Violations));
        Assert.Equal(sampleText, PdfTextInterpreter.ExtractPageText(reopened, 0));

        var audit = PdfFontAuditor.AuditFonts(reopened);
        var entry = Assert.Single(audit);
        Assert.True(entry.IsEmbedded);
        Assert.True(entry.IsSubset);
    }

    /// <summary>
    /// Self-contained, deterministic synthetic TrueType (SFNT) font builder for cross-platform tests.
    /// Emits valid <c>head</c>, <c>hhea</c>, <c>maxp</c>, <c>hmtx</c>, <c>loca</c>, <c>glyf</c> (simple +
    /// single-level &amp; nested composite glyphs + heavy unused padding glyphs), <c>cmap</c> (Format 4 with
    /// both idDelta and idRangeOffset segments + Format 12 with astral Unicode), <c>name</c>, <c>OS/2</c>,
    /// and <c>post</c> tables with exact SFNT checksums.
    /// </summary>
    private static class SyntheticTrueTypeBuilder
    {
        public const ushort GidNotdef = 0;
        public const ushort GidSpace = 1;
        public const ushort GidAcuteComponent = 2; // unmapped helper glyph referenced only by composite É
        public const ushort GidRingComponent = 3;  // unmapped helper glyph referenced only by nested composite Ǽ
        public const ushort GidE = 4;              // 'E' (simple glyph, also component of É)
        public const ushort GidCompositeEAcute = 5; // 'É' (U+00C9) composite referencing GidE + GidAcuteComponent
        public const ushort GidNestedComposite = 6; // 'Ǽ' (U+01FC) composite referencing GidCompositeEAcute + GidRingComponent
        public const ushort FirstUnusedPaddingGid = 120;

        public static byte[] Build(
            string postScriptName = "PdfXSynthSans",
            bool useLongLoca = false,
            double italicAngle = 0.0,
            bool isFixedPitch = false,
            ushort weightClass = 400)
        {
            const ushort unitsPerEm = 2048;
            const int unusedPaddingCount = 150;
            int totalGlyphs = FirstUnusedPaddingGid + unusedPaddingCount;

            var glyphs = new byte[totalGlyphs][];
            var advanceWidths = new ushort[totalGlyphs];
            var cpToGid = new Dictionary<int, ushort>();

            // GID 0: .notdef
            glyphs[GidNotdef] = MakeSimpleSquareGlyph(100, 0, 900, 1400, extraInstructionBytes: 8);
            advanceWidths[GidNotdef] = 1024;

            // GID 1: space (empty outline)
            glyphs[GidSpace] = Array.Empty<byte>();
            advanceWidths[GidSpace] = 569;
            cpToGid[' '] = GidSpace;

            // GID 2 & 3: unmapped accent component glyphs (only reachable through composite glyphs!)
            glyphs[GidAcuteComponent] = MakeSimpleSquareGlyph(200, 1500, 450, 1750, extraInstructionBytes: 4);
            advanceWidths[GidAcuteComponent] = 682;

            glyphs[GidRingComponent] = MakeSimpleSquareGlyph(250, 1550, 420, 1720, extraInstructionBytes: 6);
            advanceWidths[GidRingComponent] = 682;

            // GID 4: 'E'
            glyphs[GidE] = MakeSimpleSquareGlyph(120, 0, 1200, 1466, extraInstructionBytes: 4);
            advanceWidths[GidE] = 1366;
            cpToGid['E'] = GidE;

            // GID 5: 'É' (U+00C9) composite: GidE (byte args + WE_HAVE_A_SCALE) + GidAcuteComponent (word args + WE_HAVE_AN_X_AND_Y_SCALE)
            glyphs[GidCompositeEAcute] = MakeCompositeGlyph(
            [
                (Flags: 0x0020 | 0x0002 | 0x0008, Gid: GidE, ExtraBytes: 2 + 2),                 // MORE_COMPONENTS + XY + SCALE
                (Flags: 0x0001 | 0x0002 | 0x0040, Gid: GidAcuteComponent, ExtraBytes: 4 + 4)     // WORDS + XY + X_AND_Y_SCALE
            ]);
            advanceWidths[GidCompositeEAcute] = 1366;
            cpToGid['\u00C9'] = GidCompositeEAcute;

            // GID 6: 'Ǽ' (U+01FC) nested composite: GidCompositeEAcute + GidRingComponent (with 2x2 matrix!)
            glyphs[GidNestedComposite] = MakeCompositeGlyph(
            [
                (Flags: 0x0020 | 0x0002, Gid: GidCompositeEAcute, ExtraBytes: 2),
                (Flags: 0x0001 | 0x0002 | 0x0080, Gid: GidRingComponent, ExtraBytes: 4 + 8)      // WORDS + XY + TWO_BY_TWO
            ]);
            advanceWidths[GidNestedComposite] = 1480;
            cpToGid['\u01FC'] = GidNestedComposite;

            // Assign ASCII printable characters (0x21..0x7E except 'E') starting at GID 7
            ushort nextGid = 7;
            for (int cp = 0x21; cp <= 0x7E; cp++)
            {
                if (cp == 'E') continue;
                ushort gid = nextGid++;
                glyphs[gid] = MakeSimpleSquareGlyph(80, 0, 1000, 1400, extraInstructionBytes: 2);
                advanceWidths[gid] = cp switch
                {
                    'A' => 1366,
                    'i' or 'l' or '!' or '.' or ':' => 569,
                    'm' or 'w' or 'M' or 'W' => 1706,
                    >= '0' and <= '9' => 1139,
                    _ => 1139
                };
                cpToGid[cp] = gid;
            }

            // Special Unicode BMP + Astral glyphs
            void AddChar(int cp, ushort width)
            {
                ushort gid = nextGid++;
                glyphs[gid] = MakeSimpleSquareGlyph(60, 0, (short)(width - 60), 1466, extraInstructionBytes: 4);
                advanceWidths[gid] = width;
                cpToGid[cp] = gid;
            }

            AddChar('\u20AC', 1139); // €
            AddChar('\u03A9', 1536); // Ω
            AddChar(0x1F600, 2048);  // 😀
            AddChar(0x1F680, 2048);  // 🚀

            // Fill remaining slots up to FirstUnusedPaddingGid
            for (int g = nextGid; g < FirstUnusedPaddingGid; g++)
            {
                glyphs[g] = MakeSimpleSquareGlyph(50, 0, 900, 1000, extraInstructionBytes: 4);
                advanceWidths[g] = 1024;
            }

            // Fill heavy unused padding glyphs (each ~420 bytes) so subsetting proves substantial glyf shrinkage
            for (int i = 0; i < unusedPaddingCount; i++)
            {
                int gid = FirstUnusedPaddingGid + i;
                glyphs[gid] = MakeSimpleSquareGlyph(50, 0, 900, 1200, extraInstructionBytes: 400);
                advanceWidths[gid] = 1024;
                cpToGid[0xE000 + i] = (ushort)gid; // PUA unused code points
            }

            // Assemble glyf + loca
            var offsets = new int[totalGlyphs + 1];
            using var glyfMs = new MemoryStream();
            for (int g = 0; g < totalGlyphs; g++)
            {
                offsets[g] = (int)glyfMs.Length;
                byte[] gData = glyphs[g];
                if (gData.Length > 0)
                {
                    glyfMs.Write(gData);
                    int pad = (4 - (gData.Length % 4)) % 4;
                    for (int p = 0; p < pad; p++) glyfMs.WriteByte(0);
                }
            }
            offsets[totalGlyphs] = (int)glyfMs.Length;
            byte[] glyf = glyfMs.ToArray();

            bool actualLongLoca = useLongLoca || (glyf.Length / 2) > ushort.MaxValue;
            byte[] loca = actualLongLoca
                ? new byte[(totalGlyphs + 1) * 4]
                : new byte[(totalGlyphs + 1) * 2];
            for (int i = 0; i <= totalGlyphs; i++)
            {
                if (actualLongLoca)
                    BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(i * 4, 4), (uint)offsets[i]);
                else
                    BinaryPrimitives.WriteUInt16BigEndian(loca.AsSpan(i * 2, 2), (ushort)(offsets[i] / 2));
            }

            // Build head (54 bytes)
            byte[] head = new byte[54];
            BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(0, 4), 0x00010000u);
            BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(4, 4), 0x00010000u);
            BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(12, 4), 0x5F0F3CF5u); // magicNumber
            BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(16, 2), 0x000B);      // flags
            BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18, 2), unitsPerEm);
            BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(36, 2), -120);        // xMin
            BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(38, 2), -420);        // yMin
            BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(40, 2), 2100);        // xMax
            BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(42, 2), 1850);        // yMax
            BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(44, 2), (ushort)((Math.Abs(italicAngle) > 0.01 ? 2 : 0) | (weightClass >= 700 ? 1 : 0)));
            BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(46, 2), 8);           // lowestRecPPEM
            BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(48, 2), 2);            // fontDirectionHint
            BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50, 2), actualLongLoca ? (short)1 : (short)0);

            // Build hhea (36 bytes)
            byte[] hhea = new byte[36];
            BinaryPrimitives.WriteUInt32BigEndian(hhea.AsSpan(0, 4), 0x00010000u);
            BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(4, 2), 1854);  // ascender
            BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(6, 2), -434);  // descender
            BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(8, 2), 67);    // lineGap
            BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(10, 2), 2048); // advanceWidthMax
            BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34, 2), (ushort)totalGlyphs);

            // Build maxp (32 bytes v1.0)
            byte[] maxp = new byte[32];
            BinaryPrimitives.WriteUInt32BigEndian(maxp.AsSpan(0, 4), 0x00010000u);
            BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4, 2), (ushort)totalGlyphs);
            BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(6, 2), 16); // maxPoints
            BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(8, 2), 2);  // maxContours

            // Build hmtx
            byte[] hmtx = new byte[totalGlyphs * 4];
            for (int g = 0; g < totalGlyphs; g++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(g * 4, 2), advanceWidths[g]);
                BinaryPrimitives.WriteInt16BigEndian(hmtx.AsSpan(g * 4 + 2, 2), 50);
            }

            // Build OS/2 (96 bytes v4)
            byte[] os2 = new byte[96];
            BinaryPrimitives.WriteUInt16BigEndian(os2.AsSpan(0, 2), 4);            // version 4
            BinaryPrimitives.WriteUInt16BigEndian(os2.AsSpan(4, 2), weightClass);  // usWeightClass
            BinaryPrimitives.WriteUInt16BigEndian(os2.AsSpan(6, 2), 5);            // usWidthClass
            BinaryPrimitives.WriteInt16BigEndian(os2.AsSpan(68, 2), 1854);         // sTypoAscender
            BinaryPrimitives.WriteInt16BigEndian(os2.AsSpan(70, 2), -434);         // sTypoDescender
            BinaryPrimitives.WriteInt16BigEndian(os2.AsSpan(88, 2), 1466);         // sCapHeight

            // Build post (32 bytes v3.0)
            byte[] post = new byte[32];
            BinaryPrimitives.WriteUInt32BigEndian(post.AsSpan(0, 4), 0x00030000u);
            BinaryPrimitives.WriteInt32BigEndian(post.AsSpan(4, 4), (int)Math.Round(italicAngle * 65536.0));
            BinaryPrimitives.WriteUInt32BigEndian(post.AsSpan(12, 4), isFixedPitch ? 1u : 0u);

            // Build name table (PostScript name ID 6)
            byte[] name = BuildNameTable(postScriptName);

            // Build cmap (Format 4 with idRangeOffset + idDelta, plus Format 12 with astral plane)
            byte[] cmap = BuildCmapWithFormat4And12(cpToGid);

            var tables = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["OS/2"] = os2,
                ["cmap"] = cmap,
                ["glyf"] = glyf,
                ["head"] = head,
                ["hhea"] = hhea,
                ["hmtx"] = hmtx,
                ["loca"] = loca,
                ["maxp"] = maxp,
                ["name"] = name,
                ["post"] = post
            };

            return AssembleSfnt(tables);
        }

        private static byte[] MakeSimpleSquareGlyph(short xMin, short yMin, short xMax, short yMax, int extraInstructionBytes)
        {
            // Minimal valid 1-contour, 4-point simple glyph with optional instruction padding
            int headerLen = 10; // numberOfContours + bbox
            int endPtsLen = 2;  // endPtsOfContours[0] = 3
            int instrLenField = 2;
            int bodyLen = 4 + 8 + 8; // 4 flags + 4 x-coords (short) + 4 y-coords (short)
            byte[] buf = new byte[headerLen + endPtsLen + instrLenField + extraInstructionBytes + bodyLen];

            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(0, 2), 1); // 1 contour
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(2, 2), xMin);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(4, 2), yMin);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(6, 2), xMax);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(8, 2), yMax);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 3); // 4 points (0..3)
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), (ushort)extraInstructionBytes);

            int p = 14 + extraInstructionBytes;
            // Flags: on-curve (0x01) for all 4 points, 16-bit deltas
            buf[p++] = 0x01;
            buf[p++] = 0x01;
            buf[p++] = 0x01;
            buf[p++] = 0x01;

            // X deltas
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(p, 2), xMin); p += 2;
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(p, 2), (short)(xMax - xMin)); p += 2;
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(p, 2), 0); p += 2;
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(p, 2), (short)-(xMax - xMin)); p += 2;

            // Y deltas
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(p, 2), yMin); p += 2;
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(p, 2), 0); p += 2;
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(p, 2), (short)(yMax - yMin)); p += 2;
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(p, 2), 0);

            return buf;
        }

        private static byte[] MakeCompositeGlyph((ushort Flags, ushort Gid, int ExtraBytes)[] components)
        {
            int size = 10;
            foreach (var c in components)
                size += 4 + c.ExtraBytes;

            byte[] buf = new byte[size];
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(0, 2), -1); // composite glyph
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(4, 2), 0);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(6, 2), 1400);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(8, 2), 1800);

            int pos = 10;
            foreach (var c in components)
            {
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), c.Flags);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos + 2, 2), c.Gid);
                pos += 4 + c.ExtraBytes;
            }
            return buf;
        }

        private static byte[] BuildNameTable(string psName)
        {
            byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(psName);
            byte[] buf = new byte[6 + 12 + utf16.Length];
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 18);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), 3);      // Windows
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 1);      // Unicode BMP
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 0x0409); // en-US
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), 6);      // PostScript name
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), (ushort)utf16.Length);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), 0);
            utf16.CopyTo(buf.AsSpan(18));
            return buf;
        }

        private static byte[] BuildCmapWithFormat4And12(Dictionary<int, ushort> cpToGid)
        {
            // Build Format 4 (including an idRangeOffset segment for 'A'..'Z' to test both Format 4 paths!)
            var bmp = cpToGid.Where(kv => kv.Key <= 0xFFFF).OrderBy(kv => kv.Key).ToList();
            var all = cpToGid.OrderBy(kv => kv.Key).ToList();

            var f4Segments = new List<(ushort Start, ushort End, short Delta, ushort[]? GlyphIds)>();
            int idx = 0;
            while (idx < bmp.Count)
            {
                if (bmp[idx].Key == 'A')
                {
                    // Encode 'A'..'Z' as an idRangeOffset glyphIdArray segment (since 'E' has non-contiguous GID 4!)
                    var arr = new ushort[26];
                    for (int c = 'A'; c <= 'Z'; c++)
                        arr[c - 'A'] = cpToGid[c];
                    f4Segments.Add(('A', 'Z', 0, arr));
                    while (idx < bmp.Count && bmp[idx].Key <= 'Z') idx++;
                    continue;
                }

                int startCp = bmp[idx].Key;
                ushort startGid = bmp[idx].Value;
                int endCp = startCp;
                int curGid = startGid;
                while (idx + 1 < bmp.Count &&
                       bmp[idx + 1].Key != 'A' &&
                       bmp[idx + 1].Key == endCp + 1 &&
                       bmp[idx + 1].Value == curGid + 1)
                {
                    idx++;
                    endCp = bmp[idx].Key;
                    curGid = bmp[idx].Value;
                }
                f4Segments.Add(((ushort)startCp, (ushort)endCp, unchecked((short)(startGid - startCp)), null));
                idx++;
            }
            f4Segments.Add((0xFFFF, 0xFFFF, 1, null));

            int segCount = f4Segments.Count;
            var glyphIdArray = new List<ushort>();
            var idRangeOffsets = new ushort[segCount];
            for (int s = 0; s < segCount; s++)
            {
                if (f4Segments[s].GlyphIds is { } arr)
                {
                    // Distance in bytes from idRangeOffset[s] to glyphIdArray entry
                    idRangeOffsets[s] = (ushort)((segCount - s + glyphIdArray.Count) * 2);
                    glyphIdArray.AddRange(arr);
                }
            }

            int f4Len = 16 + segCount * 8 + glyphIdArray.Count * 2;
            byte[] f4 = new byte[f4Len];
            int maxPow2 = 1 << BitOperations.Log2((uint)segCount);
            BinaryPrimitives.WriteUInt16BigEndian(f4.AsSpan(0, 2), 4);
            BinaryPrimitives.WriteUInt16BigEndian(f4.AsSpan(2, 2), (ushort)f4Len);
            BinaryPrimitives.WriteUInt16BigEndian(f4.AsSpan(6, 2), (ushort)(segCount * 2));
            BinaryPrimitives.WriteUInt16BigEndian(f4.AsSpan(8, 2), (ushort)(maxPow2 * 2));
            BinaryPrimitives.WriteUInt16BigEndian(f4.AsSpan(10, 2), (ushort)BitOperations.Log2((uint)maxPow2));
            BinaryPrimitives.WriteUInt16BigEndian(f4.AsSpan(12, 2), (ushort)(segCount * 2 - maxPow2 * 2));

            int endOff = 14;
            int startOff = endOff + segCount * 2 + 2;
            int deltaOff = startOff + segCount * 2;
            int rangeOff = deltaOff + segCount * 2;
            int glyphArrOff = rangeOff + segCount * 2;

            for (int s = 0; s < segCount; s++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(f4.AsSpan(endOff + s * 2, 2), f4Segments[s].End);
                BinaryPrimitives.WriteUInt16BigEndian(f4.AsSpan(startOff + s * 2, 2), f4Segments[s].Start);
                BinaryPrimitives.WriteInt16BigEndian(f4.AsSpan(deltaOff + s * 2, 2), f4Segments[s].Delta);
                BinaryPrimitives.WriteUInt16BigEndian(f4.AsSpan(rangeOff + s * 2, 2), idRangeOffsets[s]);
            }
            for (int g = 0; g < glyphIdArray.Count; g++)
                BinaryPrimitives.WriteUInt16BigEndian(f4.AsSpan(glyphArrOff + g * 2, 2), glyphIdArray[g]);

            // Build Format 12
            var groups = new List<(uint Start, uint End, uint StartGid)>();
            int k = 0;
            while (k < all.Count)
            {
                uint sc = (uint)all[k].Key;
                uint sg = all[k].Value;
                uint ec = sc;
                uint eg = sg;
                while (k + 1 < all.Count && (uint)all[k + 1].Key == ec + 1 && all[k + 1].Value == eg + 1)
                {
                    k++;
                    ec = (uint)all[k].Key;
                    eg = all[k].Value;
                }
                groups.Add((sc, ec, sg));
                k++;
            }

            byte[] f12 = new byte[16 + groups.Count * 12];
            BinaryPrimitives.WriteUInt16BigEndian(f12.AsSpan(0, 2), 12);
            BinaryPrimitives.WriteUInt32BigEndian(f12.AsSpan(4, 4), (uint)f12.Length);
            BinaryPrimitives.WriteUInt32BigEndian(f12.AsSpan(12, 4), (uint)groups.Count);
            for (int g = 0; g < groups.Count; g++)
            {
                int pos = 16 + g * 12;
                BinaryPrimitives.WriteUInt32BigEndian(f12.AsSpan(pos, 4), groups[g].Start);
                BinaryPrimitives.WriteUInt32BigEndian(f12.AsSpan(pos + 4, 4), groups[g].End);
                BinaryPrimitives.WriteUInt32BigEndian(f12.AsSpan(pos + 8, 4), groups[g].StartGid);
            }

            int headerLen = 4 + 2 * 8;
            byte[] cmap = new byte[headerLen + f4.Length + f12.Length];
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(0, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2, 2), 2);

            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4, 2), 3);
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6, 2), 1);
            BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8, 4), (uint)headerLen);

            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(12, 2), 3);
            BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(14, 2), 10);
            BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(16, 4), (uint)(headerLen + f4.Length));

            f4.CopyTo(cmap.AsSpan(headerLen));
            f12.CopyTo(cmap.AsSpan(headerLen + f4.Length));
            return cmap;
        }

        private static byte[] AssembleSfnt(Dictionary<string, byte[]> tables)
        {
            var tags = tables.Keys.OrderBy(t => t, StringComparer.Ordinal).ToList();
            int n = tags.Count;
            int maxPow2 = 1 << BitOperations.Log2((uint)n);
            int headerLen = 12 + n * 16;
            int totalLen = headerLen + tags.Sum(t => (tables[t].Length + 3) & ~3);

            byte[] output = new byte[totalLen];
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0, 4), 0x00010000u);
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(4, 2), (ushort)n);
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(6, 2), (ushort)(maxPow2 * 16));
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(8, 2), (ushort)BitOperations.Log2((uint)maxPow2));
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(10, 2), (ushort)(n * 16 - maxPow2 * 16));

            int cursor = headerLen;
            int headOffset = -1;
            for (int i = 0; i < n; i++)
            {
                string tag = tags[i];
                byte[] data = tables[tag];
                if (tag == "head")
                {
                    headOffset = cursor;
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), 0u);
                }
                uint checksum = TrueTypeSubsetter.ComputeSfntChecksum(data);
                int dirPos = 12 + i * 16;
                Encoding.ASCII.GetBytes(tag, output.AsSpan(dirPos, 4));
                BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(dirPos + 4, 4), checksum);
                BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(dirPos + 8, 4), (uint)cursor);
                BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(dirPos + 12, 4), (uint)data.Length);

                data.CopyTo(output.AsSpan(cursor));
                cursor += (data.Length + 3) & ~3;
            }

            uint totalChecksum = TrueTypeSubsetter.ComputeSfntChecksum(output);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(headOffset + 8, 4), unchecked(0xB1B0AFBAu - totalChecksum));
            return output;
        }
    }
}
