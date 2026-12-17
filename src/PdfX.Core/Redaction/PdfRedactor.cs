using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PdfX.Core.Document;
using PdfX.Core.Syntax;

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
}

/// <summary>
/// True permanent PDF content-stream PII redactor AND fake-redaction (covered-text) security auditor.
/// </summary>
public static class PdfRedactor
{
    /// <summary>
    /// Audits a PDF for "fake redactions"—opaque dark/black rectangles painted over surviving text operators
    /// that can still be extracted or copied from the underlying PDF byte stream.
    /// </summary>
    public static FakeRedactionAuditReport AuditFakeRedactions(PdfDocument doc)
    {
        var report = new FakeRedactionAuditReport { PagesScanned = doc.PageCount };

        for (int pageIdx = 0; pageIdx < doc.PageCount; pageIdx++)
        {
            byte[] raw = doc.GetPageContentBytes(pageIdx);
            if (raw.Length == 0) continue;

            var (textRuns, darkBoxes) = ExtractTextRunsAndDarkRects(raw);
            report.DarkRectanglesInspected += darkBoxes.Count;

            foreach (var box in darkBoxes)
            {
                foreach (var run in textRuns)
                {
                    if (string.IsNullOrWhiteSpace(run.Text)) continue;
                    // Ignore legitimate placeholder markers emitted by true redactors
                    if (run.Text.Equals("[REDACTED]", StringComparison.OrdinalIgnoreCase)
                        || run.Text.Equals("REDACTED", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (RectsOverlap(run.X, run.Y, run.W, run.H, box.X, box.Y, box.W, box.H))
                    {
                        report.Findings.Add(new FakeRedactionFinding
                        {
                            PageIndex = pageIdx,
                            LeakedText = run.Text,
                            TextRect = [Math.Round(run.X, 2), Math.Round(run.Y, 2), Math.Round(run.W, 2), Math.Round(run.H, 2)],
                            CoverRect = [Math.Round(box.X, 2), Math.Round(box.Y, 2), Math.Round(box.W, 2), Math.Round(box.H, 2)],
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

        for (int pageIdx = 0; pageIdx < doc.PageCount; pageIdx++)
        {
            byte[] raw = doc.GetPageContentBytes(pageIdx);
            var pageRegions = options.Regions.Where(r => r.PageIndex == pageIdx).ToList();
            if (raw.Length == 0 && pageRegions.Count == 0) continue;

            var (rewritten, removedCount, blackoutOps, samples) =
                ProcessContentStream(raw, compiledRegexes, pageRegions, options);

            report.TextRunsRemoved += removedCount;
            report.RegionsExcised += pageRegions.Count;
            report.MatchedSamples.AddRange(samples);

            if (removedCount > 0 || pageRegions.Count > 0)
            {
                var finalBytes = CombineBytes(rewritten, Encoding.Latin1.GetBytes("\n" + blackoutOps));
                doc.SetPageContentBytes(pageIdx, finalBytes, compress: true);
            }
        }

        if (options.ScrubMetadata)
            doc.ScrubMetadata();

        return report;
    }

    private static (List<(string Text, double X, double Y, double W, double H)> TextRuns, List<(double X, double Y, double W, double H)> DarkBoxes)
        ExtractTextRunsAndDarkRects(byte[] raw)
    {
        var textRuns = new List<(string Text, double X, double Y, double W, double H)>();
        var darkBoxes = new List<(double X, double Y, double W, double H)>();
        var pendingRects = new List<(double X, double Y, double W, double H)>();

        var span = raw.AsSpan();
        var lexer = new PdfLexer(span, 0);
        var operands = new List<(PdfToken Token, byte[] RawBytes)>();

        var colorStack = new Stack<bool>();
        bool isDarkFill = true; // PDF default fill color is black (0 g)
        double tx = 0, ty = 0, fontSize = 11;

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
                    colorStack.Push(isDarkFill);
                    break;
                case "Q":
                    if (colorStack.Count > 0) isDarkFill = colorStack.Pop();
                    break;
                case "g":
                    if (operands.Count >= 1)
                        isDarkFill = PdfLexer.ParseDouble(operands[^1].RawBytes) <= 0.18;
                    break;
                case "rg":
                    if (operands.Count >= 3)
                    {
                        double r = PdfLexer.ParseDouble(operands[^3].RawBytes);
                        double g = PdfLexer.ParseDouble(operands[^2].RawBytes);
                        double b = PdfLexer.ParseDouble(operands[^1].RawBytes);
                        isDarkFill = r <= 0.18 && g <= 0.18 && b <= 0.18;
                    }
                    break;
                case "k":
                    if (operands.Count >= 4)
                    {
                        double k = PdfLexer.ParseDouble(operands[^1].RawBytes);
                        isDarkFill = k >= 0.82;
                    }
                    break;
                case "re":
                    if (operands.Count >= 4)
                    {
                        double rx = PdfLexer.ParseDouble(operands[^4].RawBytes);
                        double ry = PdfLexer.ParseDouble(operands[^3].RawBytes);
                        double rw = PdfLexer.ParseDouble(operands[^2].RawBytes);
                        double rh = PdfLexer.ParseDouble(operands[^1].RawBytes);
                        if (rw < 0) { rx += rw; rw = -rw; }
                        if (rh < 0) { ry += rh; rh = -rh; }
                        pendingRects.Add((rx, ry, rw, rh));
                    }
                    break;
                case "f":
                case "F":
                case "f*":
                case "B":
                case "B*":
                    if (isDarkFill && pendingRects.Count > 0)
                    {
                        foreach (var pr in pendingRects)
                        {
                            // Ignore thin horizontal rules/underlines (< 4 pt height)
                            if (pr.W >= 8 && pr.H >= 5)
                                darkBoxes.Add(pr);
                        }
                    }
                    pendingRects.Clear();
                    break;
                case "S":
                case "s":
                case "n":
                    pendingRects.Clear();
                    break;
                case "BT":
                    tx = 0; ty = 0;
                    break;
                case "Tf":
                    if (operands.Count >= 2)
                        fontSize = Math.Abs(PdfLexer.ParseDouble(operands[^1].RawBytes));
                    break;
                case "Tm":
                    if (operands.Count >= 6)
                    {
                        tx = PdfLexer.ParseDouble(operands[^2].RawBytes);
                        ty = PdfLexer.ParseDouble(operands[^1].RawBytes);
                    }
                    break;
                case "Td":
                case "TD":
                    if (operands.Count >= 2)
                    {
                        tx += PdfLexer.ParseDouble(operands[^2].RawBytes);
                        ty += PdfLexer.ParseDouble(operands[^1].RawBytes);
                    }
                    break;
                case "Tj":
                case "'":
                case "\"":
                {
                    string txt = ExtractTextFromOperands(operands);
                    double w = Math.Max(8, txt.Length * fontSize * 0.54);
                    textRuns.Add((txt, tx, ty, w, fontSize));
                    break;
                }
                case "TJ":
                {
                    string txt = ExtractTextFromTJOperands(operands);
                    double w = Math.Max(8, txt.Length * fontSize * 0.54);
                    textRuns.Add((txt, tx, ty, w, fontSize));
                    break;
                }
            }

            operands.Clear();
        }

        return (textRuns, darkBoxes);
    }

    private static (byte[] Rewritten, int RemovedCount, string BlackoutOps, List<string> Samples)
        ProcessContentStream(
            byte[] raw,
            List<Regex> patterns,
            List<RedactionBox> regions,
            RedactionOptions options)
    {
        var span = raw.AsSpan();
        var lexer = new PdfLexer(span, 0);
        var operands = new List<(PdfToken Token, byte[] RawBytes)>();
        var output = new StringBuilder(raw.Length);
        var blackouts = new StringBuilder();
        var samples = new List<string>();

        double tx = 0, ty = 0, fontSize = 11;
        int removedCount = 0;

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
                case "BT":
                    tx = 0; ty = 0;
                    EmitOperation(output, operands, op);
                    break;

                case "Tf":
                    if (operands.Count >= 2)
                        fontSize = Math.Abs(PdfLexer.ParseDouble(operands[^1].RawBytes));
                    EmitOperation(output, operands, op);
                    break;

                case "Tm":
                    if (operands.Count >= 6)
                    {
                        tx = PdfLexer.ParseDouble(operands[^2].RawBytes);
                        ty = PdfLexer.ParseDouble(operands[^1].RawBytes);
                    }
                    EmitOperation(output, operands, op);
                    break;

                case "Td":
                case "TD":
                    if (operands.Count >= 2)
                    {
                        tx += PdfLexer.ParseDouble(operands[^2].RawBytes);
                        ty += PdfLexer.ParseDouble(operands[^1].RawBytes);
                    }
                    EmitOperation(output, operands, op);
                    break;

                case "Tj":
                case "'":
                case "\"":
                {
                    string text = ExtractTextFromOperands(operands);
                    double estWidth = Math.Max(12, text.Length * fontSize * 0.54);
                    bool hitByRegion = IntersectsAnyRegion(tx, ty, estWidth, fontSize, regions);
                    bool hitByPattern = MatchesAnyPattern(text, patterns);

                    if (hitByRegion || hitByPattern)
                    {
                        removedCount++;
                        if (samples.Count < 25) samples.Add(text);
                        if (options.DrawBlackoutBar)
                            AppendBlackoutBox(blackouts, tx - 1, ty - 2, estWidth + 2, fontSize + 4);
                        output.AppendLine($"({PdfPageOperations.EscapePdf(options.ReplacementLabel)}) Tj");
                    }
                    else
                    {
                        EmitOperation(output, operands, op);
                    }
                    break;
                }

                case "TJ":
                {
                    string text = ExtractTextFromTJOperands(operands);
                    double estWidth = Math.Max(12, text.Length * fontSize * 0.54);
                    bool hitByRegion = IntersectsAnyRegion(tx, ty, estWidth, fontSize, regions);
                    bool hitByPattern = MatchesAnyPattern(text, patterns);

                    if (hitByRegion || hitByPattern)
                    {
                        removedCount++;
                        if (samples.Count < 25) samples.Add(text);
                        if (options.DrawBlackoutBar)
                            AppendBlackoutBox(blackouts, tx - 1, ty - 2, estWidth + 2, fontSize + 4);
                        output.AppendLine($"({PdfPageOperations.EscapePdf(options.ReplacementLabel)}) Tj");
                    }
                    else
                    {
                        EmitOperation(output, operands, op);
                    }
                    break;
                }

                default:
                    EmitOperation(output, operands, op);
                    break;
            }

            operands.Clear();
        }

        if (options.DrawBlackoutBar)
        {
            foreach (var reg in regions)
                AppendBlackoutBox(blackouts, reg.X, reg.Y, reg.Width, reg.Height);
        }

        return (Encoding.Latin1.GetBytes(output.ToString()), removedCount, blackouts.ToString(), samples);
    }

    private static string ExtractTextFromOperands(List<(PdfToken Token, byte[] RawBytes)> operands)
    {
        for (int i = operands.Count - 1; i >= 0; i--)
        {
            var (tok, bytes) = operands[i];
            if (tok.Kind == PdfTokenKind.LiteralString)
                return Encoding.Latin1.GetString(PdfLexer.DecodeLiteralString(bytes));
            if (tok.Kind == PdfTokenKind.HexString)
                return Encoding.Latin1.GetString(PdfLexer.DecodeHexString(bytes));
        }
        return "";
    }

    private static string ExtractTextFromTJOperands(List<(PdfToken Token, byte[] RawBytes)> operands)
    {
        var sb = new StringBuilder();
        foreach (var (tok, bytes) in operands)
        {
            if (tok.Kind == PdfTokenKind.LiteralString)
                sb.Append(Encoding.Latin1.GetString(PdfLexer.DecodeLiteralString(bytes)));
            else if (tok.Kind == PdfTokenKind.HexString)
                sb.Append(Encoding.Latin1.GetString(PdfLexer.DecodeHexString(bytes)));
        }
        return sb.ToString();
    }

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

    private static byte[] CombineBytes(byte[] a, byte[] b)
    {
        var combined = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, combined, 0, a.Length);
        Buffer.BlockCopy(b, 0, combined, a.Length, b.Length);
        return combined;
    }

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
