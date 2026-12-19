using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PdfX.Core.Document;
using PdfX.Core.Syntax;
using PdfX.Core.Text;

namespace PdfX.Core.Redaction;

public readonly record struct RedactionBox(int PageIndex, double X, double Y, double Width, double Height);

public sealed class RedactionOptions
{
    public List<string> Patterns { get; set; } = [];
    public List<RedactionBox> Regions { get; set; } = [];
    public bool ScrubMetadata { get; set; } = true;
    public string ReplacementLabel { get; set; } = "[REDACTED]";
    public bool DrawBlackoutBar { get; set; } = true;
    public bool ScrubAnnotations { get; set; } = false;
    public bool ScrubFormFields { get; set; } = false;
    public bool ScrubOutlines { get; set; } = false;
    public bool ScrubPagePieceInfo { get; set; } = false;
    public bool ApplyRedactAnnotations { get; set; } = false;
}

public sealed class RedactionReport
{
    public int PagesScanned { get; set; }
    public int TextRunsRemoved { get; set; }
    public int SubRunsSplit { get; set; }
    public int RegionsExcised { get; set; }
    public int AnnotationsScrubbed { get; set; }
    public int FormFieldsScrubbed { get; set; }
    public int OutlinesScrubbed { get; set; }
    public int PagePieceInfosScrubbed { get; set; }
    public int RedactAnnotationsApplied { get; set; }
    public List<string> MatchedSamples { get; } = [];
}

public sealed class FakeRedactionFinding
{
    public int PageIndex { get; init; }
    public string LeakedText { get; init; } = "";
    public double[] TextRect { get; init; } = [0, 0, 0, 0];
    public double[] CoverRect { get; init; } = [0, 0, 0, 0];
    public string Reason { get; init; } = "Opaque dark rectangle covers surviving text bytes in content stream.";
}

public sealed class FakeRedactionAuditReport
{
    public int PagesScanned { get; set; }
    public int DarkRectanglesInspected { get; set; }
    public bool HasVulnerabilities => Findings.Count > 0;
    public List<FakeRedactionFinding> Findings { get; } = [];
    public List<int> PagesWithImages { get; } = [];
    public List<string> Warnings { get; } = [];
}

/// <summary>
/// True permanent PDF content-stream PII redactor AND fake-redaction (covered-text) security auditor.
/// Supports glyph/sub-run-boundary text excision (preserving exact original raw glyph bytes for simple
/// and Type0/CID fonts), non-body surface scrubbing (annotations, AcroForm values, bookmarks, page
/// <c>/PieceInfo</c>), and ISO 32000-2 §12.5.6.23 <c>/Subtype /Redact</c> annotation application.
/// </summary>
public static class PdfRedactor
{
    private const int MaxFormRecursionDepth = 16;
    private const double OverlapEpsilon = 1e-4;
    private const double AuditOverlapTolerance = 0.5;

    private static readonly string[] AnnotationTextKeys = ["Contents", "T", "Subj", "RC", "NM"];
    private static readonly string[] FormFieldTextKeys = ["V", "DV", "TU"];

    private readonly record struct RegionTarget(RedactionBox Box, string? FillColorOps);

    private readonly record struct TrackedGlyph(
        byte[] RawBytes,
        uint Code,
        int ByteLength,
        string Unicode,
        int CharStart,
        int CharLength,
        double StartOffset,
        double Advance,
        double DevX,
        double DevY,
        double DevW,
        double DevH,
        double PrecedingKerning,
        bool FromHexString);

    private sealed class TrackedRun
    {
        public string Text { get; init; } = "";
        public double X { get; init; }
        public double Y { get; init; }
        public double Width { get; init; }
        public double Height { get; init; }
        public List<TrackedGlyph> Glyphs { get; init; } = [];
        public double TrailingKerning { get; init; }
    }

    /// <summary>
    /// Audits a PDF for "fake redactions"—opaque dark/black rectangles painted over surviving text operators
    /// that can still be extracted or copied from the underlying PDF byte stream.
    /// Uses glyph-level bounding boxes so legitimate sub-run <c>TJ</c> displacement gaps do not cause false positives.
    /// Also flags pages containing Image XObjects whose pixel content cannot be text-audited.
    /// </summary>
    public static FakeRedactionAuditReport AuditFakeRedactions(PdfDocument doc)
    {
        var report = new FakeRedactionAuditReport { PagesScanned = doc.PageCount };

        for (int pageIdx = 0; pageIdx < doc.PageCount; pageIdx++)
        {
            var interpreted = PdfTextInterpreter.InterpretPage(doc, pageIdx);
            report.DarkRectanglesInspected += interpreted.DarkRects.Count;

            if (interpreted.ImageXObjectCount > 0)
            {
                report.PagesWithImages.Add(pageIdx);
                report.Warnings.Add(
                    $"Page {pageIdx + 1} contains {interpreted.ImageXObjectCount} image XObject(s) whose content cannot be text-audited.");
            }

            if (interpreted.DarkRects.Count == 0)
                continue;

            var glyphRuns = CollectPageGlyphRuns(doc, pageIdx);

            foreach (var box in interpreted.DarkRects)
            {
                foreach (var run in glyphRuns)
                {
                    if (string.IsNullOrWhiteSpace(run.Text)) continue;
                    // Ignore legitimate placeholder markers emitted by true redactors
                    if (run.Text.Equals("[REDACTED]", StringComparison.OrdinalIgnoreCase)
                        || run.Text.Equals("REDACTED", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!RectsOverlapWithTolerance(run.X, run.Y, run.Width, run.Height, box.X, box.Y, box.Width, box.Height, AuditOverlapTolerance))
                        continue;

                    int totalNonWs = 0;
                    int leakedNonWs = 0;
                    double minX = double.PositiveInfinity;
                    double minY = double.PositiveInfinity;
                    double maxX = double.NegativeInfinity;
                    double maxY = double.NegativeInfinity;
                    var leakedSb = new StringBuilder();

                    for (int i = 0; i < run.Glyphs.Count; i++)
                    {
                        var g = run.Glyphs[i];
                        bool isNonWs = !string.IsNullOrWhiteSpace(g.Unicode);
                        if (isNonWs) totalNonWs++;

                        if (isNonWs && RectsOverlapWithTolerance(g.DevX, g.DevY, g.DevW, g.DevH, box.X, box.Y, box.Width, box.Height, AuditOverlapTolerance))
                        {
                            leakedNonWs++;
                            leakedSb.Append(g.Unicode);
                            if (g.DevX < minX) minX = g.DevX;
                            if (g.DevY < minY) minY = g.DevY;
                            if (g.DevX + g.DevW > maxX) maxX = g.DevX + g.DevW;
                            if (g.DevY + g.DevH > maxY) maxY = g.DevY + g.DevH;
                        }
                    }

                    if (leakedNonWs == 0)
                        continue;

                    string leakedText = leakedNonWs == totalNonWs ? run.Text : leakedSb.ToString().Trim();
                    double tx = leakedNonWs == totalNonWs ? run.X : minX;
                    double ty = leakedNonWs == totalNonWs ? run.Y : minY;
                    double tw = leakedNonWs == totalNonWs ? run.Width : Math.Max(0, maxX - minX);
                    double th = leakedNonWs == totalNonWs ? run.Height : Math.Max(0, maxY - minY);

                    report.Findings.Add(new FakeRedactionFinding
                    {
                        PageIndex = pageIdx,
                        LeakedText = leakedText,
                        TextRect = [Math.Round(tx, 2), Math.Round(ty, 2), Math.Round(tw, 2), Math.Round(th, 2)],
                        CoverRect = [Math.Round(box.X, 2), Math.Round(box.Y, 2), Math.Round(box.Width, 2), Math.Round(box.Height, 2)],
                        Reason = $"Dark fill box overlaps surviving text \"{leakedText}\" still present in PDF stream."
                    });
                }
            }
        }

        return report;
    }

    public static RedactionReport Redact(PdfDocument doc, RedactionOptions options)
    {
        var report = new RedactionReport { PagesScanned = doc.PageCount };
        var compiledRegexes = options.Patterns
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .ToList();

        string replacement = string.IsNullOrEmpty(options.ReplacementLabel) ? "" : options.ReplacementLabel;
        var pageRefs = doc.GetPageRefs();
        var fontCache = new Dictionary<PdfDictionary, Dictionary<string, PdfFontInfo>>();

        for (int pageIdx = 0; pageIdx < pageRefs.Count; pageIdx++)
        {
            var pageRef = pageRefs[pageIdx];
            var pageDict = doc.Resolve(pageRef) as PdfDictionary;

            var pageRegions = new List<RegionTarget>();
            foreach (var r in options.Regions)
            {
                if (r.PageIndex == pageIdx)
                    pageRegions.Add(new RegionTarget(r, FillColorOps: null));
            }

            if (options.ApplyRedactAnnotations && pageDict is not null)
                ExtractAndRemoveRedactAnnotations(doc, pageIdx, pageRef, pageDict, pageRegions, report);

            byte[] raw = doc.GetPageContentBytes(pageIdx);
            if (raw.Length > 0 || pageRegions.Count > 0)
            {
                var resources = PdfTextInterpreter.ResolvePageResources(doc, pageDict);
                var state = PdfTextInterpreter.GraphicsState.CreateDefault();
                var blackouts = new StringBuilder();
                var samples = new List<string>();
                var visitedForms = new HashSet<int>();
                var existingDarkRects = (raw.Length > 0 && (compiledRegexes.Count > 0 || pageRegions.Count > 0))
                    ? PdfTextInterpreter.InterpretPage(doc, pageIdx).DarkRects
                    : [];

                var (rewritten, removedCount, subRunsSplit) = ProcessContentStream(
                    doc,
                    pageIdx,
                    raw,
                    resources,
                    ref state,
                    compiledRegexes,
                    pageRegions,
                    existingDarkRects,
                    options,
                    blackouts,
                    samples,
                    visitedForms,
                    fontCache,
                    depth: 0);

                foreach (var reg in pageRegions)
                {
                    if (reg.FillColorOps is not null)
                    {
                        if (reg.FillColorOps.Length > 0 && options.DrawBlackoutBar)
                            AppendFilledBox(blackouts, reg.FillColorOps, reg.Box.X, reg.Box.Y, reg.Box.Width, reg.Box.Height);
                    }
                    else if (options.DrawBlackoutBar)
                    {
                        AppendBlackoutBox(blackouts, reg.Box.X, reg.Box.Y, reg.Box.Width, reg.Box.Height);
                    }
                }

                report.TextRunsRemoved += removedCount;
                report.SubRunsSplit += subRunsSplit;
                report.RegionsExcised += pageRegions.Count;
                foreach (var s in samples)
                {
                    if (report.MatchedSamples.Count < 25)
                        report.MatchedSamples.Add(s);
                }

                if (removedCount > 0 || pageRegions.Count > 0)
                {
                    byte[] finalBytes;
                    if (blackouts.Length > 0)
                    {
                        var prefix = Encoding.Latin1.GetBytes("q\n");
                        var suffix = Encoding.Latin1.GetBytes("\nQ\n" + blackouts);
                        finalBytes = CombineBytes(prefix, rewritten, suffix);
                    }
                    else
                    {
                        finalBytes = rewritten;
                    }
                    doc.SetPageContentBytes(pageIdx, finalBytes, compress: true);
                }
            }

            if (options.ScrubPagePieceInfo && pageDict is not null && pageDict.Remove("PieceInfo"))
            {
                report.PagePieceInfosScrubbed++;
                doc.MarkDirty(pageRef);
            }
        }

        if (options.ScrubAnnotations && compiledRegexes.Count > 0)
            ScrubAnnotationsSurface(doc, pageRefs, compiledRegexes, replacement, report);

        if (options.ScrubFormFields && compiledRegexes.Count > 0)
            ScrubFormFieldsSurface(doc, compiledRegexes, replacement, report);

        if (options.ScrubOutlines && compiledRegexes.Count > 0)
            ScrubOutlinesSurface(doc, compiledRegexes, replacement, report);

        if (options.ScrubMetadata)
            doc.ScrubMetadata();

        return report;
    }

    private static (byte[] Rewritten, int RemovedCount, int SubRunsSplit) ProcessContentStream(
        PdfDocument doc,
        int pageIndex,
        byte[] raw,
        PdfDictionary? resources,
        ref PdfTextInterpreter.GraphicsState state,
        List<Regex> patterns,
        List<RegionTarget> regions,
        List<PdfFilledRect> existingDarkRects,
        RedactionOptions options,
        StringBuilder blackouts,
        List<string> samples,
        HashSet<int> visitedForms,
        Dictionary<PdfDictionary, Dictionary<string, PdfFontInfo>> fontCache,
        int depth)
    {
        var span = raw.AsSpan();
        var lexer = new PdfLexer(span, 0);
        var operands = new List<(PdfToken Token, byte[] RawBytes)>(16);
        var tokenBuf = new List<PdfToken>(16);
        var glyphBuf = new List<DecodedGlyph>(64);
        var stateStack = new Stack<PdfTextInterpreter.GraphicsState>();
        var output = new StringBuilder(raw.Length);

        Matrix2D tm = Matrix2D.Identity;
        Matrix2D tlm = Matrix2D.Identity;
        int removedCount = 0;
        int subRunsSplit = 0;
        PdfName? cachedHelveticaName = null;

        while (!lexer.IsAtEnd)
        {
            var tok = lexer.NextToken();
            if (tok.Kind == PdfTokenKind.Eof) break;

            if (tok.Kind != PdfTokenKind.Keyword)
            {
                operands.Add((tok, tok.Slice(span).ToArray()));
                continue;
            }

            var opSpan = tok.Slice(span);
            if (opSpan.SequenceEqual("BI"u8))
            {
                int biStart = tok.Start;
                SkipInlineImage(ref lexer, span);
                output.Append(Encoding.Latin1.GetString(span.Slice(biStart, lexer.Position - biStart)));
                output.AppendLine();
                operands.Clear();
                continue;
            }

            string op = Encoding.ASCII.GetString(opSpan);

            switch (op)
            {
                case "q":
                    stateStack.Push(state);
                    EmitOperation(output, operands, op);
                    break;

                case "Q":
                    if (stateStack.Count > 0)
                        state = stateStack.Pop();
                    EmitOperation(output, operands, op);
                    break;

                case "cm":
                    if (operands.Count >= 6)
                    {
                        var m = new Matrix2D(
                            PdfLexer.ParseDouble(operands[^6].RawBytes),
                            PdfLexer.ParseDouble(operands[^5].RawBytes),
                            PdfLexer.ParseDouble(operands[^4].RawBytes),
                            PdfLexer.ParseDouble(operands[^3].RawBytes),
                            PdfLexer.ParseDouble(operands[^2].RawBytes),
                            PdfLexer.ParseDouble(operands[^1].RawBytes));
                        state.Ctm = m.Multiply(state.Ctm);
                    }
                    EmitOperation(output, operands, op);
                    break;

                case "BT":
                    tm = Matrix2D.Identity;
                    tlm = Matrix2D.Identity;
                    EmitOperation(output, operands, op);
                    break;

                case "Tf":
                    if (operands.Count >= 2)
                    {
                        string fontName = PdfLexer.DecodeName(operands[^2].RawBytes);
                        state.FontSize = PdfLexer.ParseDouble(operands[^1].RawBytes);
                        state.Font = PdfTextInterpreter.ResolveFont(doc, resources, fontName, fontCache);
                    }
                    EmitOperation(output, operands, op);
                    break;

                case "Tc":
                    if (operands.Count >= 1)
                        state.CharSpacing = PdfLexer.ParseDouble(operands[^1].RawBytes);
                    EmitOperation(output, operands, op);
                    break;

                case "Tw":
                    if (operands.Count >= 1)
                        state.WordSpacing = PdfLexer.ParseDouble(operands[^1].RawBytes);
                    EmitOperation(output, operands, op);
                    break;

                case "Tz":
                    if (operands.Count >= 1)
                        state.HorizontalScaling = PdfLexer.ParseDouble(operands[^1].RawBytes) / 100.0;
                    EmitOperation(output, operands, op);
                    break;

                case "TL":
                    if (operands.Count >= 1)
                        state.Leading = PdfLexer.ParseDouble(operands[^1].RawBytes);
                    EmitOperation(output, operands, op);
                    break;

                case "Ts":
                    if (operands.Count >= 1)
                        state.Rise = PdfLexer.ParseDouble(operands[^1].RawBytes);
                    EmitOperation(output, operands, op);
                    break;

                case "Tm":
                    if (operands.Count >= 6)
                    {
                        tlm = new Matrix2D(
                            PdfLexer.ParseDouble(operands[^6].RawBytes),
                            PdfLexer.ParseDouble(operands[^5].RawBytes),
                            PdfLexer.ParseDouble(operands[^4].RawBytes),
                            PdfLexer.ParseDouble(operands[^3].RawBytes),
                            PdfLexer.ParseDouble(operands[^2].RawBytes),
                            PdfLexer.ParseDouble(operands[^1].RawBytes));
                        tm = tlm;
                    }
                    EmitOperation(output, operands, op);
                    break;

                case "Td":
                    if (operands.Count >= 2)
                    {
                        double tx = PdfLexer.ParseDouble(operands[^2].RawBytes);
                        double ty = PdfLexer.ParseDouble(operands[^1].RawBytes);
                        tlm = Matrix2D.CreateTranslation(tx, ty).Multiply(tlm);
                        tm = tlm;
                    }
                    EmitOperation(output, operands, op);
                    break;

                case "TD":
                    if (operands.Count >= 2)
                    {
                        double tx = PdfLexer.ParseDouble(operands[^2].RawBytes);
                        double ty = PdfLexer.ParseDouble(operands[^1].RawBytes);
                        state.Leading = -ty;
                        tlm = Matrix2D.CreateTranslation(tx, ty).Multiply(tlm);
                        tm = tlm;
                    }
                    EmitOperation(output, operands, op);
                    break;

                case "T*":
                    tlm = Matrix2D.CreateTranslation(0, -state.Leading).Multiply(tlm);
                    tm = tlm;
                    EmitOperation(output, operands, op);
                    break;

                case "Tj":
                case "'":
                case "\"":
                {
                    if (op == "'")
                    {
                        tlm = Matrix2D.CreateTranslation(0, -state.Leading).Multiply(tlm);
                        tm = tlm;
                    }
                    else if (op == "\"" && operands.Count >= 3)
                    {
                        state.WordSpacing = PdfLexer.ParseDouble(operands[^3].RawBytes);
                        state.CharSpacing = PdfLexer.ParseDouble(operands[^2].RawBytes);
                        tlm = Matrix2D.CreateTranslation(0, -state.Leading).Multiply(tlm);
                        tm = tlm;
                    }

                    TrackedRun? run = operands.Count >= 1
                        ? InterpretShowStringGlyphs(operands[^1].Token, span, ref state, ref tm, glyphBuf)
                        : null;

                    if (run is not null)
                    {
                        HandleTrackedRunRedaction(
                            doc, pageIndex, depth, op, operands, run, state,
                            patterns, regions, existingDarkRects, options,
                            blackouts, samples, output,
                            ref removedCount, ref subRunsSplit, ref cachedHelveticaName);
                    }
                    else
                    {
                        EmitOperation(output, operands, op);
                    }
                    break;
                }

                case "TJ":
                {
                    tokenBuf.Clear();
                    for (int i = 0; i < operands.Count; i++)
                        tokenBuf.Add(operands[i].Token);

                    TrackedRun? run = InterpretShowArrayGlyphs(tokenBuf, span, ref state, ref tm, glyphBuf);

                    if (run is not null)
                    {
                        HandleTrackedRunRedaction(
                            doc, pageIndex, depth, op, operands, run, state,
                            patterns, regions, existingDarkRects, options,
                            blackouts, samples, output,
                            ref removedCount, ref subRunsSplit, ref cachedHelveticaName);
                    }
                    else
                    {
                        EmitOperation(output, operands, op);
                    }
                    break;
                }

                case "Do":
                {
                    if (operands.Count >= 1 && resources is not null && depth < MaxFormRecursionDepth)
                    {
                        string xobjName = PdfLexer.DecodeName(operands[^1].RawBytes);
                        var (formRemoved, formSplit) = TryRedactFormXObject(
                            doc, pageIndex, resources, xobjName, state,
                            patterns, regions, existingDarkRects, options, blackouts, samples,
                            visitedForms, fontCache, depth);
                        removedCount += formRemoved;
                        subRunsSplit += formSplit;
                    }
                    EmitOperation(output, operands, op);
                    break;
                }

                default:
                    EmitOperation(output, operands, op);
                    break;
            }

            operands.Clear();
        }

        return (Encoding.Latin1.GetBytes(output.ToString()), removedCount, subRunsSplit);
    }

    private static void HandleTrackedRunRedaction(
        PdfDocument doc,
        int pageIndex,
        int depth,
        string op,
        List<(PdfToken Token, byte[] RawBytes)> operands,
        TrackedRun run,
        PdfTextInterpreter.GraphicsState state,
        List<Regex> patterns,
        List<RegionTarget> regions,
        List<PdfFilledRect> existingDarkRects,
        RedactionOptions options,
        StringBuilder blackouts,
        List<string> samples,
        StringBuilder output,
        ref int removedCount,
        ref int subRunsSplit,
        ref PdfName? cachedHelveticaName)
    {
        int n = run.Glyphs.Count;
        if (n == 0)
        {
            EmitOperation(output, operands, op);
            return;
        }

        var redacted = new bool[n];
        var patternMatched = new bool[n];
        bool anyRedacted = false;
        bool anyPatternMatch = false;

        // 1. Mark glyphs overlapping any regex match span [mStart, mEnd)
        if (!string.IsNullOrEmpty(run.Text) && patterns.Count > 0)
        {
            foreach (var rx in patterns)
            {
                foreach (Match m in rx.Matches(run.Text))
                {
                    if (m.Length == 0) continue;
                    int mStart = m.Index;
                    int mEnd = m.Index + m.Length;
                    bool hitAny = false;
                    for (int i = 0; i < n; i++)
                    {
                        var g = run.Glyphs[i];
                        if (g.CharLength > 0 && g.CharStart < mEnd && g.CharStart + g.CharLength > mStart)
                        {
                            redacted[i] = true;
                            patternMatched[i] = true;
                            anyRedacted = true;
                            anyPatternMatch = true;
                            hitAny = true;
                        }
                    }
                    if (hitAny && samples.Count < 25)
                        samples.Add(m.Value);
                }
            }
        }

        // 2. Mark glyphs intersecting any RedactionBox region
        if (regions.Count > 0)
        {
            var regionSample = !anyPatternMatch && samples.Count < 25 ? new StringBuilder() : null;
            for (int i = 0; i < n; i++)
            {
                var g = run.Glyphs[i];
                for (int r = 0; r < regions.Count; r++)
                {
                    var box = regions[r].Box;
                    if (RectsOverlapStrict(g.DevX, g.DevY, g.DevW, g.DevH, box.X, box.Y, box.Width, box.Height))
                    {
                        redacted[i] = true;
                        anyRedacted = true;
                        regionSample?.Append(g.Unicode);
                        break;
                    }
                }
            }
            if (regionSample is { Length: > 0 } && samples.Count < 25)
                samples.Add(regionSample.ToString());
        }

        if (!anyRedacted)
        {
            EmitOperation(output, operands, op);
            return;
        }

        // 3. When remediating a run that already matched PII/region AND sits under a pre-existing
        //    opaque dark rectangle (fake redaction), also excise sibling glyphs of this matched run
        //    trapped under that dark rectangle so no covered text remains orphaned underneath it.
        if (existingDarkRects.Count > 0)
        {
            for (int i = 0; i < n; i++)
            {
                if (redacted[i]) continue;
                var g = run.Glyphs[i];
                for (int d = 0; d < existingDarkRects.Count; d++)
                {
                    var dr = existingDarkRects[d];
                    if (RectsOverlapWithTolerance(g.DevX, g.DevY, g.DevW, g.DevH, dr.X, dr.Y, dr.Width, dr.Height, AuditOverlapTolerance))
                    {
                        redacted[i] = true;
                        patternMatched[i] = true;
                        break;
                    }
                }
            }
        }

        int redactedCount = 0;
        for (int i = 0; i < n; i++)
        {
            if (redacted[i]) redactedCount++;
        }

        // Preserve line advance / spacing semantics for ' and " before emitting replacement or split TJ
        if (op == "'")
            output.AppendLine("T*");
        else if (op == "\"" && operands.Count >= 3)
            output.AppendLine($"{Encoding.Latin1.GetString(operands[^3].RawBytes)} Tw {Encoding.Latin1.GetString(operands[^2].RawBytes)} Tc T*");

        if (redactedCount == n)
        {
            // Full-run excision
            removedCount++;
            if (options.DrawBlackoutBar && anyPatternMatch)
                AppendBlackoutBox(blackouts, run.X - 1, run.Y - 2, run.Width + 2, run.Height + 4);

            EmitRedactedReplacement(doc, pageIndex, depth, state, options, output, ref cachedHelveticaName);
            return;
        }

        // Sub-run / glyph-boundary split
        removedCount++;
        subRunsSplit++;

        // Draw tight blackout bar(s) covering ONLY the excised glyph span(s)
        if (options.DrawBlackoutBar)
        {
            int idx = 0;
            while (idx < n)
            {
                if (!redacted[idx])
                {
                    idx++;
                    continue;
                }

                int spanStart = idx;
                bool spanHasPattern = false;
                double minX = double.PositiveInfinity;
                double minY = double.PositiveInfinity;
                double maxX = double.NegativeInfinity;
                double maxY = double.NegativeInfinity;

                while (idx < n && redacted[idx])
                {
                    var g = run.Glyphs[idx];
                    if (patternMatched[idx]) spanHasPattern = true;
                    if (g.DevX < minX) minX = g.DevX;
                    if (g.DevY < minY) minY = g.DevY;
                    if (g.DevX + g.DevW > maxX) maxX = g.DevX + g.DevW;
                    if (g.DevY + g.DevH > maxY) maxY = g.DevY + g.DevH;
                    idx++;
                }

                if (spanHasPattern && maxX > minX && maxY > minY)
                    AppendBlackoutBox(blackouts, minX, minY - 1, maxX - minX, (maxY - minY) + 2);
            }
        }

        EmitSplitRun(doc, pageIndex, depth, run, redacted, state, options, output, ref cachedHelveticaName);
    }

    private static void EmitSplitRun(
        PdfDocument doc,
        int pageIndex,
        int depth,
        TrackedRun run,
        bool[] redacted,
        PdfTextInterpreter.GraphicsState state,
        RedactionOptions options,
        StringBuilder output,
        ref PdfName? cachedHelveticaName)
    {
        bool emitInlineLabel = !string.IsNullOrEmpty(options.ReplacementLabel)
            && (!state.Font.IsComposite || depth == 0);

        if (!emitInlineLabel)
        {
            EmitSingleSplitTjArray(run, redacted, state, output);
            return;
        }

        // Emit preserved glyph runs as clean TJ arrays with original raw bytes & kerning,
        // emit safe ReplacementLabel for each excised gap, and apply the exact residual TJ displacement
        // so any subsequent preserved suffix stays at its exact original horizontal position.
        int n = run.Glyphs.Count;
        double pendingAdj = 0.0;
        var tjItems = new List<string>(16);
        var curBytes = new List<byte>(64);
        bool curPreferHex = state.Font.IsComposite;

        void FlushBytes()
        {
            if (curBytes.Count == 0) return;
            tjItems.Add(FormatPdfStringBytes(curBytes, state.Font.IsComposite || curPreferHex));
            curBytes.Clear();
        }

        void FlushAdj()
        {
            if (Math.Abs(pendingAdj) > 1e-4)
            {
                tjItems.Add(F(pendingAdj));
                pendingAdj = 0.0;
            }
        }

        void FlushTjOp()
        {
            FlushBytes();
            FlushAdj();
            if (tjItems.Count > 0)
            {
                output.Append('[');
                for (int k = 0; k < tjItems.Count; k++)
                {
                    if (k > 0) output.Append(' ');
                    output.Append(tjItems[k]);
                }
                output.AppendLine("] TJ");
                tjItems.Clear();
            }
        }

        int i = 0;
        while (i < n)
        {
            if (!redacted[i])
            {
                var g = run.Glyphs[i];
                if (Math.Abs(g.PrecedingKerning) > 1e-4)
                {
                    FlushBytes();
                    pendingAdj += g.PrecedingKerning;
                }
                if (Math.Abs(pendingAdj) > 1e-4)
                {
                    FlushBytes();
                    FlushAdj();
                }
                if (curBytes.Count == 0)
                    curPreferHex = state.Font.IsComposite || g.FromHexString;
                curBytes.AddRange(g.RawBytes);
                i++;
                continue;
            }

            // Contiguous excised gap [gapStart .. gapEnd]
            int gapStart = i;
            if (Math.Abs(run.Glyphs[gapStart].PrecedingKerning) > 1e-4)
            {
                FlushBytes();
                pendingAdj += run.Glyphs[gapStart].PrecedingKerning;
            }
            FlushTjOp();

            double gapAdvance = 0.0;
            while (i < n && redacted[i])
            {
                if (i > gapStart && Math.Abs(run.Glyphs[i].PrecedingKerning) > 1e-4)
                    gapAdvance += KerningToAdvance(run.Glyphs[i].PrecedingKerning, state);
                gapAdvance += run.Glyphs[i].Advance;
                i++;
            }

            // Emit ReplacementLabel safely (never emitting Latin1 under a Type0/CID font)
            EmitRedactedReplacement(doc, pageIndex, depth, state, options, output, ref cachedHelveticaName);
            double labelAdvance = MeasureReplacementLabelAdvance(options.ReplacementLabel, state, useHelveticaFallback: state.Font.IsComposite);
            double remainingAdvance = gapAdvance - labelAdvance;
            double remainingAdj = AdvanceToTjAdjustment(remainingAdvance, state);
            if (Math.Abs(remainingAdj) > 1e-4)
                output.AppendLine($"[{F(remainingAdj)}] TJ");
        }

        if (Math.Abs(run.TrailingKerning) > 1e-4)
            pendingAdj += run.TrailingKerning;

        FlushTjOp();
    }

    private static void EmitSingleSplitTjArray(
        TrackedRun run,
        bool[] redacted,
        PdfTextInterpreter.GraphicsState state,
        StringBuilder output)
    {
        var tjItems = new List<string>(16);
        var curBytes = new List<byte>(64);
        bool curPreferHex = state.Font.IsComposite;
        double pendingAdj = 0.0;

        void FlushBytes()
        {
            if (curBytes.Count == 0) return;
            tjItems.Add(FormatPdfStringBytes(curBytes, state.Font.IsComposite || curPreferHex));
            curBytes.Clear();
        }

        void FlushAdj()
        {
            if (Math.Abs(pendingAdj) > 1e-4)
            {
                tjItems.Add(F(pendingAdj));
                pendingAdj = 0.0;
            }
        }

        for (int i = 0; i < run.Glyphs.Count; i++)
        {
            var g = run.Glyphs[i];
            if (redacted[i])
            {
                FlushBytes();
                pendingAdj += g.PrecedingKerning;
                pendingAdj += AdvanceToTjAdjustment(g.Advance, state);
            }
            else
            {
                if (Math.Abs(g.PrecedingKerning) > 1e-4)
                {
                    FlushBytes();
                    pendingAdj += g.PrecedingKerning;
                }
                if (Math.Abs(pendingAdj) > 1e-4)
                {
                    FlushBytes();
                    FlushAdj();
                }
                if (curBytes.Count == 0)
                    curPreferHex = state.Font.IsComposite || g.FromHexString;
                curBytes.AddRange(g.RawBytes);
            }
        }

        FlushBytes();
        if (Math.Abs(run.TrailingKerning) > 1e-4)
            pendingAdj += run.TrailingKerning;
        FlushAdj();

        if (tjItems.Count > 0)
        {
            output.Append('[');
            for (int k = 0; k < tjItems.Count; k++)
            {
                if (k > 0) output.Append(' ');
                output.Append(tjItems[k]);
            }
            output.AppendLine("] TJ");
        }
    }

    private static (int RemovedCount, int SubRunsSplit) TryRedactFormXObject(
        PdfDocument doc,
        int pageIndex,
        PdfDictionary parentResources,
        string xobjName,
        PdfTextInterpreter.GraphicsState currentState,
        List<Regex> patterns,
        List<RegionTarget> regions,
        List<PdfFilledRect> existingDarkRects,
        RedactionOptions options,
        StringBuilder blackouts,
        List<string> samples,
        HashSet<int> visitedForms,
        Dictionary<PdfDictionary, Dictionary<string, PdfFontInfo>> fontCache,
        int depth)
    {
        if (doc.Resolve(parentResources["XObject"]) is not PdfDictionary xobjects)
            return (0, 0);

        var rawEntry = xobjects[xobjName];
        if (rawEntry is null) return (0, 0);

        int? objNum = rawEntry is PdfIndirectRef ir ? ir.ObjectNumber : null;
        if (doc.Resolve(rawEntry) is not PdfStream xobjStream)
            return (0, 0);

        if (!string.Equals(xobjStream.Dictionary.GetName("Subtype"), "Form", StringComparison.Ordinal))
            return (0, 0);

        if (objNum.HasValue && !visitedForms.Add(objNum.Value))
            return (0, 0);

        try
        {
            byte[] formBytes = xobjStream.GetDecodedBytes();
            if (formBytes.Length == 0) return (0, 0);

            var formState = currentState;
            if (doc.Resolve(xobjStream.Dictionary["Matrix"]) is PdfArray matrixArr && matrixArr.Count >= 6)
            {
                var formMatrix = Matrix2D.FromArray(matrixArr.ToDoubleArray());
                formState.Ctm = formMatrix.Multiply(formState.Ctm);
            }

            var formResources = doc.Resolve(xobjStream.Dictionary["Resources"]) as PdfDictionary ?? parentResources;
            var (rewrittenForm, formRemoved, formSplit) = ProcessContentStream(
                doc, pageIndex, formBytes, formResources, ref formState,
                patterns, regions, existingDarkRects, options, blackouts, samples,
                visitedForms, fontCache, depth + 1);

            if (formRemoved > 0)
            {
                xobjStream.SetUncompressedBytes(rewrittenForm, compress: true);
                if (objNum.HasValue)
                    doc.MarkDirty(objNum.Value);
            }
            return (formRemoved, formSplit);
        }
        finally
        {
            if (objNum.HasValue)
                visitedForms.Remove(objNum.Value);
        }
    }

    // -------------------------------------------------------------------------
    // Glyph-level content stream interpretation (shared by Redact & Audit)
    // -------------------------------------------------------------------------

    private static List<TrackedRun> CollectPageGlyphRuns(PdfDocument doc, int pageIndex)
    {
        var runs = new List<TrackedRun>();
        var pageRefs = doc.GetPageRefs();
        if (pageIndex < 0 || pageIndex >= pageRefs.Count) return runs;

        var pageDict = doc.Resolve(pageRefs[pageIndex]) as PdfDictionary;
        if (pageDict is null) return runs;

        byte[] contentBytes = doc.GetPageContentBytes(pageIndex);
        if (contentBytes.Length == 0) return runs;

        var resources = PdfTextInterpreter.ResolvePageResources(doc, pageDict);
        var state = PdfTextInterpreter.GraphicsState.CreateDefault();
        var visitedForms = new HashSet<int>();
        var fontCache = new Dictionary<PdfDictionary, Dictionary<string, PdfFontInfo>>();

        CollectStreamGlyphRuns(doc, contentBytes, resources, ref state, runs, visitedForms, fontCache, depth: 0);
        return runs;
    }

    private static void CollectStreamGlyphRuns(
        PdfDocument doc,
        byte[] contentBytes,
        PdfDictionary? resources,
        ref PdfTextInterpreter.GraphicsState state,
        List<TrackedRun> runs,
        HashSet<int> visitedForms,
        Dictionary<PdfDictionary, Dictionary<string, PdfFontInfo>> fontCache,
        int depth)
    {
        var span = contentBytes.AsSpan();
        var lexer = new PdfLexer(span, 0);
        var operands = new List<PdfToken>(16);
        var glyphBuf = new List<DecodedGlyph>(64);
        var stateStack = new Stack<PdfTextInterpreter.GraphicsState>();

        Matrix2D tm = Matrix2D.Identity;
        Matrix2D tlm = Matrix2D.Identity;

        while (!lexer.IsAtEnd)
        {
            var tok = lexer.NextToken();
            if (tok.Kind == PdfTokenKind.Eof) break;

            if (tok.Kind != PdfTokenKind.Keyword)
            {
                operands.Add(tok);
                continue;
            }

            var opSpan = tok.Slice(span);
            if (opSpan.SequenceEqual("BI"u8))
            {
                SkipInlineImage(ref lexer, span);
                operands.Clear();
                continue;
            }

            string op = Encoding.ASCII.GetString(opSpan);
            switch (op)
            {
                case "q":
                    stateStack.Push(state);
                    break;

                case "Q":
                    if (stateStack.Count > 0) state = stateStack.Pop();
                    break;

                case "cm":
                    if (operands.Count >= 6)
                    {
                        var m = new Matrix2D(
                            PdfLexer.ParseDouble(operands[^6].Slice(span)),
                            PdfLexer.ParseDouble(operands[^5].Slice(span)),
                            PdfLexer.ParseDouble(operands[^4].Slice(span)),
                            PdfLexer.ParseDouble(operands[^3].Slice(span)),
                            PdfLexer.ParseDouble(operands[^2].Slice(span)),
                            PdfLexer.ParseDouble(operands[^1].Slice(span)));
                        state.Ctm = m.Multiply(state.Ctm);
                    }
                    break;

                case "BT":
                    tm = Matrix2D.Identity;
                    tlm = Matrix2D.Identity;
                    break;

                case "Tf":
                    if (operands.Count >= 2)
                    {
                        string fontName = PdfLexer.DecodeName(operands[^2].Slice(span));
                        state.FontSize = PdfLexer.ParseDouble(operands[^1].Slice(span));
                        state.Font = PdfTextInterpreter.ResolveFont(doc, resources, fontName, fontCache);
                    }
                    break;

                case "Tc":
                    if (operands.Count >= 1)
                        state.CharSpacing = PdfLexer.ParseDouble(operands[^1].Slice(span));
                    break;

                case "Tw":
                    if (operands.Count >= 1)
                        state.WordSpacing = PdfLexer.ParseDouble(operands[^1].Slice(span));
                    break;

                case "Tz":
                    if (operands.Count >= 1)
                        state.HorizontalScaling = PdfLexer.ParseDouble(operands[^1].Slice(span)) / 100.0;
                    break;

                case "TL":
                    if (operands.Count >= 1)
                        state.Leading = PdfLexer.ParseDouble(operands[^1].Slice(span));
                    break;

                case "Ts":
                    if (operands.Count >= 1)
                        state.Rise = PdfLexer.ParseDouble(operands[^1].Slice(span));
                    break;

                case "Td":
                    if (operands.Count >= 2)
                    {
                        double tx = PdfLexer.ParseDouble(operands[^2].Slice(span));
                        double ty = PdfLexer.ParseDouble(operands[^1].Slice(span));
                        tlm = Matrix2D.CreateTranslation(tx, ty).Multiply(tlm);
                        tm = tlm;
                    }
                    break;

                case "TD":
                    if (operands.Count >= 2)
                    {
                        double tx = PdfLexer.ParseDouble(operands[^2].Slice(span));
                        double ty = PdfLexer.ParseDouble(operands[^1].Slice(span));
                        state.Leading = -ty;
                        tlm = Matrix2D.CreateTranslation(tx, ty).Multiply(tlm);
                        tm = tlm;
                    }
                    break;

                case "Tm":
                    if (operands.Count >= 6)
                    {
                        tlm = new Matrix2D(
                            PdfLexer.ParseDouble(operands[^6].Slice(span)),
                            PdfLexer.ParseDouble(operands[^5].Slice(span)),
                            PdfLexer.ParseDouble(operands[^4].Slice(span)),
                            PdfLexer.ParseDouble(operands[^3].Slice(span)),
                            PdfLexer.ParseDouble(operands[^2].Slice(span)),
                            PdfLexer.ParseDouble(operands[^1].Slice(span)));
                        tm = tlm;
                    }
                    break;

                case "T*":
                    tlm = Matrix2D.CreateTranslation(0, -state.Leading).Multiply(tlm);
                    tm = tlm;
                    break;

                case "Tj":
                    if (operands.Count >= 1)
                    {
                        var run = InterpretShowStringGlyphs(operands[^1], span, ref state, ref tm, glyphBuf);
                        if (run is not null) runs.Add(run);
                    }
                    break;

                case "'":
                    tlm = Matrix2D.CreateTranslation(0, -state.Leading).Multiply(tlm);
                    tm = tlm;
                    if (operands.Count >= 1)
                    {
                        var run = InterpretShowStringGlyphs(operands[^1], span, ref state, ref tm, glyphBuf);
                        if (run is not null) runs.Add(run);
                    }
                    break;

                case "\"":
                    if (operands.Count >= 3)
                    {
                        state.WordSpacing = PdfLexer.ParseDouble(operands[^3].Slice(span));
                        state.CharSpacing = PdfLexer.ParseDouble(operands[^2].Slice(span));
                        tlm = Matrix2D.CreateTranslation(0, -state.Leading).Multiply(tlm);
                        tm = tlm;
                        var run = InterpretShowStringGlyphs(operands[^1], span, ref state, ref tm, glyphBuf);
                        if (run is not null) runs.Add(run);
                    }
                    break;

                case "TJ":
                    if (operands.Count > 0)
                    {
                        var run = InterpretShowArrayGlyphs(operands, span, ref state, ref tm, glyphBuf);
                        if (run is not null) runs.Add(run);
                    }
                    break;

                case "Do":
                    if (operands.Count >= 1 && resources is not null && depth < MaxFormRecursionDepth)
                    {
                        string xobjName = PdfLexer.DecodeName(operands[^1].Slice(span));
                        if (doc.Resolve(resources["XObject"]) is PdfDictionary xobjects
                            && xobjects[xobjName] is PdfObject rawEntry)
                        {
                            int? objNum = rawEntry is PdfIndirectRef ir ? ir.ObjectNumber : null;
                            if (doc.Resolve(rawEntry) is PdfStream xobjStream
                                && string.Equals(xobjStream.Dictionary.GetName("Subtype"), "Form", StringComparison.Ordinal)
                                && (!objNum.HasValue || visitedForms.Add(objNum.Value)))
                            {
                                try
                                {
                                    byte[] formBytes = xobjStream.GetDecodedBytes();
                                    if (formBytes.Length > 0)
                                    {
                                        var formState = state;
                                        if (doc.Resolve(xobjStream.Dictionary["Matrix"]) is PdfArray matrixArr && matrixArr.Count >= 6)
                                        {
                                            var formMatrix = Matrix2D.FromArray(matrixArr.ToDoubleArray());
                                            formState.Ctm = formMatrix.Multiply(formState.Ctm);
                                        }
                                        var formResources = doc.Resolve(xobjStream.Dictionary["Resources"]) as PdfDictionary ?? resources;
                                        CollectStreamGlyphRuns(doc, formBytes, formResources, ref formState, runs, visitedForms, fontCache, depth + 1);
                                    }
                                }
                                finally
                                {
                                    if (objNum.HasValue)
                                        visitedForms.Remove(objNum.Value);
                                }
                            }
                        }
                    }
                    break;
            }

            operands.Clear();
        }
    }

    private static TrackedRun? InterpretShowStringGlyphs(
        PdfToken stringToken,
        ReadOnlySpan<byte> streamSpan,
        ref PdfTextInterpreter.GraphicsState state,
        ref Matrix2D tm,
        List<DecodedGlyph> glyphBuf)
    {
        bool isHex = stringToken.Kind == PdfTokenKind.HexString;
        byte[] rawBytes = PdfTextInterpreter.DecodeStringToken(stringToken, streamSpan);
        if (rawBytes.Length == 0) return null;

        glyphBuf.Clear();
        string decodedText = state.Font.DecodeString(rawBytes, glyphBuf);
        if (glyphBuf.Count == 0) return null;

        Matrix2D startTm = tm;
        Matrix2D textToDevice = startTm.Multiply(state.Ctm);
        var tracked = new List<TrackedGlyph>(glyphBuf.Count);

        double cursor = 0.0;
        int bytePos = 0;
        int charPos = 0;

        for (int i = 0; i < glyphBuf.Count; i++)
        {
            var g = glyphBuf[i];
            int take = Math.Min(g.ByteLength, rawBytes.Length - bytePos);
            byte[] rawSlice = take > 0 ? rawBytes.AsSpan(bytePos, take).ToArray() : [];
            bytePos += take;

            double startOffset = cursor;
            double advance = ComputeGlyphAdvance(g, state);
            if (state.Font.IsVertical)
                tm = Matrix2D.CreateTranslation(0, advance).Multiply(tm);
            else
                tm = Matrix2D.CreateTranslation(advance, 0).Multiply(tm);

            var devBox = ComputeGlyphDeviceBox(startOffset, advance, textToDevice, state);
            tracked.Add(new TrackedGlyph(
                RawBytes: rawSlice,
                Code: g.Code,
                ByteLength: g.ByteLength,
                Unicode: g.Unicode,
                CharStart: charPos,
                CharLength: g.Unicode.Length,
                StartOffset: startOffset,
                Advance: advance,
                DevX: devBox.X,
                DevY: devBox.Y,
                DevW: devBox.Width,
                DevH: devBox.Height,
                PrecedingKerning: 0.0,
                FromHexString: isHex));

            cursor += advance;
            charPos += g.Unicode.Length;
        }

        var runBox = ComputeRunDeviceBox(cursor, textToDevice, state);
        return new TrackedRun
        {
            Text = decodedText,
            X = runBox.X,
            Y = runBox.Y,
            Width = runBox.Width,
            Height = runBox.Height,
            Glyphs = tracked,
            TrailingKerning = 0.0
        };
    }

    private static TrackedRun? InterpretShowArrayGlyphs(
        List<PdfToken> operands,
        ReadOnlySpan<byte> streamSpan,
        ref PdfTextInterpreter.GraphicsState state,
        ref Matrix2D tm,
        List<DecodedGlyph> glyphBuf)
    {
        Matrix2D startTm = tm;
        Matrix2D textToDevice = startTm.Multiply(state.Ctm);
        var sb = new StringBuilder();
        var tracked = new List<TrackedGlyph>(32);

        double cursor = 0.0;
        double pendingKerning = 0.0;
        int charPos = 0;

        for (int i = 0; i < operands.Count; i++)
        {
            var tok = operands[i];
            if (tok.Kind == PdfTokenKind.LiteralString || tok.Kind == PdfTokenKind.HexString)
            {
                bool isHex = tok.Kind == PdfTokenKind.HexString;
                byte[] rawBytes = PdfTextInterpreter.DecodeStringToken(tok, streamSpan);
                if (rawBytes.Length == 0) continue;

                glyphBuf.Clear();
                string part = state.Font.DecodeString(rawBytes, glyphBuf);
                sb.Append(part);

                int bytePos = 0;
                for (int k = 0; k < glyphBuf.Count; k++)
                {
                    var g = glyphBuf[k];
                    int take = Math.Min(g.ByteLength, rawBytes.Length - bytePos);
                    byte[] rawSlice = take > 0 ? rawBytes.AsSpan(bytePos, take).ToArray() : [];
                    bytePos += take;

                    double precKern = pendingKerning;
                    pendingKerning = 0.0;

                    double startOffset = cursor;
                    double advance = ComputeGlyphAdvance(g, state);
                    if (state.Font.IsVertical)
                        tm = Matrix2D.CreateTranslation(0, advance).Multiply(tm);
                    else
                        tm = Matrix2D.CreateTranslation(advance, 0).Multiply(tm);

                    var devBox = ComputeGlyphDeviceBox(startOffset, advance, textToDevice, state);
                    tracked.Add(new TrackedGlyph(
                        RawBytes: rawSlice,
                        Code: g.Code,
                        ByteLength: g.ByteLength,
                        Unicode: g.Unicode,
                        CharStart: charPos,
                        CharLength: g.Unicode.Length,
                        StartOffset: startOffset,
                        Advance: advance,
                        DevX: devBox.X,
                        DevY: devBox.Y,
                        DevW: devBox.Width,
                        DevH: devBox.Height,
                        PrecedingKerning: precKern,
                        FromHexString: isHex));

                    cursor += advance;
                    charPos += g.Unicode.Length;
                }
            }
            else if (tok.Kind == PdfTokenKind.Integer || tok.Kind == PdfTokenKind.Real)
            {
                double tj = PdfLexer.ParseDouble(tok.Slice(streamSpan));
                pendingKerning += tj;
                double delta = KerningToAdvance(tj, state);
                if (state.Font.IsVertical)
                    tm = Matrix2D.CreateTranslation(0, delta).Multiply(tm);
                else
                    tm = Matrix2D.CreateTranslation(delta, 0).Multiply(tm);
                cursor += delta;
            }
        }

        if (tracked.Count == 0)
            return null;

        var runBox = ComputeRunDeviceBox(cursor, textToDevice, state);
        return new TrackedRun
        {
            Text = sb.ToString(),
            X = runBox.X,
            Y = runBox.Y,
            Width = runBox.Width,
            Height = runBox.Height,
            Glyphs = tracked,
            TrailingKerning = pendingKerning
        };
    }

    // -------------------------------------------------------------------------
    // ISO 32000-2 §12.5.6.23 /Subtype /Redact annotation application
    // -------------------------------------------------------------------------

    private static void ExtractAndRemoveRedactAnnotations(
        PdfDocument doc,
        int pageIndex,
        PdfIndirectRef pageRef,
        PdfDictionary pageDict,
        List<RegionTarget> pageRegions,
        RedactionReport report)
    {
        if (doc.Resolve(pageDict["Annots"]) is not PdfArray annots || annots.Count == 0)
            return;

        bool modified = false;
        for (int i = annots.Items.Count - 1; i >= 0; i--)
        {
            if (doc.Resolve(annots.Items[i]) is not PdfDictionary annot)
                continue;

            if (!string.Equals(annot.GetName("Subtype"), "Redact", StringComparison.Ordinal))
                continue;

            string? fillColorOps = ParseInteriorColorOps(doc, annot);
            bool extractedAny = false;

            if (doc.Resolve(annot["QuadPoints"]) is PdfArray qpArr && qpArr.Count >= 8)
            {
                double[] qp = qpArr.ToDoubleArray();
                for (int q = 0; q + 7 < qp.Length; q += 8)
                {
                    double minX = Math.Min(Math.Min(qp[q], qp[q + 2]), Math.Min(qp[q + 4], qp[q + 6]));
                    double maxX = Math.Max(Math.Max(qp[q], qp[q + 2]), Math.Max(qp[q + 4], qp[q + 6]));
                    double minY = Math.Min(Math.Min(qp[q + 1], qp[q + 3]), Math.Min(qp[q + 5], qp[q + 7]));
                    double maxY = Math.Max(Math.Max(qp[q + 1], qp[q + 3]), Math.Max(qp[q + 5], qp[q + 7]));

                    if (maxX > minX && maxY > minY)
                    {
                        pageRegions.Add(new RegionTarget(
                            new RedactionBox(pageIndex, minX, minY, maxX - minX, maxY - minY),
                            fillColorOps));
                        extractedAny = true;
                    }
                }
            }

            if (!extractedAny && doc.Resolve(annot["Rect"]) is PdfArray rectArr && rectArr.Count >= 4)
            {
                double[] r = rectArr.ToDoubleArray();
                double minX = Math.Min(r[0], r[2]);
                double maxX = Math.Max(r[0], r[2]);
                double minY = Math.Min(r[1], r[3]);
                double maxY = Math.Max(r[1], r[3]);

                if (maxX > minX && maxY > minY)
                {
                    pageRegions.Add(new RegionTarget(
                        new RedactionBox(pageIndex, minX, minY, maxX - minX, maxY - minY),
                        fillColorOps));
                }
            }

            annots.Items.RemoveAt(i);
            report.RedactAnnotationsApplied++;
            modified = true;
        }

        if (modified)
        {
            doc.MarkDirty(pageRef);
            if (pageDict["Annots"] is PdfIndirectRef annotsRef)
                doc.MarkDirty(annotsRef);
        }
    }

    private static string? ParseInteriorColorOps(PdfDocument doc, PdfDictionary annot)
    {
        if (doc.Resolve(annot["IC"]) is not PdfArray icArr)
            return null;

        if (icArr.Count == 0)
            return ""; // Explicit transparent fill per ISO 32000-2 §12.5.6.23

        double[] c = icArr.ToDoubleArray();
        return c.Length switch
        {
            1 => $"{F(Clamp01(c[0]))} g",
            3 => $"{F(Clamp01(c[0]))} {F(Clamp01(c[1]))} {F(Clamp01(c[2]))} rg",
            >= 4 => $"{F(Clamp01(c[0]))} {F(Clamp01(c[1]))} {F(Clamp01(c[2]))} {F(Clamp01(c[3]))} k",
            _ => null
        };
    }

    // -------------------------------------------------------------------------
    // Non-body surface scrubbers: Annotations, AcroForm Fields, Outlines
    // -------------------------------------------------------------------------

    private static void ScrubAnnotationsSurface(
        PdfDocument doc,
        List<PdfIndirectRef> pageRefs,
        List<Regex> patterns,
        string replacement,
        RedactionReport report)
    {
        for (int p = 0; p < pageRefs.Count; p++)
        {
            var pageRef = pageRefs[p];
            if (doc.Resolve(pageRef) is not PdfDictionary pageDict)
                continue;
            if (doc.Resolve(pageDict["Annots"]) is not PdfArray annots)
                continue;

            bool pageDirty = false;
            foreach (var item in annots.Items)
            {
                if (doc.Resolve(item) is not PdfDictionary annot)
                    continue;

                bool annotModified = false;

                foreach (string key in AnnotationTextKeys)
                {
                    if (ScrubDictStringEntry(doc, annot, key, patterns, replacement, report.MatchedSamples))
                        annotModified = true;
                }

                if (doc.Resolve(annot["A"]) is PdfDictionary actionDict)
                {
                    if (ScrubDictStringEntry(doc, actionDict, "URI", patterns, replacement, report.MatchedSamples))
                    {
                        if (annot["A"] is PdfIndirectRef actRef)
                            doc.MarkDirty(actRef);
                        annotModified = true;
                    }
                }

                if (annotModified)
                {
                    report.AnnotationsScrubbed++;
                    if (item is PdfIndirectRef annotRef)
                        doc.MarkDirty(annotRef);
                    else
                        pageDirty = true;
                }
            }

            if (pageDirty)
            {
                doc.MarkDirty(pageRef);
                if (pageDict["Annots"] is PdfIndirectRef annotsRef)
                    doc.MarkDirty(annotsRef);
            }
        }
    }

    private static void ScrubFormFieldsSurface(
        PdfDocument doc,
        List<Regex> patterns,
        string replacement,
        RedactionReport report)
    {
        var acroObj = doc.Catalog?["AcroForm"];
        if (doc.Resolve(acroObj) is not PdfDictionary acro)
            return;

        if (doc.Resolve(acro["Fields"]) is not PdfArray fields)
            return;

        var visited = new HashSet<int>();
        bool anyScrubbed = false;

        foreach (var item in fields.Items)
        {
            if (ScrubFormFieldRecursive(doc, item, patterns, replacement, report, visited, parentContainerRef: acroObj as PdfIndirectRef ?? doc.CatalogRef))
                anyScrubbed = true;
        }

        if (anyScrubbed)
        {
            acro["NeedAppearances"] = PdfBool.True;
            if (acroObj is PdfIndirectRef acroRef)
                doc.MarkDirty(acroRef);
            else
                doc.MarkDirty(doc.CatalogRef);

            if (acro["Fields"] is PdfIndirectRef fieldsRef)
                doc.MarkDirty(fieldsRef);
        }
    }

    private static bool ScrubFormFieldRecursive(
        PdfDocument doc,
        PdfObject fieldObj,
        List<Regex> patterns,
        string replacement,
        RedactionReport report,
        HashSet<int> visited,
        PdfIndirectRef? parentContainerRef)
    {
        var fieldRef = fieldObj as PdfIndirectRef;
        if (fieldRef is not null && !visited.Add(fieldRef.ObjectNumber))
            return false;

        if (doc.Resolve(fieldObj) is not PdfDictionary dict)
            return false;

        bool fieldModified = false;
        foreach (string key in FormFieldTextKeys)
        {
            if (ScrubDictStringEntry(doc, dict, key, patterns, replacement, report.MatchedSamples))
                fieldModified = true;
        }

        if (fieldModified)
        {
            dict.Remove("AP");
            report.FormFieldsScrubbed++;
            doc.MarkDirty(fieldRef ?? parentContainerRef);

            // Also clear stale /AP appearance streams on any child widget annotations
            if (doc.Resolve(dict["Kids"]) is PdfArray kidsForAp)
                ClearChildWidgetAppearances(doc, kidsForAp, new HashSet<int>(), fieldRef ?? parentContainerRef);
        }

        bool childModified = false;
        if (doc.Resolve(dict["Kids"]) is PdfArray kids)
        {
            foreach (var kid in kids.Items)
            {
                if (ScrubFormFieldRecursive(doc, kid, patterns, replacement, report, visited, fieldRef ?? parentContainerRef))
                    childModified = true;
            }
        }

        return fieldModified || childModified;
    }

    private static void ClearChildWidgetAppearances(
        PdfDocument doc,
        PdfArray kids,
        HashSet<int> visited,
        PdfIndirectRef? containerRef)
    {
        foreach (var kid in kids.Items)
        {
            var kidRef = kid as PdfIndirectRef;
            if (kidRef is not null && !visited.Add(kidRef.ObjectNumber))
                continue;
            if (doc.Resolve(kid) is not PdfDictionary kidDict)
                continue;

            if (kidDict.Remove("AP"))
                doc.MarkDirty(kidRef ?? containerRef);

            if (doc.Resolve(kidDict["Kids"]) is PdfArray grandKids)
                ClearChildWidgetAppearances(doc, grandKids, visited, kidRef ?? containerRef);
        }
    }

    private static void ScrubOutlinesSurface(
        PdfDocument doc,
        List<Regex> patterns,
        string replacement,
        RedactionReport report)
    {
        var outlinesObj = doc.Catalog?["Outlines"];
        if (doc.Resolve(outlinesObj) is not PdfDictionary outlines)
            return;

        var visited = new HashSet<int>();
        ScrubOutlineSiblings(
            doc,
            outlines["First"],
            patterns,
            replacement,
            report,
            visited,
            containerRef: outlinesObj as PdfIndirectRef ?? doc.CatalogRef);
    }

    private static void ScrubOutlineSiblings(
        PdfDocument doc,
        PdfObject? itemObj,
        List<Regex> patterns,
        string replacement,
        RedactionReport report,
        HashSet<int> visited,
        PdfIndirectRef? containerRef)
    {
        var cur = itemObj;
        while (cur is not null)
        {
            var curRef = cur as PdfIndirectRef;
            if (curRef is not null && !visited.Add(curRef.ObjectNumber))
                break;

            if (doc.Resolve(cur) is not PdfDictionary dict)
                break;

            if (ScrubDictStringEntry(doc, dict, "Title", patterns, replacement, report.MatchedSamples))
            {
                report.OutlinesScrubbed++;
                doc.MarkDirty(curRef ?? containerRef);
            }

            if (dict["First"] is not null)
                ScrubOutlineSiblings(doc, dict["First"], patterns, replacement, report, visited, curRef ?? containerRef);

            cur = dict["Next"];
        }
    }

    private static bool ScrubDictStringEntry(
        PdfDocument doc,
        PdfDictionary dict,
        string key,
        List<Regex> patterns,
        string replacement,
        List<string> samples)
    {
        var rawVal = dict[key];
        if (rawVal is null) return false;

        if (doc.Resolve(rawVal) is not PdfString pdfStr)
            return false;

        string original = pdfStr.DecodeText();
        if (!ScrubText(original, patterns, replacement, samples, out string scrubbed))
            return false;

        var updated = CreatePdfString(scrubbed);
        if (rawVal is PdfIndirectRef strRef)
        {
            pdfStr.Bytes = updated.Bytes;
            pdfStr.IsHex = updated.IsHex;
            doc.MarkDirty(strRef);
        }
        else
        {
            dict[key] = updated;
        }
        return true;
    }

    private static bool ScrubText(
        string original,
        List<Regex> patterns,
        string replacement,
        List<string> samples,
        out string scrubbed)
    {
        scrubbed = original;
        if (string.IsNullOrEmpty(original))
            return false;

        bool changed = false;
        foreach (var rx in patterns)
        {
            if (!rx.IsMatch(scrubbed)) continue;

            if (samples.Count < 25)
            {
                foreach (Match m in rx.Matches(scrubbed))
                {
                    if (m.Length > 0 && samples.Count < 25)
                        samples.Add(m.Value);
                }
            }

            scrubbed = rx.Replace(scrubbed, _ => replacement);
            changed = true;
        }

        return changed;
    }

    private static PdfString CreatePdfString(string text)
    {
        foreach (char c in text)
        {
            if (c > 0xFF)
            {
                byte[] encoded = Encoding.BigEndianUnicode.GetBytes(text);
                byte[] withBom = new byte[encoded.Length + 2];
                withBom[0] = 0xFE;
                withBom[1] = 0xFF;
                Buffer.BlockCopy(encoded, 0, withBom, 2, encoded.Length);
                return new PdfString(withBom);
            }
        }
        return new PdfString(text);
    }

    // -------------------------------------------------------------------------
    // Geometry, Metrics & PDF Operator Formatting Helpers
    // -------------------------------------------------------------------------

    private static double ComputeGlyphAdvance(DecodedGlyph g, PdfTextInterpreter.GraphicsState state)
    {
        double tfs = state.FontSize;
        double th = state.HorizontalScaling;
        if (state.Font.IsVertical)
            return (-g.WidthThousandths / 1000.0) * tfs + state.CharSpacing;

        double tw = (g.ByteLength == 1 && g.Code == 0x20) ? state.WordSpacing : 0.0;
        return ((g.WidthThousandths / 1000.0) * tfs + state.CharSpacing + tw) * th;
    }

    private static double KerningToAdvance(double tj, PdfTextInterpreter.GraphicsState state) =>
        state.Font.IsVertical
            ? (-tj / 1000.0) * state.FontSize
            : (-tj / 1000.0) * state.FontSize * state.HorizontalScaling;

    private static double AdvanceToTjAdjustment(double advanceInTextSpace, PdfTextInterpreter.GraphicsState state)
    {
        double denom = state.Font.IsVertical
            ? state.FontSize
            : state.FontSize * state.HorizontalScaling;
        if (Math.Abs(denom) < 1e-9)
            return 0.0;
        return -(advanceInTextSpace / denom) * 1000.0;
    }

    private static double MeasureReplacementLabelAdvance(
        string label,
        PdfTextInterpreter.GraphicsState state,
        bool useHelveticaFallback)
    {
        var font = useHelveticaFallback ? PdfFontInfo.Fallback("Helvetica") : state.Font;
        byte[] bytes = Encoding.Latin1.GetBytes(label);
        var glyphs = new List<DecodedGlyph>(bytes.Length);
        font.DecodeString(bytes, glyphs);

        double total = 0.0;
        double tfs = state.FontSize;
        double th = state.HorizontalScaling;

        for (int i = 0; i < glyphs.Count; i++)
        {
            var g = glyphs[i];
            if (font.IsVertical)
            {
                total += (-g.WidthThousandths / 1000.0) * tfs + state.CharSpacing;
            }
            else
            {
                double tw = (g.ByteLength == 1 && g.Code == 0x20) ? state.WordSpacing : 0.0;
                total += ((g.WidthThousandths / 1000.0) * tfs + state.CharSpacing + tw) * th;
            }
        }
        return total;
    }

    private static (double X, double Y, double Width, double Height) ComputeGlyphDeviceBox(
        double startOffset,
        double advance,
        Matrix2D textToDevice,
        PdfTextInterpreter.GraphicsState state)
    {
        double absFs = Math.Abs(state.FontSize);
        if (absFs < 1e-6) absFs = 1.0;

        if (state.Font.IsVertical)
        {
            double rectH = Math.Abs(advance) > 1e-4 ? advance : -absFs;
            return textToDevice.TransformRect(-absFs * 0.5, startOffset, absFs, rectH);
        }

        double yBottom = state.Rise + (state.Font.Descent / 1000.0) * absFs;
        double yTop = state.Rise + (state.Font.Ascent / 1000.0) * absFs;
        double h = Math.Max(absFs * 0.5, yTop - yBottom);
        double w = Math.Abs(advance) > 1e-4 ? advance : absFs * 0.25;
        return textToDevice.TransformRect(startOffset, yBottom, w, h);
    }

    private static (double X, double Y, double Width, double Height) ComputeRunDeviceBox(
        double totalAdvance,
        Matrix2D textToDevice,
        PdfTextInterpreter.GraphicsState state)
    {
        double absFs = Math.Abs(state.FontSize);
        if (absFs < 1e-6) absFs = 1.0;

        if (state.Font.IsVertical)
        {
            double rectH = Math.Abs(totalAdvance) > 1e-4 ? totalAdvance : -absFs;
            return textToDevice.TransformRect(-absFs * 0.5, 0.0, absFs, rectH);
        }

        double yBottom = state.Rise + (state.Font.Descent / 1000.0) * absFs;
        double yTop = state.Rise + (state.Font.Ascent / 1000.0) * absFs;
        double rectW = Math.Abs(totalAdvance) > 1e-4 ? totalAdvance : absFs * 0.5;
        double rectH2 = Math.Max(absFs * 0.5, yTop - yBottom);
        return textToDevice.TransformRect(0.0, yBottom, rectW, rectH2);
    }

    private static string FormatPdfStringBytes(List<byte> bytes, bool preferHex)
    {
        if (preferHex)
        {
            var hex = new StringBuilder(bytes.Count * 2 + 2);
            hex.Append('<');
            for (int i = 0; i < bytes.Count; i++)
                hex.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
            hex.Append('>');
            return hex.ToString();
        }

        var sb = new StringBuilder(bytes.Count + 4);
        sb.Append('(');
        for (int i = 0; i < bytes.Count; i++)
        {
            byte b = bytes[i];
            switch (b)
            {
                case (byte)'\\': sb.Append("\\\\"); break;
                case (byte)'(': sb.Append("\\("); break;
                case (byte)')': sb.Append("\\)"); break;
                default:
                    if (b is >= 0x20 and <= 0x7E)
                    {
                        sb.Append((char)b);
                    }
                    else
                    {
                        sb.Append('\\');
                        sb.Append((char)('0' + ((b >> 6) & 7)));
                        sb.Append((char)('0' + ((b >> 3) & 7)));
                        sb.Append((char)('0' + (b & 7)));
                    }
                    break;
            }
        }
        sb.Append(')');
        return sb.ToString();
    }

    /// <summary>
    /// Emits a safe replacement for an excised text-showing operator.
    /// For Type0/CID composite fonts, never emits Latin1 text using the CID font:
    /// either switches to an ensured Standard-14 Helvetica resource (on page-level streams)
    /// and restores the previous font, or drops the show op cleanly (relying on the blackout bar).
    /// </summary>
    private static void EmitRedactedReplacement(
        PdfDocument doc,
        int pageIndex,
        int depth,
        PdfTextInterpreter.GraphicsState state,
        RedactionOptions options,
        StringBuilder output,
        ref PdfName? cachedHelveticaName)
    {
        if (string.IsNullOrEmpty(options.ReplacementLabel))
            return;

        if (state.Font.IsComposite)
        {
            if (depth == 0)
            {
                cachedHelveticaName ??= doc.EnsureStandardFont(pageIndex, "Helvetica");
                string fs = F(state.FontSize);
                output.AppendLine($"{cachedHelveticaName} {fs} Tf ({PdfPageOperations.EscapePdf(options.ReplacementLabel)}) Tj /{state.Font.ResourceName} {fs} Tf");
            }
            return;
        }

        output.AppendLine($"({PdfPageOperations.EscapePdf(options.ReplacementLabel)}) Tj");
    }

    private static bool RectsOverlapStrict(double x1, double y1, double w1, double h1, double x2, double y2, double w2, double h2) =>
        Math.Min(x1 + w1, x2 + w2) - Math.Max(x1, x2) > OverlapEpsilon
        && Math.Min(y1 + h1, y2 + h2) - Math.Max(y1, y2) > OverlapEpsilon;

    private static bool RectsOverlapWithTolerance(double x1, double y1, double w1, double h1, double x2, double y2, double w2, double h2, double tolerance)
    {
        double ox = Math.Min(x1 + w1, x2 + w2) - Math.Max(x1, x2);
        double oy = Math.Min(y1 + h1, y2 + h2) - Math.Max(y1, y2);
        return ox > tolerance && oy > tolerance;
    }

    private static void SkipInlineImage(ref PdfLexer lexer, ReadOnlySpan<byte> data)
    {
        while (!lexer.IsAtEnd)
        {
            var tok = lexer.NextToken();
            if (tok.Kind == PdfTokenKind.Eof) return;
            if (tok.Kind == PdfTokenKind.Keyword && tok.Slice(data).SequenceEqual("ID"u8))
                break;
        }

        int pos = lexer.Position;
        if (pos < data.Length && PdfLexer.IsWhitespace(data[pos])) pos++;

        while (pos + 2 < data.Length)
        {
            if (PdfLexer.IsWhitespace(data[pos]) && data[pos + 1] == (byte)'E' && data[pos + 2] == (byte)'I')
            {
                if (pos + 3 >= data.Length || PdfLexer.IsWhitespace(data[pos + 3]) || PdfLexer.IsDelimiter(data[pos + 3]))
                {
                    lexer.Position = pos + 3;
                    return;
                }
            }
            pos++;
        }

        lexer.Position = data.Length;
    }

    private static void EmitOperation(StringBuilder sb, List<(PdfToken Token, byte[] RawBytes)> operands, string op)
    {
        foreach (var (_, bytes) in operands)
        {
            sb.Append(Encoding.Latin1.GetString(bytes));
            sb.Append(' ');
        }
        sb.AppendLine(op);
    }

    private static void AppendBlackoutBox(StringBuilder sb, double x, double y, double w, double h) =>
        AppendFilledBox(sb, "0 0 0 rg", x, y, w, h);

    private static void AppendFilledBox(StringBuilder sb, string fillColorOps, double x, double y, double w, double h) =>
        sb.AppendLine($"q {fillColorOps} {F(x)} {F(y)} {F(w)} {F(h)} re f Q");

    private static byte[] CombineBytes(byte[] a, byte[] b, byte[] c)
    {
        var combined = new byte[a.Length + b.Length + c.Length];
        Buffer.BlockCopy(a, 0, combined, 0, a.Length);
        Buffer.BlockCopy(b, 0, combined, a.Length, b.Length);
        Buffer.BlockCopy(c, 0, combined, a.Length + b.Length, c.Length);
        return combined;
    }

    private static double Clamp01(double v) => Math.Clamp(v, 0.0, 1.0);

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
