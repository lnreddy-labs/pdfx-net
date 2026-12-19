using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using PdfX.Core.Syntax;

namespace PdfX.Core.IO;

/// <summary>
/// Encodes ISO 32000-2 §7.5.7 compressed Object Streams (<c>/Type /ObjStm</c>)
/// and §7.5.8 Cross-Reference Streams (<c>/Type /XRef</c>).
/// </summary>
public static class PdfObjectStreamWriter
{
    private static readonly string[] CleanTrailerKeys = ["Root", "Info", "ID", "Encrypt"];

    /// <summary>
    /// Ensures the PDF header version is at least <c>1.5</c> as required for
    /// cross-reference streams and compressed object streams (ISO 32000-2 §7.5.7, §7.5.8).
    /// </summary>
    public static string EnsureMinimumPdf15Version(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return "1.5";

        ReadOnlySpan<char> span = version.AsSpan().Trim();
        int dot = span.IndexOf('.');
        if (dot <= 0 || dot >= span.Length - 1)
            return "1.5";

        if (!int.TryParse(span[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out int major) ||
            !int.TryParse(span[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int minor))
        {
            return "1.5";
        }

        if (major < 1 || (major == 1 && minor < 5))
            return "1.5";

        return span.ToString();
    }

    /// <summary>
    /// Returns <see langword="true"/> if an indirect object may be packed into a compressed
    /// <c>/Type /ObjStm</c> object stream per ISO 32000-2 §7.5.7.
    /// </summary>
    public static bool IsEligibleForObjectStream(
        int objectNumber,
        int generation,
        PdfObject obj,
        int? encryptObjectNumber = null,
        IReadOnlySet<int>? indirectLengthObjectNumbers = null)
    {
        if (objectNumber <= 0 || generation != 0)
            return false;

        if (encryptObjectNumber.HasValue && objectNumber == encryptObjectNumber.Value)
            return false;

        if (indirectLengthObjectNumbers is not null && indirectLengthObjectNumbers.Contains(objectNumber))
            return false;

        if (obj is PdfStream)
            return false;

        if (obj is PdfDictionary dict)
        {
            if (dict.ContainsKey("Linearized"))
                return false;

            string? typeName = dict.GetName("Type");
            if (typeName is "XRef" or "ObjStm")
                return false;
        }

        return true;
    }

    /// <summary>
    /// Builds an ISO 32000-2 §7.5.7 <c>/Type /ObjStm</c> stream containing the provided objects.
    /// </summary>
    public static PdfStream BuildObjectStream(
        IReadOnlyList<(int ObjectNumber, PdfObject Object)> entries,
        bool compress = true)
    {
        if (entries.Count == 0)
            throw new ArgumentException("Object stream must contain at least one object.", nameof(entries));

        var bodyBuffer = new ArrayBufferWriter<byte>(Math.Max(256, entries.Count * 64));
        var bodyWriter = new PdfWriter(bodyBuffer);
        var relativeOffsets = new int[entries.Count];

        for (int i = 0; i < entries.Count; i++)
        {
            relativeOffsets[i] = bodyBuffer.WrittenCount;
            bodyWriter.WriteObject(entries[i].Object);
            bodyWriter.WriteByte((byte)'\n');
        }

        var headerBuilder = new StringBuilder(entries.Count * 12);
        for (int i = 0; i < entries.Count; i++)
        {
            if (i > 0) headerBuilder.Append(' ');
            headerBuilder.Append(entries[i].ObjectNumber.ToString(CultureInfo.InvariantCulture));
            headerBuilder.Append(' ');
            headerBuilder.Append(relativeOffsets[i].ToString(CultureInfo.InvariantCulture));
        }
        headerBuilder.Append('\n');

        byte[] headerBytes = Encoding.ASCII.GetBytes(headerBuilder.ToString());
        int first = headerBytes.Length;

        byte[] plainBytes = new byte[first + bodyBuffer.WrittenCount];
        Buffer.BlockCopy(headerBytes, 0, plainBytes, 0, first);
        bodyBuffer.WrittenSpan.CopyTo(plainBytes.AsSpan(first));

        var dict = new PdfDictionary();
        dict.SetName("Type", "ObjStm");
        dict.SetInt("N", entries.Count);
        dict.SetInt("First", first);

        byte[] rawBytes;
        if (compress)
        {
            rawBytes = CompressFlate(plainBytes);
            dict.SetName("Filter", "FlateDecode");
        }
        else
        {
            rawBytes = plainBytes;
        }

        dict.SetInt("Length", rawBytes.Length);
        return new PdfStream(dict, rawBytes);
    }

    /// <summary>
    /// Builds an ISO 32000-2 §7.5.8 <c>/Type /XRef</c> cross-reference stream covering object IDs
    /// <c>0..xrefObjectNumber</c>, including the cross-reference stream's own entry.
    /// </summary>
    public static PdfStream BuildXRefStream(
        int xrefObjectNumber,
        long xrefObjectOffset,
        IReadOnlyDictionary<int, XRefEntry> entries,
        PdfDictionary trailerEntries,
        bool compress = true)
    {
        if (xrefObjectNumber <= 0)
            throw new ArgumentOutOfRangeException(nameof(xrefObjectNumber), "XRef stream object number must be positive.");
        if (xrefObjectOffset < 0)
            throw new ArgumentOutOfRangeException(nameof(xrefObjectOffset), "XRef stream offset cannot be negative.");

        int size = xrefObjectNumber + 1;

        long maxField2 = xrefObjectOffset;
        long maxField3 = 65535L; // Object 0 free entry uses generation 65535

        foreach (var kv in entries)
        {
            if (kv.Key <= 0 || kv.Key >= xrefObjectNumber) continue;
            if (kv.Value.Field2 > maxField2) maxField2 = kv.Value.Field2;
            if (kv.Value.Field3 > maxField3) maxField3 = kv.Value.Field3;
        }

        const int w1 = 1;
        int w2 = ComputeMinByteWidth(maxField2);
        int w3 = ComputeMinByteWidth(maxField3);
        int entrySize = w1 + w2 + w3;

        byte[] rawXRef = new byte[size * entrySize];
        int pos = 0;
        for (int id = 0; id < size; id++)
        {
            XRefEntry entry;
            if (id == 0)
                entry = new XRefEntry(0, 0, 65535);
            else if (id == xrefObjectNumber)
                entry = new XRefEntry(1, xrefObjectOffset, 0);
            else if (!entries.TryGetValue(id, out entry))
                entry = new XRefEntry(0, 0, 65535);

            rawXRef[pos] = entry.Type;
            WriteBigEndian(rawXRef, pos + w1, w2, entry.Field2);
            WriteBigEndian(rawXRef, pos + w1 + w2, w3, entry.Field3);
            pos += entrySize;
        }

        var dict = new PdfDictionary();
        dict.SetName("Type", "XRef");
        dict.SetInt("Size", size);
        dict["W"] = new PdfArray(new PdfInt(w1), new PdfInt(w2), new PdfInt(w3));

        foreach (string key in CleanTrailerKeys)
        {
            var val = trailerEntries[key];
            if (val is not null)
                dict[key] = val.DeepClone();
        }

        byte[] streamBytes;
        if (compress)
        {
            byte[] predicted = ApplyPngUpPredictor(rawXRef, entrySize);
            streamBytes = CompressFlate(predicted);
            dict.SetName("Filter", "FlateDecode");
            var decodeParms = new PdfDictionary();
            decodeParms.SetInt("Columns", entrySize);
            decodeParms.SetInt("Predictor", 12);
            dict["DecodeParms"] = decodeParms;
        }
        else
        {
            streamBytes = rawXRef;
        }

        dict.SetInt("Length", streamBytes.Length);
        return new PdfStream(dict, streamBytes);
    }

    /// <summary>
    /// Computes the minimal big-endian byte width (1..8) needed to encode an unsigned integer value.
    /// </summary>
    public static int ComputeMinByteWidth(long maxValue)
    {
        if (maxValue <= 0xFFL) return 1;
        if (maxValue <= 0xFFFFL) return 2;
        if (maxValue <= 0xFFFFFFL) return 3;
        if (maxValue <= 0xFFFFFFFFL) return 4;
        if (maxValue <= 0xFFFFFFFFFFL) return 5;
        if (maxValue <= 0xFFFFFFFFFFFFL) return 6;
        if (maxValue <= 0xFFFFFFFFFFFFFFL) return 7;
        return 8;
    }

    internal static byte[] CompressFlate(ReadOnlySpan<byte> plainBytes)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(plainBytes);
        return ms.ToArray();
    }

    internal static byte[] ApplyPngUpPredictor(byte[] raw, int rowBytes)
    {
        int rows = raw.Length / rowBytes;
        int stride = rowBytes + 1;
        var encoded = new byte[rows * stride];

        for (int r = 0; r < rows; r++)
        {
            int srcRow = r * rowBytes;
            int dstRow = r * stride;
            encoded[dstRow] = 2; // PNG Up filter (Predictor 12)

            if (r == 0)
            {
                Buffer.BlockCopy(raw, srcRow, encoded, dstRow + 1, rowBytes);
            }
            else
            {
                int prevRow = (r - 1) * rowBytes;
                for (int c = 0; c < rowBytes; c++)
                    encoded[dstRow + 1 + c] = unchecked((byte)(raw[srcRow + c] - raw[prevRow + c]));
            }
        }

        return encoded;
    }

    private static void WriteBigEndian(byte[] buffer, int offset, int width, long value)
    {
        for (int i = width - 1; i >= 0; i--)
        {
            buffer[offset + i] = (byte)(value & 0xFF);
            value >>= 8;
        }
    }
}
