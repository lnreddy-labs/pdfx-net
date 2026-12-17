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
}

public sealed class RedactionReport
{
    public int PagesScanned { get; set; }
    public int TextRunsRemoved { get; set; }
    public int RegionsExcised { get; set; }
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
/// Uses <see cref="PdfTextInterpreter"/> for accurate ToUnicode/CID/Encoding decoding, font widths,
/// CTM transformations, and Form XObject recursion.
/// </summary>
public static class PdfRedactor
{
    private const int MaxFormRecursionDepth = 16;

    /// <summary>
    /// Audits a PDF for "fake redactions"—opaque dark/black rectangles painted over surviving text operators
    /// that can still be extracted or copied from the underlying PDF byte stream.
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

            foreach (var box in interpreted.DarkRects)
            {
                foreach (var run in interpreted.TextRuns)
                {
                    if (string.IsNullOrWhiteSpace(run.Text)) continue;
                    // Ignore legitimate placeholder markers emitted by true redactors
                    if (run.Text.Equals("[REDACTED]", StringComparison.OrdinalIgnoreCase)
                        || run.Text.Equals("REDACTED", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (RectsOverlap(run.X, run.Y, run.Width, run.Height, box.X, box.Y, box.Width, box.Height))
                    {
                        report.Findings.Add(new FakeRedactionFinding
                        {
                            PageIndex = pageIdx,
                            LeakedText = run.Text,
                            TextRect = [Math.Round(run.X, 2), Math.Round(run.Y, 2), Math.Round(run.Width, 2), Math.Round(run.Height, 2)],
                            CoverRect = [Math.Round(box.X, 2), Math.Round(box.Y, 2), Math.Round(box.Width, 2), Math.Round(box.Height, 2)],
                            Reason = $"Dark fill box overlaps surviving text \"{run.Text}\" still present in PDF stream."
                        });
                    }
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

        var pageRefs = doc.GetPageRefs();
        var fontCache = new Dictionary<PdfDictionary, Dictionary<string, PdfFontInfo>>();

        for (int pageIdx = 0; pageIdx < pageRefs.Count; pageIdx++)
        {
            byte[] raw = doc.GetPageContentBytes(pageIdx);
            var pageRegions = options.Regions.Where(r => r.PageIndex == pageIdx).ToList();
            if (raw.Length == 0 && pageRegions.Count == 0) continue;

            var pageDict = doc.Resolve(pageRefs[pageIdx]) as PdfDictionary;
            var resources = PdfTextInterpreter.ResolvePageResources(doc, pageDict);
            var state = PdfTextInterpreter.GraphicsState.CreateDefault();
            var blackouts = new StringBuilder();
            var samples = new List<string>();
            var visitedForms = new HashSet<int>();

            var (rewritten, removedCount) = ProcessContentStream(
                doc,
                pageIdx,
                raw,
                resources,
                ref state,
                compiledRegexes,
                pageRegions,
                options,
                blackouts,
                samples,
                visitedForms,
                fontCache,
                depth: 0);

            if (options.DrawBlackoutBar)
            {
                foreach (var reg in pageRegions)
                    AppendBlackoutBox(blackouts, reg.X, reg.Y, reg.Width, reg.Height);
            }

            report.TextRunsRemoved += removedCount;
            report.RegionsExcised += pageRegions.Count;
            report.MatchedSamples.AddRange(samples);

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

        if (options.ScrubMetadata)
            doc.ScrubMetadata();

        return report;
    }

    private static (byte[] Rewritten, int RemovedCount) ProcessContentStream(
        PdfDocument doc,
        int pageIndex,
        byte[] raw,
        PdfDictionary? resources,
        ref PdfTextInterpreter.GraphicsState state,
        List<Regex> patterns,
        List<RedactionBox> regions,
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

            string op = Encoding.ASCII.GetString(tok.Slice(span));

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

                    PdfTextRun? run = operands.Count >= 1
                        ? PdfTextInterpreter.ProcessShowString(operands[^1].Token, span, ref state, ref tm, glyphBuf, fromForm: depth > 0)
                        : null;

                    if (run is not null && ShouldRedact(run, patterns, regions))
                    {
                        removedCount++;
                        if (samples.Count < 25) samples.Add(run.Text);
                        if (options.DrawBlackoutBar)
                            AppendBlackoutBox(blackouts, run.X - 1, run.Y - 2, run.Width + 2, run.Height + 4);

                        if (op == "'")
                            output.AppendLine("T*");
                        else if (op == "\"" && operands.Count >= 3)
                            output.AppendLine($"{Encoding.Latin1.GetString(operands[^3].RawBytes)} Tw {Encoding.Latin1.GetString(operands[^2].RawBytes)} Tc T*");

                        EmitRedactedReplacement(doc, pageIndex, depth, resources, state, options, output, ref cachedHelveticaName);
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

                    PdfTextRun? run = PdfTextInterpreter.ProcessShowArray(tokenBuf, span, ref state, ref tm, glyphBuf, fromForm: depth > 0);

                    if (run is not null && ShouldRedact(run, patterns, regions))
                    {
                        removedCount++;
                        if (samples.Count < 25) samples.Add(run.Text);
                        if (options.DrawBlackoutBar)
                            AppendBlackoutBox(blackouts, run.X - 1, run.Y - 2, run.Width + 2, run.Height + 4);

                        EmitRedactedReplacement(doc, pageIndex, depth, resources, state, options, output, ref cachedHelveticaName);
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
                        removedCount += TryRedactFormXObject(
                            doc, pageIndex, resources, xobjName, state,
                            patterns, regions, options, blackouts, samples,
                            visitedForms, fontCache, depth);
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

        return (Encoding.Latin1.GetBytes(output.ToString()), removedCount);
    }

    private static int TryRedactFormXObject(
        PdfDocument doc,
        int pageIndex,
        PdfDictionary parentResources,
        string xobjName,
        PdfTextInterpreter.GraphicsState currentState,
        List<Regex> patterns,
        List<RedactionBox> regions,
        RedactionOptions options,
        StringBuilder blackouts,
        List<string> samples,
        HashSet<int> visitedForms,
        Dictionary<PdfDictionary, Dictionary<string, PdfFontInfo>> fontCache,
        int depth)
    {
        if (doc.Resolve(parentResources["XObject"]) is not PdfDictionary xobjects)
            return 0;

        var rawEntry = xobjects[xobjName];
        if (rawEntry is null) return 0;

        int? objNum = rawEntry is PdfIndirectRef ir ? ir.ObjectNumber : null;
        if (doc.Resolve(rawEntry) is not PdfStream xobjStream)
            return 0;

        if (!string.Equals(xobjStream.Dictionary.GetName("Subtype"), "Form", StringComparison.Ordinal))
            return 0;

        if (objNum.HasValue && !visitedForms.Add(objNum.Value))
            return 0;

        try
        {
            byte[] formBytes = xobjStream.GetDecodedBytes();
            if (formBytes.Length == 0) return 0;

            var formState = currentState;
            if (doc.Resolve(xobjStream.Dictionary["Matrix"]) is PdfArray matrixArr && matrixArr.Count >= 6)
            {
                var formMatrix = Matrix2D.FromArray(matrixArr.ToDoubleArray());
                formState.Ctm = formMatrix.Multiply(formState.Ctm);
            }

            var formResources = doc.Resolve(xobjStream.Dictionary["Resources"]) as PdfDictionary ?? parentResources;
            var (rewrittenForm, formRemoved) = ProcessContentStream(
                doc, pageIndex, formBytes, formResources, ref formState,
                patterns, regions, options, blackouts, samples,
                visitedForms, fontCache, depth + 1);

            if (formRemoved > 0)
            {
                xobjStream.SetUncompressedBytes(rewrittenForm, compress: true);
                if (objNum.HasValue)
                    doc.MarkDirty(objNum.Value);
            }
            return formRemoved;
        }
        finally
        {
            if (objNum.HasValue)
                visitedForms.Remove(objNum.Value);
        }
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
        PdfDictionary? resources,
        PdfTextInterpreter.GraphicsState state,
        RedactionOptions options,
        StringBuilder output,
        ref PdfName? cachedHelveticaName)
    {
        if (string.IsNullOrEmpty(options.ReplacementLabel))
            return;

        if (state.Font.IsComposite)
        {
            // Do not emit Latin1 replacement text using a Type0/CID font.
            // On page-level streams, add/reuse a Standard-14 Helvetica font resource to draw the label safely;
            // inside Form XObjects (which have their own /Resources), drop the show op safely.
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

    private static bool ShouldRedact(PdfTextRun run, List<Regex> patterns, List<RedactionBox> regions) =>
        IntersectsAnyRegion(run.X, run.Y, run.Width, run.Height, regions)
        || MatchesAnyPattern(run.Text, patterns);

    private static bool MatchesAnyPattern(string text, List<Regex> patterns)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var rx in patterns)
            if (rx.IsMatch(text)) return true;
        return false;
    }

    private static bool IntersectsAnyRegion(double x, double y, double w, double h, List<RedactionBox> regions)
    {
        foreach (var r in regions)
            if (RectsOverlap(x, y, w, h, r.X, r.Y, r.Width, r.Height)) return true;
        return false;
    }

    private static bool RectsOverlap(double x1, double y1, double w1, double h1, double x2, double y2, double w2, double h2) =>
        x1 < x2 + w2 && x1 + w1 > x2 && y1 < y2 + h2 && y1 + h1 > y2;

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
        sb.AppendLine($"q 0 0 0 rg {F(x)} {F(y)} {F(w)} {F(h)} re f Q");

    private static byte[] CombineBytes(byte[] a, byte[] b, byte[] c)
    {
        var combined = new byte[a.Length + b.Length + c.Length];
        Buffer.BlockCopy(a, 0, combined, 0, a.Length);
        Buffer.BlockCopy(b, 0, combined, a.Length, b.Length);
        Buffer.BlockCopy(c, 0, combined, a.Length + b.Length, c.Length);
        return combined;
    }

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
