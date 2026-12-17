using System.Text;
using PdfX.Core.Syntax;

namespace PdfX.Core.IO;

public readonly struct XRefEntry
{
    public byte Type { get; }
    public long Field2 { get; }
    public int Field3 { get; }

    public XRefEntry(byte type, long field2, int field3)
    {
        Type = type;
        Field2 = field2;
        Field3 = field3;
    }
}

public sealed class PdfParseResult
{
    public string Version { get; set; } = "1.7";
    public long StartXRefOffset { get; set; } = -1;
    public bool HasDamagedXRefGenerations { get; set; }
    public PdfDictionary Trailer { get; set; } = new();
    public Dictionary<int, XRefEntry> XRef { get; } = [];
    public Dictionary<int, PdfObject> Objects { get; } = [];
}

/// <summary>
/// Lazy-capable parser supporting classic XRef tables, PDF 1.5+ XRef streams,
/// hybrid XRef sections, compressed Object Streams (/ObjStm), and XRef generation mismatch detection.
/// </summary>
public sealed class PdfParser
{
    private readonly ReadOnlyMemory<byte> _buffer;
    private readonly Dictionary<int, XRefEntry> _xref = [];
    private readonly Dictionary<int, PdfObject> _cache = [];
    private readonly Dictionary<int, Dictionary<int, PdfObject>> _objStmCache = [];
    private bool _hasDamagedGenerations;

    public PdfParser(ReadOnlyMemory<byte> buffer) => _buffer = buffer;

    public PdfParseResult ParseAll()
    {
        var span = _buffer.Span;
        long startXref = FindStartXRef(span);
        var result = new PdfParseResult
        {
            Version = ReadVersion(span),
            StartXRefOffset = startXref
        };

        if (startXref >= 0)
            result.Trailer = ParseXRefChain(startXref);
        else
            ScanLinearObjects(result);

        foreach (var kv in _xref)
            result.XRef[kv.Key] = kv.Value;

        foreach (var kv in _xref)
        {
            if (kv.Value.Type == 0) continue;
            var obj = ResolveObject(kv.Key);
            if (obj is not null)
                result.Objects[kv.Key] = obj;
        }

        result.HasDamagedXRefGenerations = _hasDamagedGenerations;
        return result;
    }

    public PdfObject? ResolveObject(int objNum)
    {
        if (_cache.TryGetValue(objNum, out var existing))
            return existing;

        if (!_xref.TryGetValue(objNum, out var entry) || entry.Type == 0)
            return null;

        if (entry.Type == 1)
        {
            var span = _buffer.Span;
            if (entry.Field2 < 0 || entry.Field2 >= span.Length) return null;
            var lexer = new PdfLexer(span, (int)entry.Field2);
            var nTok = lexer.NextToken();
            var gTok = lexer.NextToken();
            var kTok = lexer.NextToken();
            if (kTok.Kind != PdfTokenKind.Keyword || !kTok.Slice(span).SequenceEqual("obj"u8))
                return null;

            int headerGen = (int)PdfLexer.ParseInt(gTok.Slice(span));
            if (headerGen != entry.Field3)
                _hasDamagedGenerations = true;

            var parsed = ReadValue(ref lexer);
            if (parsed is not null) _cache[objNum] = parsed;
            return parsed;
        }

        if (entry.Type == 2)
        {
            var map = LoadObjectStream((int)entry.Field2);
            if (map.TryGetValue(objNum, out var compressed))
            {
                _cache[objNum] = compressed;
                return compressed;
            }
        }

        return null;
    }

    private Dictionary<int, PdfObject> LoadObjectStream(int stmObjNum)
    {
        if (_objStmCache.TryGetValue(stmObjNum, out var cached))
            return cached;

        var map = new Dictionary<int, PdfObject>();
        _objStmCache[stmObjNum] = map;

        if (ResolveObject(stmObjNum) is not PdfStream stm)
            return map;

        int n = (int)(stm.Dictionary.GetInt("N") ?? 0);
        int first = (int)(stm.Dictionary.GetInt("First") ?? 0);
        byte[] decoded = stm.GetDecodedBytes();
        var span = decoded.AsSpan();

        var headerLexer = new PdfLexer(span, 0);
        var pairs = new (int ObjNum, int Offset)[n];
        for (int i = 0; i < n; i++)
        {
            var numTok = headerLexer.NextToken();
            var offTok = headerLexer.NextToken();
            pairs[i] = ((int)PdfLexer.ParseInt(numTok.Slice(span)), (int)PdfLexer.ParseInt(offTok.Slice(span)));
        }

        for (int i = 0; i < n; i++)
        {
            int pos = first + pairs[i].Offset;
            if (pos < 0 || pos >= span.Length) continue;
            var bodyLexer = new PdfLexer(span, pos);
            var obj = ReadValueFromSpan(span, ref bodyLexer);
            if (obj is not null) map[pairs[i].ObjNum] = obj;
        }
        return map;
    }

    private PdfDictionary ParseXRefChain(long offset)
    {
        var visited = new HashSet<long>();
        PdfDictionary? primaryTrailer = null;
        long currentOffset = offset;

        while (currentOffset >= 0 && visited.Add(currentOffset))
        {
            var span = _buffer.Span;
            if (currentOffset >= span.Length) break;

            var lexer = new PdfLexer(span, (int)currentOffset);
            var firstTok = lexer.PeekToken();
            PdfDictionary sectionTrailer = firstTok.Kind == PdfTokenKind.Keyword && firstTok.Slice(span).SequenceEqual("xref"u8)
                ? ParseClassicXRef(ref lexer)
                : ParseXRefStream(ref lexer);

            primaryTrailer ??= sectionTrailer;

            long? hybrid = sectionTrailer.GetInt("XRefStm");
            if (hybrid.HasValue && visited.Add(hybrid.Value))
            {
                var hLexer = new PdfLexer(span, (int)hybrid.Value);
                ParseXRefStream(ref hLexer);
            }

            currentOffset = sectionTrailer.GetInt("Prev") ?? -1;
        }

        return primaryTrailer ?? new PdfDictionary();
    }

    private PdfDictionary ParseClassicXRef(ref PdfLexer lexer)
    {
        var span = _buffer.Span;
        lexer.NextToken();

        while (!lexer.IsAtEnd)
        {
            var tok = lexer.PeekToken();
            if (tok.Kind == PdfTokenKind.Keyword && tok.Slice(span).SequenceEqual("trailer"u8))
            {
                lexer.NextToken();
                return ReadValue(ref lexer) as PdfDictionary ?? new PdfDictionary();
            }

            var startTok = lexer.NextToken();
            var countTok = lexer.NextToken();
            int startObj = (int)PdfLexer.ParseInt(startTok.Slice(span));
            int count = (int)PdfLexer.ParseInt(countTok.Slice(span));

            for (int i = 0; i < count; i++)
            {
                var offTok = lexer.NextToken();
                var genTok = lexer.NextToken();
                var flagTok = lexer.NextToken();
                long off = PdfLexer.ParseInt(offTok.Slice(span));
                int gen = (int)PdfLexer.ParseInt(genTok.Slice(span));
                bool inUse = flagTok.Slice(span).SequenceEqual("n"u8);

                int objId = startObj + i;
                if (!_xref.ContainsKey(objId))
                    _xref[objId] = new XRefEntry(inUse ? (byte)1 : (byte)0, off, gen);
            }
        }
        return new PdfDictionary();
    }

    private PdfDictionary ParseXRefStream(ref PdfLexer lexer)
    {
        lexer.NextToken();
        lexer.NextToken();
        lexer.NextToken();

        if (ReadValue(ref lexer) is not PdfStream stm)
            return new PdfDictionary();

        var dict = stm.Dictionary;
        var wArr = dict.GetArray("W");
        if (wArr is null || wArr.Count < 3) return dict;

        int w0 = (int)((PdfInt)wArr[0]).Value;
        int w1 = (int)((PdfInt)wArr[1]).Value;
        int w2 = (int)((PdfInt)wArr[2]).Value;
        int entrySize = w0 + w1 + w2;

        int size = (int)(dict.GetInt("Size") ?? 0);
        var indexArr = dict.GetArray("Index");
        var ranges = new List<(int Start, int Count)>();
        if (indexArr is not null)
        {
            for (int i = 0; i + 1 < indexArr.Count; i += 2)
                ranges.Add(((int)((PdfInt)indexArr[i]).Value, (int)((PdfInt)indexArr[i + 1]).Value));
        }
        else
        {
            ranges.Add((0, size));
        }

        byte[] decoded = stm.GetDecodedBytes();
        int cursor = 0;

        foreach (var (start, count) in ranges)
        {
            for (int i = 0; i < count && cursor + entrySize <= decoded.Length; i++)
            {
                long f0 = w0 == 0 ? 1 : ReadBigEndian(decoded, cursor, w0);
                long f1 = w1 == 0 ? 0 : ReadBigEndian(decoded, cursor + w0, w1);
                long f2 = w2 == 0 ? 0 : ReadBigEndian(decoded, cursor + w0 + w1, w2);
                cursor += entrySize;

                int objId = start + i;
                if (!_xref.ContainsKey(objId))
                    _xref[objId] = new XRefEntry((byte)f0, f1, (int)f2);
            }
        }

        return dict;
    }

    private static long ReadBigEndian(byte[] data, int offset, int width)
    {
        long v = 0;
        for (int i = 0; i < width; i++)
            v = (v << 8) | data[offset + i];
        return v;
    }

    private PdfObject? ReadValue(ref PdfLexer lexer) => ReadValueFromSpan(_buffer.Span, ref lexer);

    private PdfObject? ReadValueFromSpan(ReadOnlySpan<byte> span, ref PdfLexer lexer)
    {
        var tok = lexer.NextToken();
        switch (tok.Kind)
        {
            case PdfTokenKind.Eof:
                return null;

            case PdfTokenKind.Integer:
            {
                long val = PdfLexer.ParseInt(tok.Slice(span));
                int saved = lexer.Position;
                var t2 = lexer.NextToken();
                if (t2.Kind == PdfTokenKind.Integer)
                {
                    var t3 = lexer.NextToken();
                    if (t3.Kind == PdfTokenKind.Keyword && t3.Slice(span).SequenceEqual("R"u8))
                        return new PdfIndirectRef((int)val, (int)PdfLexer.ParseInt(t2.Slice(span)));
                }
                lexer.Position = saved;
                return new PdfInt(val);
            }

            case PdfTokenKind.Real:
                return new PdfReal(PdfLexer.ParseDouble(tok.Slice(span)));

            case PdfTokenKind.Name:
                return new PdfName(PdfLexer.DecodeName(tok.Slice(span)));

            case PdfTokenKind.LiteralString:
                return new PdfString(PdfLexer.DecodeLiteralString(tok.Slice(span)), isHex: false);

            case PdfTokenKind.HexString:
                return new PdfString(PdfLexer.DecodeHexString(tok.Slice(span)), isHex: true);

            case PdfTokenKind.ArrayStart:
            {
                var arr = new PdfArray();
                while (!lexer.IsAtEnd)
                {
                    if (lexer.PeekToken().Kind == PdfTokenKind.ArrayEnd)
                    {
                        lexer.NextToken();
                        break;
                    }
                    var item = ReadValueFromSpan(span, ref lexer);
                    if (item is null) break;
                    arr.Add(item);
                }
                return arr;
            }

            case PdfTokenKind.DictStart:
            {
                var dict = new PdfDictionary();
                while (!lexer.IsAtEnd)
                {
                    if (lexer.PeekToken().Kind == PdfTokenKind.DictEnd)
                    {
                        lexer.NextToken();
                        break;
                    }
                    var keyTok = lexer.NextToken();
                    if (keyTok.Kind != PdfTokenKind.Name) break;
                    string key = PdfLexer.DecodeName(keyTok.Slice(span));
                    var val = ReadValueFromSpan(span, ref lexer);
                    if (val is not null) dict[key] = val;
                }

                int afterDict = lexer.Position;
                var nextTok = lexer.NextToken();
                if (nextTok.Kind == PdfTokenKind.Keyword && nextTok.Slice(span).SequenceEqual("stream"u8))
                {
                    int streamStart = lexer.Position;
                    if (streamStart < span.Length && span[streamStart] == (byte)'\r') streamStart++;
                    if (streamStart < span.Length && span[streamStart] == (byte)'\n') streamStart++;

                    int declaredLen = ResolveStreamLength(dict);
                    int streamEnd = FindEndStream(span, streamStart, declaredLen);
                    byte[] raw = span.Slice(streamStart, Math.Max(0, streamEnd - streamStart)).ToArray();
                    lexer.Position = streamEnd;
                    return new PdfStream(dict, raw);
                }

                lexer.Position = afterDict;
                return dict;
            }

            case PdfTokenKind.Keyword:
            {
                var kw = tok.Slice(span);
                if (kw.SequenceEqual("true"u8)) return PdfBool.True;
                if (kw.SequenceEqual("false"u8)) return PdfBool.False;
                if (kw.SequenceEqual("null"u8)) return PdfNull.Instance;
                return null;
            }

            default:
                return null;
        }
    }

    private int ResolveStreamLength(PdfDictionary dict)
    {
        var lenObj = dict["Length"];
        if (lenObj is PdfInt pi) return (int)pi.Value;
        if (lenObj is PdfIndirectRef r && ResolveObject(r.ObjectNumber) is PdfInt resolved)
            return (int)resolved.Value;
        return -1;
    }

    private static int FindEndStream(ReadOnlySpan<byte> span, int streamStart, int declaredLength)
    {
        if (declaredLength >= 0 && streamStart + declaredLength <= span.Length)
        {
            int candidate = streamStart + declaredLength;
            int probe = candidate;
            while (probe < span.Length && (span[probe] == (byte)'\r' || span[probe] == (byte)'\n' || span[probe] == (byte)' '))
                probe++;
            if (probe + 9 <= span.Length && span.Slice(probe, 9).SequenceEqual("endstream"u8))
                return candidate;
        }

        int idx = span.Slice(streamStart).IndexOf("endstream"u8);
        if (idx < 0) return span.Length;
        int end = streamStart + idx;
        if (end > streamStart && span[end - 1] == (byte)'\n') end--;
        if (end > streamStart && span[end - 1] == (byte)'\r') end--;
        return end;
    }

    private void ScanLinearObjects(PdfParseResult result)
    {
        var span = _buffer.Span;
        var lexer = new PdfLexer(span, 0);
        while (!lexer.IsAtEnd)
        {
            int pos = lexer.Position;
            var t1 = lexer.NextToken();
            if (t1.Kind == PdfTokenKind.Integer && lexer.PeekToken().Kind == PdfTokenKind.Integer)
            {
                var t2 = lexer.NextToken();
                var t3 = lexer.PeekToken();
                if (t3.Kind == PdfTokenKind.Keyword && t3.Slice(span).SequenceEqual("obj"u8))
                {
                    lexer.NextToken();
                    int objNum = (int)PdfLexer.ParseInt(t1.Slice(span));
                    int gen = (int)PdfLexer.ParseInt(t2.Slice(span));
                    _xref[objNum] = new XRefEntry(1, pos, gen);
                    var val = ReadValue(ref lexer);
                    if (val is not null) _cache[objNum] = val;
                    continue;
                }
            }
            else if (t1.Kind == PdfTokenKind.Keyword && t1.Slice(span).SequenceEqual("trailer"u8))
            {
                if (ReadValue(ref lexer) is PdfDictionary td)
                    result.Trailer = td;
            }
        }
    }

    private static string ReadVersion(ReadOnlySpan<byte> span)
    {
        int idx = span.IndexOf("%PDF-"u8);
        if (idx >= 0 && idx + 8 <= span.Length)
            return Encoding.ASCII.GetString(span.Slice(idx + 5, 3));
        return "1.7";
    }

    private static long FindStartXRef(ReadOnlySpan<byte> span)
    {
        int searchStart = Math.Max(0, span.Length - 2048);
        var tail = span.Slice(searchStart);
        int rel = tail.LastIndexOf("startxref"u8);
        if (rel < 0) return -1;

        var lexer = new PdfLexer(span, searchStart + rel + 9);
        var tok = lexer.NextToken();
        return tok.Kind == PdfTokenKind.Integer ? PdfLexer.ParseInt(tok.Slice(span)) : -1;
    }
}
