using System.Buffers;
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

        var sortedIds = liveIds.Where(id => id > 0).OrderBy(x => x).ToList();
        int maxId = sortedIds.Count > 0 ? sortedIds[^1] : 0;

        WriteAscii($"%PDF-{effectiveVersion}\n");
        if (options.WriteBinaryHeaderComment)
            WriteBytes(new byte[] { (byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n' });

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
            WriteAscii($"{id} 0 obj\n");
            WriteObject(obj);
            WriteAscii("\nendobj\n");
        }

        long xrefOffset = _bytesWritten;
        WriteAscii("xref\n");
        WriteAscii($"0 {maxId + 1}\n");
        WriteAscii("0000000000 65535 f \n");

        for (int id = 1; id <= maxId; id++)
        {
            if (offsets.TryGetValue(id, out long off))
                WriteAscii($"{off:D10} 00000 n \n");
            else
                WriteAscii("0000000000 65535 f \n");
        }

        var cleanTrailer = (PdfDictionary)trailer.DeepClone();
        cleanTrailer.SetInt("Size", maxId + 1);
        RemoveXRefStreamKeys(cleanTrailer);
        cleanTrailer.Remove("Prev");
        cleanTrailer.Remove("XRefStm");

        ApplyFileId(cleanTrailer, options, effectiveVersion, maxId, xrefOffset, sortedIds.Count);

        WriteAscii("trailer\n");
        WriteObject(cleanTrailer);
        WriteAscii($"\nstartxref\n{xrefOffset}\n%%EOF\n");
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
            WriteAscii($"{id} 0 obj\n");
            WriteObject(obj);
            WriteAscii("\nendobj\n");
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

                WriteAscii($"{objStmId} 0 obj\n");
                WriteObject(objStm);
                WriteAscii("\nendobj\n");

                for (int idx = 0; idx < chunk.Count; idx++)
                    xrefEntries[chunk[idx].ObjectNumber] = new XRefEntry(2, objStmId, idx);
            }
        }

        int xrefObjId = nextSyntheticId++;
        long xrefOffset = _bytesWritten;

        var trailerEntries = new PdfDictionary();
        foreach (string key in new[] { "Root", "Info", "ID", "Encrypt" })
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

        WriteAscii($"{xrefObjId} 0 obj\n");
        WriteObject(xrefStream);
        WriteAscii("\nendobj\n");
        WriteAscii($"startxref\n{xrefOffset}\n%%EOF\n");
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

        var sortedDirty = dirtyObjectIds
            .Where(objects.ContainsKey)
            .OrderBy(id => id)
            .ToList();

        var offsets = new Dictionary<int, long>(sortedDirty.Count);
        foreach (int id in sortedDirty)
        {
            offsets[id] = _bytesWritten;
            WriteAscii($"{id} 0 obj\n");
            WriteObject(objects[id]);
            WriteAscii("\nendobj\n");
        }

        long newXrefOffset = _bytesWritten;
        WriteAscii("xref\n");

        // Emit contiguous XRef subsections for dirty IDs
        int i = 0;
        while (i < sortedDirty.Count)
        {
            int start = sortedDirty[i];
            int count = 1;
            while (i + count < sortedDirty.Count && sortedDirty[i + count] == start + count)
                count++;

            WriteAscii($"{start} {count}\n");
            for (int k = 0; k < count; k++)
            {
                long off = offsets[start + k];
                WriteAscii($"{off:D10} 00000 n \n");
            }
            i += count;
        }

        int maxObjId = Math.Max(
            Math.Max(
                objects.Count > 0 ? objects.Keys.Max() : 0,
                (int)(trailer.GetInt("Size") ?? 1) - 1),
            minMaxObjectId);

        var incTrailer = (PdfDictionary)trailer.DeepClone();
        RemoveXRefStreamKeys(incTrailer);
        incTrailer.SetInt("Size", maxObjId + 1);
        incTrailer.SetInt("Prev", previousStartXRef);
        incTrailer.Remove("XRefStm");

        WriteAscii("trailer\n");
        WriteObject(incTrailer);
        WriteAscii($"\nstartxref\n{newXrefOffset}\n%%EOF\n");
    }

    internal void WriteObject(PdfObject obj)
    {
        switch (obj)
        {
            case PdfNull:
                WriteAscii("null");
                break;
            case PdfBool b:
                WriteAscii(b.Value ? "true" : "false");
                break;
            case PdfInt i:
                WriteAscii(i.Value.ToString(CultureInfo.InvariantCulture));
                break;
            case PdfReal r:
                WriteAscii(FormatReal(r.Value));
                break;
            case PdfName n:
                WriteName(n.Value);
                break;
            case PdfString s:
                WriteString(s);
                break;
            case PdfIndirectRef ir:
                WriteAscii($"{ir.ObjectNumber} {ir.Generation} R");
                break;
            case PdfArray arr:
                WriteAscii("[");
                for (int i = 0; i < arr.Count; i++)
                {
                    if (i > 0) WriteAscii(" ");
                    WriteObject(arr[i]);
                }
                WriteAscii("]");
                break;
            case PdfDictionary dict:
                WriteAscii("<<");
                foreach (var kv in dict.Entries.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    WriteName(kv.Key);
                    WriteAscii(" ");
                    WriteObject(kv.Value);
                    WriteAscii(" ");
                }
                WriteAscii(">>");
                break;
            case PdfStream stm:
                var rawSpan = stm.RawMemory.Span;
                stm.Dictionary.SetInt("Length", rawSpan.Length);
                WriteObject(stm.Dictionary);
                WriteAscii("\nstream\n");
                WriteBytes(rawSpan);
                WriteAscii("\nendstream");
                break;
        }
    }

    private void WriteName(string name)
    {
        WriteAscii("/");
        foreach (char ch in name)
        {
            byte b = (byte)ch;
            if (b < 0x21 || b > 0x7E || b == (byte)'#' || PdfLexer.IsDelimiter(b))
                WriteAscii($"#{b:X2}");
            else
                WriteByte(b);
        }
    }

    private void WriteString(PdfString s)
    {
        if (s.IsHex)
        {
            WriteAscii("<");
            foreach (byte b in s.Bytes) WriteAscii(b.ToString("X2"));
            WriteAscii(">");
            return;
        }

        WriteAscii("(");
        foreach (byte b in s.Bytes)
        {
            switch (b)
            {
                case (byte)'(': WriteAscii("\\("); break;
                case (byte)')': WriteAscii("\\)"); break;
                case (byte)'\\': WriteAscii("\\\\"); break;
                case (byte)'\n': WriteAscii("\\n"); break;
                case (byte)'\r': WriteAscii("\\r"); break;
                default: WriteByte(b); break;
            }
        }
        WriteAscii(")");
    }

    private static string FormatReal(double value) =>
        Math.Abs(value) < 1e-9 ? "0" : value.ToString("0.####", CultureInfo.InvariantCulture);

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
                    foreach (var kv in d.Entries) queue.Enqueue(kv.Value);
                    break;
                case PdfStream stm:
                    queue.Enqueue(stm.Dictionary);
                    break;
            }
        }
        return visited;
    }
}
