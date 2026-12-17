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

        HashSet<int> liveIds = options.GarbageCollectUnusedObjects
            ? CollectReachable(objects, trailer)
            : new HashSet<int>(objects.Keys);

        var sortedIds = liveIds.OrderBy(x => x).ToList();
        int maxId = sortedIds.Count > 0 ? sortedIds[^1] : 0;

        WriteAscii($"%PDF-{options.Version}\n");
        if (options.WriteBinaryHeaderComment)
            WriteBytes(new byte[] { (byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n' });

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
        cleanTrailer.Remove("Prev");
        cleanTrailer.Remove("XRefStm");

        if (options.FileId is { Length: > 0 })
        {
            cleanTrailer["ID"] = new PdfArray(
                new PdfString(options.FileId.ToArray(), isHex: true),
                new PdfString(options.FileId.ToArray(), isHex: true));
        }
        else if (options.EnsureFileId && !HasValidFileId(cleanTrailer))
        {
            byte[] idBytes = ComputeDeterministicFileId(options.Version, maxId, xrefOffset, sortedIds.Count);
            cleanTrailer["ID"] = new PdfArray(
                new PdfString(idBytes, isHex: true),
                new PdfString(idBytes.ToArray(), isHex: true));
        }

        WriteAscii("trailer\n");
        WriteObject(cleanTrailer);
        WriteAscii($"\nstartxref\n{xrefOffset}\n%%EOF\n");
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
        PdfDictionary trailer)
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
            objects.Count > 0 ? objects.Keys.Max() : 0,
            (int)(trailer.GetInt("Size") ?? 1) - 1);

        var incTrailer = (PdfDictionary)trailer.DeepClone();
        incTrailer.SetInt("Size", maxObjId + 1);
        incTrailer.SetInt("Prev", previousStartXRef);
        incTrailer.Remove("XRefStm");

        WriteAscii("trailer\n");
        WriteObject(incTrailer);
        WriteAscii($"\nstartxref\n{newXrefOffset}\n%%EOF\n");
    }

    private void WriteObject(PdfObject obj)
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
                stm.Dictionary.SetInt("Length", stm.RawBytes.Length);
                WriteObject(stm.Dictionary);
                WriteAscii("\nstream\n");
                WriteBytes(stm.RawBytes);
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

    private void WriteByte(byte b)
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
