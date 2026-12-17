using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Syntax;

namespace PdfX.Core.Text;

/// <summary>
/// A decoded text run extracted from a PDF content stream (or nested Form XObject)
/// with its device-space bounding box.
/// </summary>
public sealed class PdfTextRun
{
    public string Text { get; init; } = "";
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public string FontResourceName { get; init; } = "";
    public string BaseFont { get; init; } = "";
    public double EffectiveFontSize { get; init; }
    public bool IsCompositeFont { get; init; }
    public bool FromFormXObject { get; init; }
}

/// <summary>
/// A filled rectangle extracted from a PDF content stream in device space (CTM applied).
/// </summary>
public readonly record struct PdfFilledRect(double X, double Y, double Width, double Height, bool IsDark);

/// <summary>
/// Result of interpreting a single PDF page's content stream (and any referenced Form XObjects).
/// </summary>
public sealed class PageInterpretationResult
{
    public List<PdfTextRun> TextRuns { get; } = [];
    public List<PdfFilledRect> DarkRects { get; } = [];
    public int ImageXObjectCount { get; set; }
    public List<string> ImageXObjectNames { get; } = [];
}

/// <summary>
/// CTM-aware PDF content-stream text and graphics interpreter.
/// Tracks graphics state (<c>q</c>/<c>Q</c>, <c>cm</c>), text state (<c>BT</c>/<c>ET</c>,
/// <c>Tf</c>, <c>Tc</c>, <c>Tw</c>, <c>Tz</c>, <c>TL</c>, <c>Ts</c>, <c>Td</c>, <c>TD</c>,
/// <c>Tm</c>, <c>T*</c>, <c>'</c>, <c>"</c>, <c>Tj</c>, <c>TJ</c>), fill rectangles (<c>re</c> + <c>f</c>/<c>F</c>/<c>f*</c>/<c>B</c>/<c>B*</c>),
/// recurses into Form XObjects (<c>Do</c>) with their <c>/Matrix</c> and <c>/Resources</c>,
/// and detects Image XObjects.
/// </summary>
public static class PdfTextInterpreter
{
    private const int MaxFormRecursionDepth = 16;

    internal struct GraphicsState
    {
        public Matrix2D Ctm;
        public bool IsDarkFill;
        public PdfFontInfo Font;
        public double FontSize;
        public double CharSpacing;       // Tc
        public double WordSpacing;       // Tw
        public double HorizontalScaling; // Tz (stored as fraction, default 1.0 for 100%)
        public double Leading;           // TL
        public double Rise;              // Ts

        public static GraphicsState CreateDefault() => new()
        {
            Ctm = Matrix2D.Identity,
            IsDarkFill = true, // PDF default fill color is black (0 g)
            Font = PdfFontInfo.Fallback(),
            FontSize = 12.0,
            CharSpacing = 0.0,
            WordSpacing = 0.0,
            HorizontalScaling = 1.0,
            Leading = 0.0,
            Rise = 0.0
        };
    }

    public static PageInterpretationResult InterpretPage(PdfDocument doc, int pageIndex)
    {
        var result = new PageInterpretationResult();
        var pageRefs = doc.GetPageRefs();
        if (pageIndex < 0 || pageIndex >= pageRefs.Count) return result;

        var pageDict = doc.Resolve(pageRefs[pageIndex]) as PdfDictionary;
        if (pageDict is null) return result;

        byte[] contentBytes = doc.GetPageContentBytes(pageIndex);
        if (contentBytes.Length == 0) return result;

        var resources = ResolvePageResources(doc, pageDict);
        var state = GraphicsState.CreateDefault();
        var visitedForms = new HashSet<int>();
        var fontCache = new Dictionary<PdfDictionary, Dictionary<string, PdfFontInfo>>();

        InterpretStream(doc, contentBytes, resources, ref state, result, visitedForms, fontCache, depth: 0, fromForm: false);
        return result;
    }

    /// <summary>
    /// Formats extracted text runs from a page into readable plain text, preserving line breaks
    /// and word spacing based on device-space positions.
    /// </summary>
    public static string ExtractPageText(PdfDocument doc, int pageIndex)
    {
        var interpreted = InterpretPage(doc, pageIndex);
        if (interpreted.TextRuns.Count == 0) return "";

        var sb = new StringBuilder();
        PdfTextRun? prev = null;

        foreach (var run in interpreted.TextRuns)
        {
            if (string.IsNullOrEmpty(run.Text)) continue;

            if (prev is not null)
            {
                double lineTolerance = Math.Max(2.0, Math.Min(prev.Height, run.Height) * 0.5);
                if (Math.Abs(run.Y - prev.Y) > lineTolerance)
                {
                    if (sb.Length > 0 && sb[^1] != '\n')
                        sb.Append('\n');
                }
                else
                {
                    double gap = run.X - (prev.X + prev.Width);
                    double spaceThreshold = Math.Max(1.0, prev.EffectiveFontSize * 0.18);
                    if (gap > spaceThreshold && sb.Length > 0 && !char.IsWhiteSpace(sb[^1]) && !char.IsWhiteSpace(run.Text[0]))
                        sb.Append(' ');
                }
            }

            sb.Append(run.Text);
            prev = run;
        }

        return sb.ToString();
    }

    internal static PdfDictionary? ResolvePageResources(PdfDocument doc, PdfDictionary? pageDict)
    {
        var cur = pageDict;
        while (cur is not null)
        {
            if (doc.Resolve(cur["Resources"]) is PdfDictionary res)
                return res;
            cur = doc.Resolve(cur["Parent"]) as PdfDictionary;
        }
        return null;
    }

    internal static PdfFontInfo ResolveFont(
        PdfDocument doc,
        PdfDictionary? resources,
        string fontName,
        Dictionary<PdfDictionary, Dictionary<string, PdfFontInfo>> fontCache)
    {
        if (resources is null)
            return PdfFontInfo.Fallback(fontName);

        if (!fontCache.TryGetValue(resources, out var map))
        {
            map = new Dictionary<string, PdfFontInfo>(StringComparer.Ordinal);
            fontCache[resources] = map;
        }

        if (map.TryGetValue(fontName, out var cached))
            return cached;

        if (doc.Resolve(resources["Font"]) is PdfDictionary fontsDict
            && doc.Resolve(fontsDict[fontName]) is PdfDictionary fontDict)
        {
            var loaded = PdfFontInfo.Load(doc, fontName, fontDict);
            map[fontName] = loaded;
            return loaded;
        }

        var fallback = PdfFontInfo.Fallback(fontName);
        map[fontName] = fallback;
        return fallback;
    }

    private static void InterpretStream(
        PdfDocument doc,
        byte[] contentBytes,
        PdfDictionary? resources,
        ref GraphicsState state,
        PageInterpretationResult result,
        HashSet<int> visitedForms,
        Dictionary<PdfDictionary, Dictionary<string, PdfFontInfo>> fontCache,
        int depth,
        bool fromForm)
    {
        var span = contentBytes.AsSpan();
        var lexer = new PdfLexer(span, 0);
        var operands = new List<PdfToken>(16);
        var stateStack = new Stack<GraphicsState>();
        var pendingRects = new List<(double X, double Y, double W, double H)>();
        var glyphBuf = new List<DecodedGlyph>(64);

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

            // Handle inline images (BI ... ID <binary> EI) safely
            if (opSpan.SequenceEqual("BI"u8))
            {
                SkipInlineImage(ref lexer, span);
                result.ImageXObjectCount++;
                result.ImageXObjectNames.Add("InlineImage");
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
                    if (stateStack.Count > 0)
                        state = stateStack.Pop();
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

                // Fill color operators
                case "g":
                    if (operands.Count >= 1)
                        state.IsDarkFill = PdfLexer.ParseDouble(operands[^1].Slice(span)) <= 0.18;
                    break;

                case "rg":
                    if (operands.Count >= 3)
                    {
                        double r = PdfLexer.ParseDouble(operands[^3].Slice(span));
                        double g = PdfLexer.ParseDouble(operands[^2].Slice(span));
                        double b = PdfLexer.ParseDouble(operands[^1].Slice(span));
                        state.IsDarkFill = r <= 0.18 && g <= 0.18 && b <= 0.18;
                    }
                    break;

                case "k":
                    if (operands.Count >= 4)
                    {
                        double k = PdfLexer.ParseDouble(operands[^1].Slice(span));
                        state.IsDarkFill = k >= 0.82;
                    }
                    break;

                case "sc":
                case "scn":
                    if (operands.Count == 1)
                        state.IsDarkFill = PdfLexer.ParseDouble(operands[^1].Slice(span)) <= 0.18;
                    else if (operands.Count == 3)
                    {
                        double r = PdfLexer.ParseDouble(operands[^3].Slice(span));
                        double g = PdfLexer.ParseDouble(operands[^2].Slice(span));
                        double b = PdfLexer.ParseDouble(operands[^1].Slice(span));
                        state.IsDarkFill = r <= 0.18 && g <= 0.18 && b <= 0.18;
                    }
                    else if (operands.Count >= 4)
                    {
                        double k = PdfLexer.ParseDouble(operands[^1].Slice(span));
                        state.IsDarkFill = k >= 0.82;
                    }
                    break;

                // Path construction & painting
                case "re":
                    if (operands.Count >= 4)
                    {
                        double rx = PdfLexer.ParseDouble(operands[^4].Slice(span));
                        double ry = PdfLexer.ParseDouble(operands[^3].Slice(span));
                        double rw = PdfLexer.ParseDouble(operands[^2].Slice(span));
                        double rh = PdfLexer.ParseDouble(operands[^1].Slice(span));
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
                    if (state.IsDarkFill && pendingRects.Count > 0)
                    {
                        foreach (var pr in pendingRects)
                        {
                            var dev = state.Ctm.TransformRect(pr.X, pr.Y, pr.W, pr.H);
                            // Ignore thin horizontal rules/underlines (< 5 pt height)
                            if (dev.Width >= 8 && dev.Height >= 5)
                                result.DarkRects.Add(new PdfFilledRect(dev.X, dev.Y, dev.Width, dev.Height, IsDark: true));
                        }
                    }
                    pendingRects.Clear();
                    break;

                case "S":
                case "s":
                case "n":
                    pendingRects.Clear();
                    break;

                // Text object boundaries
                case "BT":
                    tm = Matrix2D.Identity;
                    tlm = Matrix2D.Identity;
                    break;

                case "ET":
                    break;

                // Text state operators
                case "Tf":
                    if (operands.Count >= 2)
                    {
                        string fontName = PdfLexer.DecodeName(operands[^2].Slice(span));
                        state.FontSize = PdfLexer.ParseDouble(operands[^1].Slice(span));
                        state.Font = ResolveFont(doc, resources, fontName, fontCache);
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

                // Text positioning operators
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

                // Text showing operators
                case "Tj":
                    if (operands.Count >= 1)
                    {
                        var run = ProcessShowString(operands[^1], span, ref state, ref tm, glyphBuf, fromForm);
                        if (run is not null) result.TextRuns.Add(run);
                    }
                    break;

                case "'":
                    tlm = Matrix2D.CreateTranslation(0, -state.Leading).Multiply(tlm);
                    tm = tlm;
                    if (operands.Count >= 1)
                    {
                        var run = ProcessShowString(operands[^1], span, ref state, ref tm, glyphBuf, fromForm);
                        if (run is not null) result.TextRuns.Add(run);
                    }
                    break;

                case "\"":
                    if (operands.Count >= 3)
                    {
                        state.WordSpacing = PdfLexer.ParseDouble(operands[^3].Slice(span));
                        state.CharSpacing = PdfLexer.ParseDouble(operands[^2].Slice(span));
                        tlm = Matrix2D.CreateTranslation(0, -state.Leading).Multiply(tlm);
                        tm = tlm;
                        var run = ProcessShowString(operands[^1], span, ref state, ref tm, glyphBuf, fromForm);
                        if (run is not null) result.TextRuns.Add(run);
                    }
                    break;

                case "TJ":
                    if (operands.Count > 0)
                    {
                        var run = ProcessShowArray(operands, span, ref state, ref tm, glyphBuf, fromForm);
                        if (run is not null) result.TextRuns.Add(run);
                    }
                    break;

                // XObject invocation (Form XObjects & Image XObjects)
                case "Do":
                    if (operands.Count >= 1 && resources is not null)
                    {
                        string xobjName = PdfLexer.DecodeName(operands[^1].Slice(span));
                        HandleDoOperator(doc, resources, xobjName, state, result, visitedForms, fontCache, depth);
                    }
                    break;
            }

            operands.Clear();
        }
    }

    private static void HandleDoOperator(
        PdfDocument doc,
        PdfDictionary parentResources,
        string xobjName,
        GraphicsState currentState,
        PageInterpretationResult result,
        HashSet<int> visitedForms,
        Dictionary<PdfDictionary, Dictionary<string, PdfFontInfo>> fontCache,
        int depth)
    {
        if (doc.Resolve(parentResources["XObject"]) is not PdfDictionary xobjects)
            return;

        var rawEntry = xobjects[xobjName];
        if (rawEntry is null) return;

        int? objNum = rawEntry is PdfIndirectRef ir ? ir.ObjectNumber : null;
        if (doc.Resolve(rawEntry) is not PdfStream xobjStream)
            return;

        string? subtype = xobjStream.Dictionary.GetName("Subtype");
        if (string.Equals(subtype, "Image", StringComparison.Ordinal))
        {
            result.ImageXObjectCount++;
            result.ImageXObjectNames.Add(xobjName);
            return;
        }

        if (!string.Equals(subtype, "Form", StringComparison.Ordinal))
            return;

        if (depth >= MaxFormRecursionDepth)
            return;

        if (objNum.HasValue && !visitedForms.Add(objNum.Value))
            return;

        try
        {
            byte[] formBytes = xobjStream.GetDecodedBytes();
            if (formBytes.Length == 0) return;

            var formState = currentState;
            if (doc.Resolve(xobjStream.Dictionary["Matrix"]) is PdfArray matrixArr && matrixArr.Count >= 6)
            {
                var formMatrix = Matrix2D.FromArray(matrixArr.ToDoubleArray());
                formState.Ctm = formMatrix.Multiply(formState.Ctm);
            }

            var formResources = doc.Resolve(xobjStream.Dictionary["Resources"]) as PdfDictionary ?? parentResources;
            InterpretStream(doc, formBytes, formResources, ref formState, result, visitedForms, fontCache, depth + 1, fromForm: true);
        }
        finally
        {
            if (objNum.HasValue)
                visitedForms.Remove(objNum.Value);
        }
    }

    internal static PdfTextRun? ProcessShowString(
        PdfToken stringToken,
        ReadOnlySpan<byte> streamSpan,
        ref GraphicsState state,
        ref Matrix2D tm,
        List<DecodedGlyph> glyphBuf,
        bool fromForm)
    {
        byte[] rawBytes = DecodeStringToken(stringToken, streamSpan);
        if (rawBytes.Length == 0) return null;

        glyphBuf.Clear();
        string decodedText = state.Font.DecodeString(rawBytes, glyphBuf);

        double startTx = 0.0;
        Matrix2D startTm = tm;
        double advance = AdvanceTextMatrixForGlyphs(glyphBuf, ref state, ref tm);

        if (string.IsNullOrEmpty(decodedText))
            return null;

        return BuildTextRun(decodedText, startTx, advance, startTm, state, fromForm);
    }

    internal static PdfTextRun? ProcessShowArray(
        List<PdfToken> operands,
        ReadOnlySpan<byte> streamSpan,
        ref GraphicsState state,
        ref Matrix2D tm,
        List<DecodedGlyph> glyphBuf,
        bool fromForm)
    {
        var sb = new StringBuilder();
        Matrix2D startTm = tm;
        double totalAdvance = 0.0;

        for (int i = 0; i < operands.Count; i++)
        {
            var tok = operands[i];
            if (tok.Kind == PdfTokenKind.LiteralString || tok.Kind == PdfTokenKind.HexString)
            {
                byte[] rawBytes = DecodeStringToken(tok, streamSpan);
                if (rawBytes.Length == 0) continue;

                glyphBuf.Clear();
                string part = state.Font.DecodeString(rawBytes, glyphBuf);
                sb.Append(part);
                totalAdvance += AdvanceTextMatrixForGlyphs(glyphBuf, ref state, ref tm);
            }
            else if (tok.Kind == PdfTokenKind.Integer || tok.Kind == PdfTokenKind.Real)
            {
                double tj = PdfLexer.ParseDouble(tok.Slice(streamSpan));
                if (state.Font.IsVertical)
                {
                    double dy = (-tj / 1000.0) * state.FontSize;
                    tm = Matrix2D.CreateTranslation(0, dy).Multiply(tm);
                    totalAdvance += Math.Abs(dy);
                }
                else
                {
                    double dx = (-tj / 1000.0) * state.FontSize * state.HorizontalScaling;
                    tm = Matrix2D.CreateTranslation(dx, 0).Multiply(tm);
                    totalAdvance += dx;
                }
            }
        }

        string text = sb.ToString();
        if (string.IsNullOrEmpty(text))
            return null;

        return BuildTextRun(text, 0.0, totalAdvance, startTm, state, fromForm);
    }

    private static double AdvanceTextMatrixForGlyphs(
        List<DecodedGlyph> glyphs,
        ref GraphicsState state,
        ref Matrix2D tm)
    {
        double total = 0.0;
        double tfs = state.FontSize;
        double th = state.HorizontalScaling;

        for (int i = 0; i < glyphs.Count; i++)
        {
            var g = glyphs[i];
            if (state.Font.IsVertical)
            {
                double ty = (-g.WidthThousandths / 1000.0) * tfs + state.CharSpacing;
                tm = Matrix2D.CreateTranslation(0, ty).Multiply(tm);
                total += Math.Abs(ty);
            }
            else
            {
                // Per PDF spec 9.3.3, Tw applies only to single-byte character code 0x20
                double tw = (g.ByteLength == 1 && g.Code == 0x20) ? state.WordSpacing : 0.0;
                double tx = ((g.WidthThousandths / 1000.0) * tfs + state.CharSpacing + tw) * th;
                tm = Matrix2D.CreateTranslation(tx, 0).Multiply(tm);
                total += tx;
            }
        }

        return total;
    }

    private static PdfTextRun BuildTextRun(
        string text,
        double startX,
        double advance,
        Matrix2D startTm,
        GraphicsState state,
        bool fromForm)
    {
        // Text-space bounding box relative to startTm:
        // Horizontal: x in [startX, startX + advance], y in [Rise + descent, Rise + ascent]
        // Use font ascent/descent normalized by fontSize, with baseline at Rise
        double absFs = Math.Abs(state.FontSize);
        if (absFs < 1e-6) absFs = 1.0;

        double yBottom = state.Rise + (state.Font.Descent / 1000.0) * absFs;
        double yTop = state.Rise + (state.Font.Ascent / 1000.0) * absFs;
        double rectW = Math.Abs(advance) > 1e-4 ? advance : absFs * 0.5;
        double rectH = Math.Max(absFs * 0.5, yTop - yBottom);

        // Combine startTm * CTM to transform text space -> device space
        Matrix2D textToDevice = startTm.Multiply(state.Ctm);
        var devBox = textToDevice.TransformRect(startX, yBottom, rectW, rectH);
        double effectiveFontSize = absFs * textToDevice.VerticalScale;

        return new PdfTextRun
        {
            Text = text,
            X = devBox.X,
            Y = devBox.Y,
            Width = devBox.Width,
            Height = devBox.Height,
            FontResourceName = state.Font.ResourceName,
            BaseFont = state.Font.BaseFont,
            EffectiveFontSize = effectiveFontSize,
            IsCompositeFont = state.Font.IsComposite,
            FromFormXObject = fromForm
        };
    }

    internal static byte[] DecodeStringToken(PdfToken token, ReadOnlySpan<byte> span) => token.Kind switch
    {
        PdfTokenKind.LiteralString => PdfLexer.DecodeLiteralString(token.Slice(span)),
        PdfTokenKind.HexString => PdfLexer.DecodeHexString(token.Slice(span)),
        _ => Array.Empty<byte>()
    };

    private static void SkipInlineImage(ref PdfLexer lexer, ReadOnlySpan<byte> data)
    {
        // Advance past key/value pairs until "ID", then scan forward until whitespace + "EI" + whitespace/EOF
        while (!lexer.IsAtEnd)
        {
            var tok = lexer.NextToken();
            if (tok.Kind == PdfTokenKind.Eof) return;
            if (tok.Kind == PdfTokenKind.Keyword && tok.Slice(data).SequenceEqual("ID"u8))
                break;
        }

        int pos = lexer.Position;
        // Skip single whitespace byte after ID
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
}
