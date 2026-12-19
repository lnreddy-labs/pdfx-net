using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PdfX.Core.Syntax;

namespace PdfX.Core.IO;

public sealed class PdfSaveOptions
{
    public string Version { get; set; } = "1.7";
    public bool GarbageCollectUnusedObjects { get; set; } = true;
    public bool Deterministic { get; set; } = true;
    public bool CompressStreams { get; set; } = true;

    /// <summary>
    /// When true and original bytes + valid startxref are available, appends only dirty/added objects
    /// leaving original PDF bytes byte-for-byte intact (preserving prior signatures &amp; audit trail).
    /// </summary>
    public bool Incremental { get; set; } = false;

    /// <summary>
    /// Automatically falls back to a full rewrite if damaged XRef/object generation headers were detected.
    /// </summary>
    public bool AutoFallbackOnDamagedXRef { get; set; } = true;

    /// <summary>
    /// Writes the PDF 4-byte high-bit binary comment (<c>%&#xE2;&#xE3;&#xCF;&#xD3;</c>) immediately after the <c>%PDF-x.y</c> header.
    /// Required by ISO 19005-2 (PDF/A-2b) when the file contains binary data.
    /// </summary>
    public bool WriteBinaryHeaderComment { get; set; } = true;

    /// <summary>
    /// When true, ensures the trailer contains a valid 2-element <c>/ID</c> array of identical-length hex strings
    /// if one is not already present on the document trailer.
    /// </summary>
    public bool EnsureFileId { get; set; } = false;

    /// <summary>
    /// Optional explicit file identifier bytes (written as both elements of trailer <c>/ID</c> when provided).
    /// </summary>
    public byte[]? FileId { get; set; }

    /// <summary>
    /// When true, packs eligible indirect objects into compressed <c>/Type /ObjStm</c> streams
    /// and writes a PDF 1.5+ <c>/Type /XRef</c> cross-reference stream (auto-enabling <see cref="UseXRefStream"/>).
    /// </summary>
    public bool UseObjectStreams { get; set; } = false;

    /// <summary>
    /// When true, writes a PDF 1.5+ <c>/Type /XRef</c> cross-reference stream instead of a classic
    /// ASCII <c>xref</c> table and <c>trailer</c> dictionary.
    /// </summary>
    public bool UseXRefStream { get; set; } = false;

    /// <summary>
    /// Maximum number of indirect objects packed into each <c>/Type /ObjStm</c> stream when
    /// <see cref="UseObjectStreams"/> is enabled.
    /// </summary>
    public int MaxObjectsPerObjectStream { get; set; } = 100;
}

/// <summary>
/// High-throughput, deterministic PDF writer supporting both full mark-and-sweep rewrites
/// and byte-preserving incremental saves (/Prev XRef chain).
/// </summary>
public sealed class PdfWriter
{
    private static readonly byte[] BinaryHeaderComment = [(byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n'];
    private static readonly string[] XRefTrailerKeys = ["Root", "Info", "ID", "Encrypt"];
    private static ReadOnlySpan<byte> HexDigits => "0123456789ABCDEF"u8;

    private sealed class DictionaryEntryKeyComparer : IComparer<KeyValuePair<string, PdfObject>>
    {
        public static readonly DictionaryEntryKeyComparer Instance = new();

        public int Compare(KeyValuePair<string, PdfObject> x, KeyValuePair<string, PdfObject> y) =>
            string.CompareOrdinal(x.Key, y.Key);
    }

    private readonly IBufferWriter<byte> _output;
    private long _bytesWritten;

    public PdfWriter(IBufferWriter<byte> output) => _output = output;

    public void WriteDocument(
        IReadOnlyDictionary<int, PdfObject> objects,
        PdfDictionary trailer,
        PdfSaveOptions? options = null)
    {
        options ??= new PdfSaveOptions();

        bool useObjectStreams = options.UseObjectStreams;
        bool useXRefStream = options.UseXRefStream || useObjectStreams;
        string effectiveVersion = useXRefStream
            ? PdfObjectStreamWriter.EnsureMinimumPdf15Version(options.Version)
            : options.Version;

        HashSet<int> liveIds = options.GarbageCollectUnusedObjects
            ? CollectReachable(objects, trailer)
            : new HashSet<int>(objects.Keys);

        var sortedIds = new List<int>(liveIds.Count);
        foreach (int id in liveIds)
        {
            if (id > 0) sortedIds.Add(id);
        }
        sortedIds.Sort();
        int maxId = sortedIds.Count > 0 ? sortedIds[^1] : 0;

        WriteBytes("%PDF-"u8);
        WriteAscii(effectiveVersion);
        WriteByte((byte)'\n');
        if (options.WriteBinaryHeaderComment)
            WriteBytes(BinaryHeaderComment);

        if (useXRefStream)
        {
            WriteDocumentWithXRefStream(objects, trailer, options, effectiveVersion, sortedIds, maxId, useObjectStreams);
            return;
        }

        var offsets = new Dictionary<int, long>(sortedIds.Count);
        foreach (int id in sortedIds)
        {
            if (!objects.TryGetValue(id, out var obj)) continue;
            offsets[id] = _bytesWritten;
            WriteObjHeader(id);
            WriteObject(obj);
            WriteBytes("\nendobj\n"u8);
        }

        long xrefOffset = _bytesWritten;
        WriteBytes("xref\n0 "u8);
        WriteInt(maxId + 1);
        WriteBytes("\n0000000000 65535 f \n"u8);

        for (int id = 1; id <= maxId; id++)
        {
            if (offsets.TryGetValue(id, out long off))
                WriteXRefInUseEntry(off);
            else
                WriteBytes("0000000000 65535 f \n"u8);
        }

        var cleanTrailer = (PdfDictionary)trailer.DeepClone();
        cleanTrailer.SetInt("Size", maxId + 1);
        RemoveXRefStreamKeys(cleanTrailer);
        cleanTrailer.Remove("Prev");
        cleanTrailer.Remove("XRefStm");

        ApplyFileId(cleanTrailer, options, effectiveVersion, maxId, xrefOffset, sortedIds.Count);

        WriteBytes("trailer\n"u8);
        WriteObject(cleanTrailer);
        WriteBytes("\nstartxref\n"u8);
        WriteInt(xrefOffset);
        WriteBytes("\n%%EOF\n"u8);
    }

    private void WriteDocumentWithXRefStream(
        IReadOnlyDictionary<int, PdfObject> objects,
        PdfDictionary trailer,
        PdfSaveOptions options,
        string effectiveVersion,
        List<int> sortedIds,
        int maxLiveId,
        bool useObjectStreams)
    {
        int? encryptObjId = trailer["Encrypt"] is PdfIndirectRef encRef ? encRef.ObjectNumber : null;
        HashSet<int>? indirectLengthIds = useObjectStreams ? CollectIndirectStreamLengthIds(objects, sortedIds) : null;

        var uncompressed = new List<(int ObjectNumber, PdfObject Object)>(sortedIds.Count);
        var compressed = new List<(int ObjectNumber, PdfObject Object)>(useObjectStreams ? sortedIds.Count : 0);

        foreach (int id in sortedIds)
        {
            if (!objects.TryGetValue(id, out var obj)) continue;

            if (useObjectStreams && PdfObjectStreamWriter.IsEligibleForObjectStream(id, 0, obj, encryptObjId, indirectLengthIds))
                compressed.Add((id, obj));
            else
                uncompressed.Add((id, obj));
        }

        var xrefEntries = new Dictionary<int, XRefEntry>(sortedIds.Count + 8);

        foreach (var (id, obj) in uncompressed)
        {
            long offset = _bytesWritten;
            xrefEntries[id] = new XRefEntry(1, offset, 0);
            WriteObjHeader(id);
            WriteObject(obj);
            WriteBytes("\nendobj\n"u8);
        }

        int nextSyntheticId = maxLiveId + 1;

        if (compressed.Count > 0)
        {
            int maxPerStream = Math.Max(1, options.MaxObjectsPerObjectStream);
            for (int start = 0; start < compressed.Count; start += maxPerStream)
            {
                int count = Math.Min(maxPerStream, compressed.Count - start);
                var chunk = compressed.GetRange(start, count);
                int objStmId = nextSyntheticId++;

                var objStm = PdfObjectStreamWriter.BuildObjectStream(chunk, options.CompressStreams);
                long stmOffset = _bytesWritten;
                xrefEntries[objStmId] = new XRefEntry(1, stmOffset, 0);

                WriteObjHeader(objStmId);
                WriteObject(objStm);
                WriteBytes("\nendobj\n"u8);

                for (int idx = 0; idx < chunk.Count; idx++)
                    xrefEntries[chunk[idx].ObjectNumber] = new XRefEntry(2, objStmId, idx);
            }
        }

        int xrefObjId = nextSyntheticId++;
        long xrefOffset = _bytesWritten;

        var trailerEntries = new PdfDictionary();
        foreach (string key in XRefTrailerKeys)
        {
            var val = trailer[key];
            if (val is not null)
                trailerEntries[key] = val.DeepClone();
        }
        ApplyFileId(trailerEntries, options, effectiveVersion, xrefObjId, xrefOffset, sortedIds.Count);

        var xrefStream = PdfObjectStreamWriter.BuildXRefStream(
            xrefObjId,
            xrefOffset,
            xrefEntries,
            trailerEntries,
            options.CompressStreams);

        WriteObjHeader(xrefObjId);
        WriteObject(xrefStream);
        WriteBytes("\nendobj\nstartxref\n"u8);
        WriteInt(xrefOffset);
        WriteBytes("\n%%EOF\n"u8);
    }

    /// <summary>
    /// Appends only modified/added indirect objects after the untouched original PDF byte stream,
    /// linked back to the previous cross-reference table via trailer /Prev.
    /// </summary>
    public void WriteIncrementalUpdate(
        ReadOnlySpan<byte> originalBytes,
        long previousStartXRef,
        IReadOnlyDictionary<int, PdfObject> objects,
        IReadOnlySet<int> dirtyObjectIds,
        PdfDictionary trailer) =>
        WriteIncrementalUpdate(originalBytes, previousStartXRef, objects, dirtyObjectIds, trailer, minMaxObjectId: 0);

    internal void WriteIncrementalUpdate(
        ReadOnlySpan<byte> originalBytes,
        long previousStartXRef,
        IReadOnlyDictionary<int, PdfObject> objects,
        IReadOnlySet<int> dirtyObjectIds,
        PdfDictionary trailer,
        int minMaxObjectId)
    {
        // 1. Copy original bytes byte-for-byte intact
        WriteBytes(originalBytes);
        if (originalBytes.Length > 0 && originalBytes[^1] != (byte)'\n')
            WriteByte((byte)'\n');

        var sortedDirty = new List<int>(dirtyObjectIds.Count);
        foreach (int id in dirtyObjectIds)
        {
            if (objects.ContainsKey(id))
                sortedDirty.Add(id);
        }
        sortedDirty.Sort();

        var offsets = new Dictionary<int, long>(sortedDirty.Count);
        foreach (int id in sortedDirty)
        {
            offsets[id] = _bytesWritten;
            WriteObjHeader(id);
            WriteObject(objects[id]);
            WriteBytes("\nendobj\n"u8);
        }

        long newXrefOffset = _bytesWritten;
        WriteBytes("xref\n"u8);

        // Emit contiguous XRef subsections for dirty IDs
        int i = 0;
        while (i < sortedDirty.Count)
        {
            int start = sortedDirty[i];
            int count = 1;
            while (i + count < sortedDirty.Count && sortedDirty[i + count] == start + count)
                count++;

            WriteInt(start);
            WriteByte((byte)' ');
            WriteInt(count);
            WriteByte((byte)'\n');
            for (int k = 0; k < count; k++)
                WriteXRefInUseEntry(offsets[start + k]);
            i += count;
        }

        int maxExistingKey = 0;
        foreach (int key in objects.Keys)
        {
            if (key > maxExistingKey) maxExistingKey = key;
        }

        int maxObjId = Math.Max(
            Math.Max(maxExistingKey, (int)(trailer.GetInt("Size") ?? 1) - 1),
            minMaxObjectId);

        var incTrailer = (PdfDictionary)trailer.DeepClone();
        RemoveXRefStreamKeys(incTrailer);
        incTrailer.SetInt("Size", maxObjId + 1);
        incTrailer.SetInt("Prev", previousStartXRef);
        incTrailer.Remove("XRefStm");

        WriteBytes("trailer\n"u8);
        WriteObject(incTrailer);
        WriteBytes("\nstartxref\n"u8);
        WriteInt(newXrefOffset);
        WriteBytes("\n%%EOF\n"u8);
    }

    internal void WriteObject(PdfObject obj)
    {
        switch (obj)
        {
            case PdfNull:
                WriteBytes("null"u8);
                break;
            case PdfBool b:
                WriteBytes(b.Value ? "true"u8 : "false"u8);
                break;
            case PdfInt i:
                WriteInt(i.Value);
                break;
            case PdfReal r:
                WriteReal(r.Value);
                break;
            case PdfName n:
                WriteName(n.Value);
                break;
            case PdfString s:
                WriteString(s);
                break;
            case PdfIndirectRef ir:
                WriteInt(ir.ObjectNumber);
                WriteByte((byte)' ');
                WriteInt(ir.Generation);
                WriteBytes(" R"u8);
                break;
            case PdfArray arr:
                WriteByte((byte)'[');
                for (int i = 0; i < arr.Count; i++)
                {
                    if (i > 0) WriteByte((byte)' ');
                    WriteObject(arr[i]);
                }
                WriteByte((byte)']');
                break;
            case PdfDictionary dict:
                WriteDictionary(dict);
                break;
            case PdfStream stm:
                var rawSpan = stm.RawMemory.Span;
                stm.Dictionary.SetInt("Length", rawSpan.Length);
                WriteDictionary(stm.Dictionary);
                WriteBytes("\nstream\n"u8);
                WriteBytes(rawSpan);
                WriteBytes("\nendstream"u8);
                break;
        }
    }

    private void WriteDictionary(PdfDictionary dict)
    {
        WriteBytes("<<"u8);
        int count = dict.Count;
        if (count == 0)
        {
            WriteBytes(">>"u8);
            return;
        }

        if (count == 1)
        {
            if (dict.Entries is Dictionary<string, PdfObject> concreteSingle)
            {
                foreach (var kv in concreteSingle)
                {
                    WriteName(kv.Key);
                    WriteByte((byte)' ');
                    WriteObject(kv.Value);
                    WriteByte((byte)' ');
                }
            }
            else
            {
                foreach (var kv in dict.Entries)
                {
                    WriteName(kv.Key);
                    WriteByte((byte)' ');
                    WriteObject(kv.Value);
                    WriteByte((byte)' ');
                }
            }
            WriteBytes(">>"u8);
            return;
        }

        if (count == 2)
        {
            KeyValuePair<string, PdfObject> first = default;
            KeyValuePair<string, PdfObject> second = default;
            int idx = 0;
            if (dict.Entries is Dictionary<string, PdfObject> concretePair)
            {
                foreach (var kv in concretePair)
                {
                    if (idx == 0) first = kv;
                    else second = kv;
                    idx++;
                }
            }
            else
            {
                foreach (var kv in dict.Entries)
                {
                    if (idx == 0) first = kv;
                    else second = kv;
                    idx++;
                }
            }

            if (string.CompareOrdinal(first.Key, second.Key) > 0)
                (first, second) = (second, first);

            WriteName(first.Key);
            WriteByte((byte)' ');
            WriteObject(first.Value);
            WriteByte((byte)' ');
            WriteName(second.Key);
            WriteByte((byte)' ');
            WriteObject(second.Value);
            WriteByte((byte)' ');
            WriteBytes(">>"u8);
            return;
        }

        var rented = ArrayPool<KeyValuePair<string, PdfObject>>.Shared.Rent(count);
        int populated = 0;
        try
        {
            if (dict.Entries is Dictionary<string, PdfObject> concreteDict)
            {
                foreach (var kv in concreteDict)
                    rented[populated++] = kv;
            }
            else
            {
                foreach (var kv in dict.Entries)
                    rented[populated++] = kv;
            }

            if (populated <= 16)
            {
                for (int a = 1; a < populated; a++)
                {
                    var item = rented[a];
                    int b = a - 1;
                    while (b >= 0 && string.CompareOrdinal(rented[b].Key, item.Key) > 0)
                    {
                        rented[b + 1] = rented[b];
                        b--;
                    }
                    rented[b + 1] = item;
                }
            }
            else
            {
                Array.Sort(rented, 0, populated, DictionaryEntryKeyComparer.Instance);
            }

            for (int k = 0; k < populated; k++)
            {
                WriteName(rented[k].Key);
                WriteByte((byte)' ');
                WriteObject(rented[k].Value);
                WriteByte((byte)' ');
            }
        }
        finally
        {
            Array.Clear(rented, 0, populated);
            ArrayPool<KeyValuePair<string, PdfObject>>.Shared.Return(rented);
        }

        WriteBytes(">>"u8);
    }

    private void WriteName(string name)
    {
        WriteByte((byte)'/');
        ReadOnlySpan<byte> hex = HexDigits;
        for (int i = 0; i < name.Length; i++)
        {
            byte b = (byte)name[i];
            if (b < 0x21 || b > 0x7E || b == (byte)'#' || PdfLexer.IsDelimiter(b))
            {
                var span = _output.GetSpan(3);
                span[0] = (byte)'#';
                span[1] = hex[b >> 4];
                span[2] = hex[b & 0xF];
                _output.Advance(3);
                _bytesWritten += 3;
            }
            else
            {
                WriteByte(b);
            }
        }
    }

    private void WriteString(PdfString s)
    {
        byte[] bytes = s.Bytes;
        if (s.IsHex)
        {
            int total = bytes.Length * 2 + 2;
            var span = _output.GetSpan(total);
            ReadOnlySpan<byte> hex = HexDigits;
            int pos = 0;
            span[pos++] = (byte)'<';
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                span[pos++] = hex[b >> 4];
                span[pos++] = hex[b & 0xF];
            }
            span[pos++] = (byte)'>';
            _output.Advance(pos);
            _bytesWritten += pos;
            return;
        }

        WriteByte((byte)'(');
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            switch (b)
            {
                case (byte)'(': WriteBytes("\\("u8); break;
                case (byte)')': WriteBytes("\\)"u8); break;
                case (byte)'\\': WriteBytes("\\\\"u8); break;
                case (byte)'\n': WriteBytes("\\n"u8); break;
                case (byte)'\r': WriteBytes("\\r"u8); break;
                default: WriteByte(b); break;
            }
        }
        WriteByte((byte)')');
    }

    private void WriteObjHeader(int id)
    {
        WriteInt(id);
        WriteBytes(" 0 obj\n"u8);
    }

    private void WriteXRefInUseEntry(long off)
    {
        if ((ulong)off <= 9_999_999_999UL)
        {
            var span = _output.GetSpan(20);
            long v = off;
            for (int pos = 9; pos >= 0; pos--)
            {
                v = Math.DivRem(v, 10, out long rem);
                span[pos] = (byte)('0' + rem);
            }
            " 00000 n \n"u8.CopyTo(span.Slice(10));
            _output.Advance(20);
            _bytesWritten += 20;
            return;
        }

        WriteAscii($"{off:D10} 00000 n \n");
    }

    private void WriteInt(long value)
    {
        var span = _output.GetSpan(24);
        if (Utf8Formatter.TryFormat(value, span, out int written))
        {
            _output.Advance(written);
            _bytesWritten += written;
            return;
        }

        WriteAscii(value.ToString(CultureInfo.InvariantCulture));
    }

    private void WriteReal(double value)
    {
        if (Math.Abs(value) < 1e-9)
        {
            WriteByte((byte)'0');
            return;
        }

        Span<char> chars = stackalloc char[32];
        if (value.TryFormat(chars, out int written, "0.####", CultureInfo.InvariantCulture))
        {
            var span = _output.GetSpan(written);
            for (int i = 0; i < written; i++)
                span[i] = (byte)chars[i];
            _output.Advance(written);
            _bytesWritten += written;
            return;
        }

        WriteAscii(value.ToString("0.####", CultureInfo.InvariantCulture));
    }

    private void WriteAscii(string text)
    {
        var span = _output.GetSpan(text.Length);
        int count = Encoding.ASCII.GetBytes(text, span);
        _output.Advance(count);
        _bytesWritten += count;
    }

    internal void WriteByte(byte b)
    {
        var span = _output.GetSpan(1);
        span[0] = b;
        _output.Advance(1);
        _bytesWritten++;
    }

    private void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        var span = _output.GetSpan(bytes.Length);
        bytes.CopyTo(span);
        _output.Advance(bytes.Length);
        _bytesWritten += bytes.Length;
    }

    private static void ApplyFileId(
        PdfDictionary targetTrailer,
        PdfSaveOptions options,
        string version,
        int maxId,
        long xrefOffset,
        int liveCount)
    {
        if (options.FileId is { Length: > 0 })
        {
            targetTrailer["ID"] = new PdfArray(
                new PdfString(options.FileId.ToArray(), isHex: true),
                new PdfString(options.FileId.ToArray(), isHex: true));
        }
        else if (options.EnsureFileId && !HasValidFileId(targetTrailer))
        {
            byte[] idBytes = ComputeDeterministicFileId(version, maxId, xrefOffset, liveCount);
            targetTrailer["ID"] = new PdfArray(
                new PdfString(idBytes, isHex: true),
                new PdfString(idBytes.ToArray(), isHex: true));
        }
    }

    private static void RemoveXRefStreamKeys(PdfDictionary dict)
    {
        dict.Remove("Type");
        dict.Remove("W");
        dict.Remove("Index");
        dict.Remove("Filter");
        dict.Remove("DecodeParms");
        dict.Remove("Length");
    }

    private static HashSet<int>? CollectIndirectStreamLengthIds(
        IReadOnlyDictionary<int, PdfObject> objects,
        List<int> sortedIds)
    {
        HashSet<int>? result = null;
        foreach (int id in sortedIds)
        {
            if (objects.TryGetValue(id, out var obj) &&
                obj is PdfStream stm &&
                stm.Dictionary["Length"] is PdfIndirectRef lenRef)
            {
                result ??= [];
                result.Add(lenRef.ObjectNumber);
            }
        }
        return result;
    }

    private static bool HasValidFileId(PdfDictionary trailer) =>
        trailer["ID"] is PdfArray arr &&
        arr.Count == 2 &&
        arr[0] is PdfString s0 &&
        arr[1] is PdfString s1 &&
        s0.Bytes.Length > 0 &&
        s0.Bytes.Length == s1.Bytes.Length;

    private static byte[] ComputeDeterministicFileId(string version, int maxId, long xrefOffset, int liveCount)
    {
        string seed = $"PdfX|{version}|{maxId}|{xrefOffset}|{liveCount}";
        return SHA256.HashData(Encoding.ASCII.GetBytes(seed))[..16];
    }

    private static HashSet<int> CollectReachable(IReadOnlyDictionary<int, PdfObject> objects, PdfDictionary trailer)
    {
        var visited = new HashSet<int>();
        var queue = new Queue<PdfObject>();
        queue.Enqueue(trailer);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            switch (cur)
            {
                case PdfIndirectRef ir:
                    if (visited.Add(ir.ObjectNumber) && objects.TryGetValue(ir.ObjectNumber, out var target))
                        queue.Enqueue(target);
                    break;
                case PdfArray arr:
                    foreach (var item in arr.Items) queue.Enqueue(item);
                    break;
                case PdfDictionary d:
                    if (d.Entries is Dictionary<string, PdfObject> concreteDict)
                    {
                        foreach (var kv in concreteDict) queue.Enqueue(kv.Value);
                    }
                    else
                    {
                        foreach (var kv in d.Entries) queue.Enqueue(kv.Value);
                    }
                    break;
                case PdfStream stm:
                    queue.Enqueue(stm.Dictionary);
                    break;
            }
        }
        return visited;
    }
}
