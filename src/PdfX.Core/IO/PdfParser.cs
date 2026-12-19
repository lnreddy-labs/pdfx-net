using System.Text;
using PdfX.Core.Filters;
using PdfX.Core.Syntax;

namespace PdfX.Core.IO;

/// <summary>
/// Configurable safety and resource limits for PDF parsing and stream decompression.
/// </summary>
public sealed class PdfParserOptions
{
    public static PdfParserOptions Default { get; } = new();

    /// <summary>Maximum decompressed bytes allowed per stream. Default: 256 MB.</summary>
    public long MaxDecompressedBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Maximum allowed decompression ratio (output / input) once output reaches MinBytesForRatioCheck. Default: 100.</summary>
    public double MaxDecompressionRatio { get; init; } = 100.0;

    /// <summary>Minimum decompressed output bytes before decompression-ratio checks apply. Default: 1 MB.</summary>
    public long MinBytesForRatioCheck { get; init; } = 1024L * 1024;

    /// <summary>Maximum nesting depth for arrays and dictionaries. Default: 512.</summary>
    public int MaxNestingDepth { get; init; } = 512;

    /// <summary>Maximum indirect-reference resolution depth (also guards against cycles). Default: 64.</summary>
    public int MaxIndirectRefDepth { get; init; } = 64;

    /// <summary>Maximum number of /ObjStm object streams loaded per document. Default: 4096.</summary>
    public int MaxObjectStreams { get; init; } = 4096;
}

/// <summary>
/// Exception thrown when a hostile or malformed PDF exceeds a configured parser/filter safety limit.
/// </summary>
public sealed class PdfLimitException : Exception
{
    public string LimitName { get; }

    public PdfLimitException(string limitName, string message) : base(message)
    {
        LimitName = limitName;
    }
}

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
    public bool WasRepaired { get; set; }
    public List<string> RepairWarnings { get; } = [];
    public PdfDictionary Trailer { get; set; } = new();
    public Dictionary<int, XRefEntry> XRef { get; } = [];
    public Dictionary<int, PdfObject> Objects { get; } = [];
}

/// <summary>
/// Lazy-capable parser supporting classic XRef tables, PDF 1.5+ XRef streams,
/// hybrid XRef sections, compressed Object Streams (/ObjStm), damaged-file XRef recovery,
/// and hostile-input hardening limits.
/// </summary>
public sealed class PdfParser
{
    private readonly ReadOnlyMemory<byte> _buffer;
    private readonly PdfParserOptions _options;
    private readonly Dictionary<int, XRefEntry> _xref = [];
    private readonly Dictionary<int, PdfObject> _cache = [];
    private readonly Dictionary<int, Dictionary<int, PdfObject>> _objStmCache = [];
    private readonly HashSet<int> _resolving = [];
    private readonly List<string> _repairWarnings = [];
    private int _resolveDepth;
    private bool _hasDamagedGenerations;
    private bool _wasRepaired;

    internal IReadOnlyDictionary<int, XRefEntry> XRefEntries => _xref;
    internal bool IsRepaired => _wasRepaired;
    internal bool HasDamagedXRefGenerations => _hasDamagedGenerations;
    internal IReadOnlyList<string> RepairWarnings => _repairWarnings;
    internal bool IsFullyRecovered { get; private set; }

    internal void ClearDamagedXRefGenerations() => _hasDamagedGenerations = false;

    public PdfParser(ReadOnlyMemory<byte> buffer, PdfParserOptions? options = null)
    {
        _options = options ?? PdfParserOptions.Default;

        int headerOffset = buffer.Span.IndexOf("%PDF-"u8);
        if (headerOffset > 0)
        {
            _buffer = buffer.Slice(headerOffset);
            _wasRepaired = true;
            _repairWarnings.Add($"Skipped {headerOffset} leading garbage bytes before %PDF header.");
        }
        else
        {
            _buffer = buffer;
            if (headerOffset < 0)
            {
                _wasRepaired = true;
                _repairWarnings.Add("Missing %PDF header; attempting recovery scan.");
            }
        }
    }

    public PdfParseResult ParseStructureOnly() => ParseStructureOnlyCore(populateResultXRef: true);

    internal PdfParseResult ParseStructureForDocument() => ParseStructureOnlyCore(populateResultXRef: false);

    private PdfParseResult ParseStructureOnlyCore(bool populateResultXRef)
    {
        var span = _buffer.Span;
        long startXref = FindStartXRef(span);
        var result = new PdfParseResult
        {
            Version = ReadVersion(span),
            StartXRefOffset = startXref
        };

        bool needsRecovery = false;

        if (startXref >= 0 && startXref < span.Length)
        {
            try
            {
                result.Trailer = ParseXRefChain(startXref);
                if (_xref.Count == 0)
                {
                    needsRecovery = true;
                    _repairWarnings.Add("XRef table/stream yielded no entries; rebuilding XRef by scanning file.");
                }
            }
            catch (PdfLimitException)
            {
                throw;
            }
            catch (Exception ex)
            {
                needsRecovery = true;
                _repairWarnings.Add($"XRef parsing failed ({ex.Message}); rebuilding XRef by scanning file.");
            }
        }
        else
        {
            needsRecovery = true;
            _repairWarnings.Add(startXref < 0
                ? "Missing startxref offset; rebuilding XRef by scanning file."
                : $"Out-of-bounds startxref offset {startXref}; rebuilding XRef by scanning file.");
        }

        if (!needsRecovery)
        {
            try
            {
                if (!ValidateRootLazy(result.Trailer))
                {
                    needsRecovery = true;
                    _repairWarnings.Add("Trailer /Root is missing or unresolvable; rebuilding XRef by scanning file.");
                }
            }
            catch (PdfLimitException)
            {
                throw;
            }
            catch (Exception ex)
            {
                needsRecovery = true;
                _repairWarnings.Add($"Failed to resolve trailer /Root ({ex.Message}); rebuilding XRef by scanning file.");
            }
        }

        if (needsRecovery)
        {
            result.Objects.Clear();
            result.XRef.Clear();
            RecoverDocument(result);
            IsFullyRecovered = true;
        }

        if (populateResultXRef)
        {
            foreach (var kv in _xref)
                result.XRef[kv.Key] = kv.Value;
        }

        result.HasDamagedXRefGenerations = _hasDamagedGenerations;
        result.WasRepaired = _wasRepaired;
        result.RepairWarnings.AddRange(_repairWarnings);
        return result;
    }

    internal PdfObject? TryResolveObject(int objNum) => ResolveObject(objNum);

    private bool ValidateRootLazy(PdfDictionary trailer)
    {
        var root = trailer["Root"];
        if (root is PdfIndirectRef ir)
        {
            var target = ResolveObject(ir.ObjectNumber);
            return target is PdfDictionary;
        }
        return root is PdfDictionary;
    }

    public PdfParseResult ParseAll()
    {
        var span = _buffer.Span;
        long startXref = FindStartXRef(span);
        var result = new PdfParseResult
        {
            Version = ReadVersion(span),
            StartXRefOffset = startXref
        };

        bool needsRecovery = false;

        if (startXref >= 0 && startXref < span.Length)
        {
            try
            {
                result.Trailer = ParseXRefChain(startXref);
                if (_xref.Count == 0)
                {
                    needsRecovery = true;
                    _repairWarnings.Add("XRef table/stream yielded no entries; rebuilding XRef by scanning file.");
                }
            }
            catch (PdfLimitException)
            {
                throw;
            }
            catch (Exception ex)
            {
                needsRecovery = true;
                _repairWarnings.Add($"XRef parsing failed ({ex.Message}); rebuilding XRef by scanning file.");
            }
        }
        else
        {
            needsRecovery = true;
            _repairWarnings.Add(startXref < 0
                ? "Missing startxref offset; rebuilding XRef by scanning file."
                : $"Out-of-bounds startxref offset {startXref}; rebuilding XRef by scanning file.");
        }

        if (!needsRecovery)
        {
            int failedObjects = 0;
            foreach (var kv in _xref)
            {
                if (kv.Value.Type == 0) continue;
                var obj = ResolveObject(kv.Key);
                if (obj is not null)
                    result.Objects[kv.Key] = obj;
                else
                    failedObjects++;
            }

            if (failedObjects > 0)
            {
                needsRecovery = true;
                _repairWarnings.Add($"Failed to resolve {failedObjects} XRef object(s) at declared offsets; rebuilding XRef by scanning file.");
            }
            else if (!HasValidRoot(result.Trailer, result.Objects))
            {
                needsRecovery = true;
                _repairWarnings.Add("Trailer /Root is missing or unresolvable; rebuilding XRef by scanning file.");
            }
        }

        if (needsRecovery)
        {
            result.Objects.Clear();
            result.XRef.Clear();
            RecoverDocument(result);
        }

        foreach (var kv in _xref)
            result.XRef[kv.Key] = kv.Value;

        if (result.Objects.Count == 0)
        {
            foreach (var kv in _cache)
                result.Objects[kv.Key] = kv.Value;
        }

        result.HasDamagedXRefGenerations = _hasDamagedGenerations;
        result.WasRepaired = _wasRepaired;
        result.RepairWarnings.AddRange(_repairWarnings);
        return result;
    }

    public PdfObject? ResolveObject(int objNum)
    {
        if (_cache.TryGetValue(objNum, out var existing))
            return existing;

        if (!_xref.TryGetValue(objNum, out var entry) || entry.Type == 0)
            return null;

        if (!_resolving.Add(objNum))
            throw new PdfLimitException(nameof(PdfParserOptions.MaxIndirectRefDepth),
                $"Cyclic indirect object reference detected at object {objNum}.");

        if (_resolveDepth >= _options.MaxIndirectRefDepth)
        {
            _resolving.Remove(objNum);
            throw new PdfLimitException(nameof(PdfParserOptions.MaxIndirectRefDepth),
                $"Indirect reference resolution depth exceeded {_options.MaxIndirectRefDepth}.");
        }

        _resolveDepth++;
        try
        {
            if (entry.Type == 1)
            {
                var span = _buffer.Span;
                if (entry.Field2 < 0 || entry.Field2 >= span.Length) return null;
                var lexer = new PdfLexer(span, (int)entry.Field2);
                var nTok = lexer.NextToken();
                var gTok = lexer.NextToken();
                var kTok = lexer.NextToken();
                if (nTok.Kind != PdfTokenKind.Integer ||
                    gTok.Kind != PdfTokenKind.Integer ||
                    kTok.Kind != PdfTokenKind.Keyword ||
                    !kTok.Slice(span).SequenceEqual("obj"u8))
                {
                    return null;
                }

                int headerObjNum = (int)PdfLexer.ParseInt(nTok.Slice(span));
                if (headerObjNum != objNum)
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
        finally
        {
            _resolveDepth--;
            _resolving.Remove(objNum);
        }
    }

    private Dictionary<int, PdfObject> LoadObjectStream(int stmObjNum)
    {
        if (_objStmCache.TryGetValue(stmObjNum, out var cached))
            return cached;

        if (_objStmCache.Count >= _options.MaxObjectStreams)
            throw new PdfLimitException(nameof(PdfParserOptions.MaxObjectStreams),
                $"Object stream count exceeded limit of {_options.MaxObjectStreams}.");

        var map = new Dictionary<int, PdfObject>();
        _objStmCache[stmObjNum] = map;

        if (ResolveObject(stmObjNum) is not PdfStream stm)
            return map;

        ExtractObjectStream(stm, map);
        return map;
    }

    private void ExtractObjectStream(PdfStream stm, Dictionary<int, PdfObject> map)
    {
        long nLong = stm.Dictionary.GetInt("N") ?? 0;
        long firstLong = stm.Dictionary.GetInt("First") ?? 0;
        if (nLong <= 0 || firstLong < 0 || nLong > int.MaxValue || firstLong > int.MaxValue)
            return;

        byte[] decoded = stm.GetDecodedBytes(_options);
        ReadOnlyMemory<byte> decodedMemory = decoded;
        var span = decoded.AsSpan();
        int n = (int)Math.Min(nLong, span.Length);
        int first = (int)firstLong;

        var headerLexer = new PdfLexer(span, 0);
        var pairs = new List<(int ObjNum, int Offset)>(Math.Min(n, 4096));
        for (int i = 0; i < n; i++)
        {
            var numTok = headerLexer.NextToken();
            var offTok = headerLexer.NextToken();
            if (numTok.Kind != PdfTokenKind.Integer || offTok.Kind != PdfTokenKind.Integer)
                break;
            pairs.Add(((int)PdfLexer.ParseInt(numTok.Slice(span)), (int)PdfLexer.ParseInt(offTok.Slice(span))));
        }

        for (int i = 0; i < pairs.Count; i++)
        {
            long posLong = (long)first + pairs[i].Offset;
            if (posLong < 0 || posLong >= span.Length) continue;
            var bodyLexer = new PdfLexer(span, (int)posLong);
            var obj = ReadValueFromMemory(decodedMemory, span, ref bodyLexer, depth: 0);
            if (obj is not null) map[pairs[i].ObjNum] = obj;
        }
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
            if (hybrid.HasValue && hybrid.Value >= 0 && hybrid.Value < span.Length && visited.Add(hybrid.Value))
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
            if (tok.Kind == PdfTokenKind.Eof)
                break;
            if (tok.Kind == PdfTokenKind.Keyword && tok.Slice(span).SequenceEqual("trailer"u8))
            {
                lexer.NextToken();
                return ReadValue(ref lexer) as PdfDictionary ?? new PdfDictionary();
            }

            var startTok = lexer.NextToken();
            var countTok = lexer.NextToken();
            if (startTok.Kind != PdfTokenKind.Integer || countTok.Kind != PdfTokenKind.Integer)
                break;

            long startObjLong = PdfLexer.ParseInt(startTok.Slice(span));
            long countLong = PdfLexer.ParseInt(countTok.Slice(span));
            if (startObjLong < 0 || countLong < 0 || startObjLong + countLong > int.MaxValue)
                break;

            int startObj = (int)startObjLong;
            int count = (int)countLong;

            for (int i = 0; i < count; i++)
            {
                if (lexer.IsAtEnd) break;
                var offTok = lexer.NextToken();
                var genTok = lexer.NextToken();
                var flagTok = lexer.NextToken();
                if (offTok.Kind != PdfTokenKind.Integer || genTok.Kind != PdfTokenKind.Integer || flagTok.Kind != PdfTokenKind.Keyword)
                    return new PdfDictionary();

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
        var span = _buffer.Span;
        var nTok = lexer.NextToken();
        var gTok = lexer.NextToken();
        var kTok = lexer.NextToken();
        if (nTok.Kind != PdfTokenKind.Integer ||
            gTok.Kind != PdfTokenKind.Integer ||
            kTok.Kind != PdfTokenKind.Keyword ||
            !kTok.Slice(span).SequenceEqual("obj"u8))
        {
            return new PdfDictionary();
        }

        if (ReadValue(ref lexer) is not PdfStream stm)
            return new PdfDictionary();

        var dict = stm.Dictionary;
        var wArr = dict.GetArray("W");
        if (wArr is null || wArr.Count < 3) return dict;

        if (wArr[0] is not PdfInt w0Int || wArr[1] is not PdfInt w1Int || wArr[2] is not PdfInt w2Int)
            return dict;

        int w0 = (int)w0Int.Value;
        int w1 = (int)w1Int.Value;
        int w2 = (int)w2Int.Value;
        if (w0 < 0 || w1 < 0 || w2 < 0 || w0 > 8 || w1 > 8 || w2 > 8)
            return dict;

        int entrySize = w0 + w1 + w2;
        if (entrySize <= 0)
            return dict;

        int size = (int)(dict.GetInt("Size") ?? 0);
        var indexArr = dict.GetArray("Index");
        var ranges = new List<(int Start, int Count)>();
        if (indexArr is not null)
        {
            for (int i = 0; i + 1 < indexArr.Count; i += 2)
            {
                if (indexArr[i] is PdfInt sInt && indexArr[i + 1] is PdfInt cInt)
                    ranges.Add(((int)sInt.Value, (int)cInt.Value));
            }
        }
        else
        {
            ranges.Add((0, size));
        }

        byte[] decoded = stm.GetDecodedBytes(_options);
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

    private PdfObject? ReadValue(ref PdfLexer lexer) => ReadValueFromMemory(_buffer, _buffer.Span, ref lexer, depth: 0);

    private PdfObject? ReadValueFromMemory(ReadOnlyMemory<byte> backingMemory, ReadOnlySpan<byte> span, ref PdfLexer lexer, int depth)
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
                int nextDepth = depth + 1;
                if (nextDepth > _options.MaxNestingDepth)
                    throw new PdfLimitException(nameof(PdfParserOptions.MaxNestingDepth),
                        $"Array/dictionary nesting depth exceeded {_options.MaxNestingDepth}.");

                var arr = new PdfArray();
                while (!lexer.IsAtEnd)
                {
                    var peek = lexer.PeekToken();
                    if (peek.Kind == PdfTokenKind.Eof) break;
                    if (peek.Kind == PdfTokenKind.ArrayEnd)
                    {
                        lexer.NextToken();
                        break;
                    }
                    var item = ReadValueFromMemory(backingMemory, span, ref lexer, nextDepth);
                    if (item is null) break;
                    arr.Add(item);
                }
                return arr;
            }

            case PdfTokenKind.DictStart:
            {
                int nextDepth = depth + 1;
                if (nextDepth > _options.MaxNestingDepth)
                    throw new PdfLimitException(nameof(PdfParserOptions.MaxNestingDepth),
                        $"Array/dictionary nesting depth exceeded {_options.MaxNestingDepth}.");

                var dict = new PdfDictionary();
                while (!lexer.IsAtEnd)
                {
                    var peek = lexer.PeekToken();
                    if (peek.Kind == PdfTokenKind.Eof) break;
                    if (peek.Kind == PdfTokenKind.DictEnd)
                    {
                        lexer.NextToken();
                        break;
                    }
                    var keyTok = lexer.NextToken();
                    if (keyTok.Kind != PdfTokenKind.Name) break;
                    string key = PdfLexer.DecodeName(keyTok.Slice(span));
                    var val = ReadValueFromMemory(backingMemory, span, ref lexer, nextDepth);
                    if (val is not null) dict[key] = val;
                }

                int afterDict = lexer.Position;
                var nextTok = lexer.NextToken();
                if (nextTok.Kind == PdfTokenKind.Keyword && nextTok.Slice(span).SequenceEqual("stream"u8))
                {
                    int streamStart = AdvancePastStreamEol(span, lexer.Position);
                    int declaredLen = ResolveStreamLength(dict);
                    var (streamEnd, afterEndStream, usedScanFallback) = FindEndStream(span, streamStart, declaredLen);
                    if (usedScanFallback && declaredLen >= 0)
                    {
                        _wasRepaired = true;
                        _repairWarnings.Add($"Stream /Length ({declaredLen}) did not match endstream; recovered stream length ({streamEnd - streamStart}) by scanning.");
                    }

                    ReadOnlyMemory<byte> raw = backingMemory.Slice(streamStart, Math.Max(0, streamEnd - streamStart));
                    lexer.Position = afterEndStream;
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

    private static int AdvancePastStreamEol(ReadOnlySpan<byte> span, int pos)
    {
        // Skip optional trailing horizontal whitespace before EOL after 'stream'
        int probe = pos;
        while (probe < span.Length && (span[probe] == (byte)' ' || span[probe] == (byte)'\t'))
            probe++;
        if (probe < span.Length && (span[probe] == (byte)'\r' || span[probe] == (byte)'\n'))
            pos = probe;

        if (pos < span.Length && span[pos] == (byte)'\r')
        {
            pos++;
            if (pos < span.Length && span[pos] == (byte)'\n')
                pos++;
        }
        else if (pos < span.Length && span[pos] == (byte)'\n')
        {
            pos++;
        }
        return pos;
    }

    private int ResolveStreamLength(PdfDictionary dict)
    {
        var lenObj = dict["Length"];
        int hops = 0;
        while (lenObj is PdfIndirectRef r)
        {
            hops++;
            if (hops > _options.MaxIndirectRefDepth)
                throw new PdfLimitException(nameof(PdfParserOptions.MaxIndirectRefDepth),
                    $"Stream /Length indirect reference depth exceeded {_options.MaxIndirectRefDepth}.");
            lenObj = ResolveObject(r.ObjectNumber);
        }
        return lenObj is PdfInt pi && pi.Value >= 0 && pi.Value <= int.MaxValue ? (int)pi.Value : -1;
    }

    private static (int StreamEnd, int AfterEndStream, bool UsedScanFallback) FindEndStream(
        ReadOnlySpan<byte> span, int streamStart, int declaredLength)
    {
        if (declaredLength >= 0 && streamStart + declaredLength <= span.Length)
        {
            int candidate = streamStart + declaredLength;
            int probe = candidate;
            while (probe < span.Length && (span[probe] == (byte)'\r' || span[probe] == (byte)'\n' || span[probe] == (byte)' '))
                probe++;
            if (probe + 9 <= span.Length && span.Slice(probe, 9).SequenceEqual("endstream"u8))
                return (candidate, probe + 9, false);
        }

        int idx = span.Slice(streamStart).IndexOf("endstream"u8);
        if (idx < 0)
            return (span.Length, span.Length, true);

        int end = streamStart + idx;
        int afterEndStream = end + 9;
        if (end > streamStart && span[end - 1] == (byte)'\n') end--;
        if (end > streamStart && span[end - 1] == (byte)'\r') end--;
        return (end, afterEndStream, true);
    }

    private void RecoverDocument(PdfParseResult result)
    {
        _wasRepaired = true;
        _xref.Clear();
        _cache.Clear();
        _objStmCache.Clear();
        _resolving.Clear();
        _resolveDepth = 0;

        var span = _buffer.Span;
        var lexer = new PdfLexer(span, 0);
        var recoveredTrailer = new PdfDictionary();
        var objFileOffsets = new Dictionary<int, int>();
        var objStms = new Dictionary<int, (int Offset, PdfStream Stream)>();

        while (!lexer.IsAtEnd)
        {
            lexer.SkipWhitespaceAndComments();
            if (lexer.IsAtEnd) break;

            int pos = lexer.Position;
            var t1 = lexer.NextToken();
            if (t1.Kind == PdfTokenKind.Eof) break;

            if (t1.Kind == PdfTokenKind.Integer)
            {
                int afterT1 = lexer.Position;
                var t2 = lexer.NextToken();
                if (t2.Kind == PdfTokenKind.Integer)
                {
                    var t3 = lexer.NextToken();
                    if (t3.Kind == PdfTokenKind.Keyword && t3.Slice(span).SequenceEqual("obj"u8))
                    {
                        long objNumLong = PdfLexer.ParseInt(t1.Slice(span));
                        long genLong = PdfLexer.ParseInt(t2.Slice(span));
                        if (objNumLong > 0 && objNumLong <= int.MaxValue && genLong >= 0 && genLong <= 65535)
                        {
                            int objNum = (int)objNumLong;
                            int gen = (int)genLong;
                            _xref[objNum] = new XRefEntry(1, pos, gen);
                            objFileOffsets[objNum] = pos;

                            PdfObject? val = null;
                            try
                            {
                                val = ReadValue(ref lexer);
                            }
                            catch (PdfLimitException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                _repairWarnings.Add($"Skipped malformed object {objNum} {gen} at offset {pos}: {ex.Message}");
                            }

                            if (val is not null)
                            {
                                _cache[objNum] = val;
                                if (val is PdfStream stm)
                                {
                                    string? stmType = stm.Dictionary.GetName("Type");
                                    if (stmType == "XRef")
                                        MergeTrailerFields(recoveredTrailer, stm.Dictionary);
                                    else if (stmType == "ObjStm")
                                        objStms[objNum] = (pos, stm);
                                }
                            }
                        }
                        continue;
                    }
                }
                lexer.Position = afterT1;
            }
            else if (t1.Kind == PdfTokenKind.Keyword && t1.Slice(span).SequenceEqual("trailer"u8))
            {
                try
                {
                    if (ReadValue(ref lexer) is PdfDictionary td)
                        MergeTrailerFields(recoveredTrailer, td);
                }
                catch (PdfLimitException)
                {
                    throw;
                }
                catch
                {
                    // Ignore malformed trailer during recovery
                }
            }
        }

        // Extract compressed objects from recovered /ObjStm streams (ordered by file offset so latest wins)
        if (objStms.Count > 0)
        {
            var orderedStms = new List<(int StmObjNum, int Offset, PdfStream Stream)>(objStms.Count);
            foreach (var kv in objStms)
                orderedStms.Add((kv.Key, kv.Value.Offset, kv.Value.Stream));
            orderedStms.Sort((a, b) => a.Offset.CompareTo(b.Offset));

            int loadedStmCount = 0;
            foreach (var (stmObjNum, stmOffset, stm) in orderedStms)
            {
                if (loadedStmCount >= _options.MaxObjectStreams)
                    throw new PdfLimitException(nameof(PdfParserOptions.MaxObjectStreams),
                        $"Object stream count exceeded limit of {_options.MaxObjectStreams}.");
                loadedStmCount++;

                var map = new Dictionary<int, PdfObject>();
                try
                {
                    ExtractObjectStream(stm, map);
                }
                catch (PdfLimitException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _repairWarnings.Add($"Failed to extract /ObjStm {stmObjNum}: {ex.Message}");
                    continue;
                }

                int idx = 0;
                foreach (var kv in map)
                {
                    if (!objFileOffsets.TryGetValue(kv.Key, out int existingOffset) || stmOffset >= existingOffset)
                    {
                        _cache[kv.Key] = kv.Value;
                        _xref[kv.Key] = new XRefEntry(2, stmObjNum, idx);
                        objFileOffsets[kv.Key] = stmOffset;
                    }
                    idx++;
                }
            }
        }

        // Populate objects into result
        int maxObjId = 0;
        foreach (var kv in _cache)
        {
            result.Objects[kv.Key] = kv.Value;
            if (kv.Key > maxObjId) maxObjId = kv.Key;
        }

        // Ensure /Root is valid; fall back to scanning for /Type /Catalog
        if (!HasValidRoot(recoveredTrailer, result.Objects))
        {
            int bestCatalogId = -1;
            int bestCatalogOffset = -1;
            foreach (var kv in result.Objects)
            {
                if (kv.Value is PdfDictionary dict && dict.GetName("Type") == "Catalog")
                {
                    int off = objFileOffsets.TryGetValue(kv.Key, out int o) ? o : 0;
                    if (off >= bestCatalogOffset)
                    {
                        bestCatalogOffset = off;
                        bestCatalogId = kv.Key;
                    }
                }
            }

            if (bestCatalogId > 0)
            {
                int gen = _xref.TryGetValue(bestCatalogId, out var xe) && xe.Type == 1 ? xe.Field3 : 0;
                recoveredTrailer["Root"] = new PdfIndirectRef(bestCatalogId, gen);
                _repairWarnings.Add($"Located /Root catalog at object {bestCatalogId} {gen} via /Type /Catalog scan.");
            }
        }

        if (!recoveredTrailer.ContainsKey("Size") && maxObjId > 0)
            recoveredTrailer.SetInt("Size", maxObjId + 1);

        result.Trailer = recoveredTrailer;
    }

    private static void MergeTrailerFields(PdfDictionary target, PdfDictionary source)
    {
        string[] keys = ["Root", "Info", "Encrypt", "ID", "Size"];
        foreach (string key in keys)
        {
            var val = source[key];
            if (val is not null)
                target[key] = val;
        }
    }

    private static bool HasValidRoot(PdfDictionary trailer, Dictionary<int, PdfObject> objects)
    {
        var root = trailer["Root"];
        if (root is PdfIndirectRef ir)
            return objects.TryGetValue(ir.ObjectNumber, out var target) && target is PdfDictionary;
        return root is PdfDictionary;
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
