using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using PdfX.Core.IO;
using PdfX.Core.Syntax;

namespace PdfX.Core.Filters;

/// <summary>
/// Orchestrates PDF stream filter chains, abbreviated filter names, /DecodeParms alignment,
/// predictors, decompression limits, and pass-through image codecs.
/// </summary>
public static class PdfFilterPipeline
{
    public static PdfFilterDecodeResult Decode(PdfDictionary streamDict, byte[] rawBytes, PdfParserOptions? options = null) =>
        Decode(streamDict, (ReadOnlyMemory<byte>)rawBytes, options);

    public static PdfFilterDecodeResult Decode(PdfDictionary streamDict, ReadOnlyMemory<byte> rawMemory, PdfParserOptions? options = null)
    {
        options ??= PdfParserOptions.Default;

        var filterObj = streamDict["Filter"];
        if (filterObj is null)
            return new PdfFilterDecodeResult { Bytes = MaterializeBytes(rawMemory) };

        var filters = ParseFilters(filterObj);

        byte[]? current = null;
        for (int i = 0; i < filters.Count; i++)
        {
            string rawName = filters[i];
            string canonical = NormalizeFilterName(rawName);
            PdfDictionary? decodeParms = GetDecodeParms(streamDict, i);

            switch (canonical)
            {
                case "FlateDecode":
                    current = current is not null
                        ? FlateFilter.Decode(current, options)
                        : DecodeFlateFromMemory(rawMemory, options);
                    if (decodeParms is not null)
                        current = PdfPredictor.Decode(current, decodeParms, options);
                    break;

                case "LZWDecode":
                    bool earlyChange = (decodeParms?.GetInt("EarlyChange") ?? 1) != 0;
                    current = LzwFilter.Decode(current is not null ? current : rawMemory.Span, earlyChange, options);
                    if (decodeParms is not null)
                        current = PdfPredictor.Decode(current, decodeParms, options);
                    break;

                case "ASCIIHexDecode":
                    current = AsciiHexFilter.Decode(current is not null ? current : rawMemory.Span, options);
                    break;

                case "ASCII85Decode":
                    current = Ascii85Filter.Decode(current is not null ? current : rawMemory.Span, options);
                    break;

                case "RunLengthDecode":
                    current = RunLengthFilter.Decode(current is not null ? current : rawMemory.Span, options);
                    break;

                case "DCTDecode":
                case "JPXDecode":
                case "CCITTFaxDecode":
                case "JBIG2Decode":
                    return new PdfFilterDecodeResult
                    {
                        Bytes = current ?? MaterializeBytes(rawMemory),
                        HaltedAtFilter = canonical
                    };

                default:
                    throw new PdfFilterException(rawName, $"Unsupported PDF stream filter: '{rawName}'.");
            }
        }

        return new PdfFilterDecodeResult { Bytes = current ?? MaterializeBytes(rawMemory) };
    }

    public static PdfFilterDecodeResult Decode(PdfDictionary streamDict, ReadOnlySpan<byte> rawBytes, PdfParserOptions? options = null)
    {
        options ??= PdfParserOptions.Default;

        var filterObj = streamDict["Filter"];
        if (filterObj is null)
            return new PdfFilterDecodeResult { Bytes = rawBytes.IsEmpty ? Array.Empty<byte>() : rawBytes.ToArray() };

        var filters = ParseFilters(filterObj);

        byte[]? current = null;
        for (int i = 0; i < filters.Count; i++)
        {
            string rawName = filters[i];
            string canonical = NormalizeFilterName(rawName);
            PdfDictionary? decodeParms = GetDecodeParms(streamDict, i);

            switch (canonical)
            {
                case "FlateDecode":
                    current = current is not null
                        ? FlateFilter.Decode(current, options)
                        : DecodeFlateFromSpan(rawBytes, options);
                    if (decodeParms is not null)
                        current = PdfPredictor.Decode(current, decodeParms, options);
                    break;

                case "LZWDecode":
                    bool earlyChange = (decodeParms?.GetInt("EarlyChange") ?? 1) != 0;
                    current = LzwFilter.Decode(current is not null ? current : rawBytes, earlyChange, options);
                    if (decodeParms is not null)
                        current = PdfPredictor.Decode(current, decodeParms, options);
                    break;

                case "ASCIIHexDecode":
                    current = AsciiHexFilter.Decode(current is not null ? current : rawBytes, options);
                    break;

                case "ASCII85Decode":
                    current = Ascii85Filter.Decode(current is not null ? current : rawBytes, options);
                    break;

                case "RunLengthDecode":
                    current = RunLengthFilter.Decode(current is not null ? current : rawBytes, options);
                    break;

                case "DCTDecode":
                case "JPXDecode":
                case "CCITTFaxDecode":
                case "JBIG2Decode":
                    return new PdfFilterDecodeResult
                    {
                        Bytes = current ?? (rawBytes.IsEmpty ? Array.Empty<byte>() : rawBytes.ToArray()),
                        HaltedAtFilter = canonical
                    };

                default:
                    throw new PdfFilterException(rawName, $"Unsupported PDF stream filter: '{rawName}'.");
            }
        }

        return new PdfFilterDecodeResult { Bytes = current ?? (rawBytes.IsEmpty ? Array.Empty<byte>() : rawBytes.ToArray()) };
    }

    public static string NormalizeFilterName(string name) => name switch
    {
        "AHx" or "ASCIIHexDecode" => "ASCIIHexDecode",
        "A85" or "ASCII85Decode" => "ASCII85Decode",
        "LZW" or "LZWDecode" => "LZWDecode",
        "Fl" or "FlateDecode" => "FlateDecode",
        "RL" or "RunLengthDecode" => "RunLengthDecode",
        "DCT" or "DCTDecode" => "DCTDecode",
        "CCF" or "CCITTFaxDecode" => "CCITTFaxDecode",
        "JPXDecode" => "JPXDecode",
        "JBIG2Decode" => "JBIG2Decode",
        _ => name
    };

    private static List<string> ParseFilters(PdfObject filterObj)
    {
        var filters = new List<string>(2);
        if (filterObj is PdfName single)
        {
            filters.Add(single.Value);
        }
        else if (filterObj is PdfArray arr)
        {
            foreach (var item in arr.Items)
            {
                if (item is PdfName n)
                    filters.Add(n.Value);
            }
        }
        else
        {
            throw new PdfFilterException("Filter", "Invalid /Filter entry: expected a name or array of names.");
        }
        return filters;
    }

    private static byte[] MaterializeBytes(ReadOnlyMemory<byte> memory)
    {
        if (memory.IsEmpty)
            return Array.Empty<byte>();
        if (MemoryMarshal.TryGetArray(memory, out ArraySegment<byte> seg) &&
            seg.Array is not null &&
            seg.Offset == 0 &&
            seg.Count == seg.Array.Length)
        {
            return seg.Array;
        }
        return memory.ToArray();
    }

    private static byte[] DecodeFlateFromMemory(ReadOnlyMemory<byte> data, PdfParserOptions options)
    {
        if (data.IsEmpty)
            return Array.Empty<byte>();

        if (MemoryMarshal.TryGetArray(data, out ArraySegment<byte> seg) && seg.Array is not null)
        {
            if (seg.Offset == 0 && seg.Count == seg.Array.Length)
                return FlateFilter.Decode(seg.Array, options);

            return DecodeFlateSegment(seg.Array, seg.Offset, seg.Count, options);
        }

        return DecodeFlateFromSpan(data.Span, options);
    }

    private static byte[] DecodeFlateFromSpan(ReadOnlySpan<byte> data, PdfParserOptions options)
    {
        if (data.IsEmpty)
            return Array.Empty<byte>();

        byte[] rented = ArrayPool<byte>.Shared.Rent(data.Length);
        try
        {
            data.CopyTo(rented);
            return DecodeFlateSegment(rented, 0, data.Length, options);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static byte[] DecodeFlateSegment(byte[] buffer, int offset, int count, PdfParserOptions options)
    {
        try
        {
            using var input = new MemoryStream(buffer, offset, count, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            return ReadFlateWithLimits(zlib, count, options);
        }
        catch (PdfLimitException)
        {
            throw;
        }
        catch
        {
            try
            {
                using var input = new MemoryStream(buffer, offset, count, writable: false);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                return ReadFlateWithLimits(deflate, count, options);
            }
            catch (PdfLimitException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new PdfFilterException("FlateDecode", $"Failed to decompress FlateDecode stream: {ex.Message}", ex);
            }
        }
    }

    private static byte[] ReadFlateWithLimits(Stream stream, int inputBytes, PdfParserOptions options)
    {
        using var output = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
        long total = 0;
        try
        {
            while (true)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    break;

                total += read;
                if (total > options.MaxDecompressedBytes)
                    throw new PdfLimitException(nameof(PdfParserOptions.MaxDecompressedBytes),
                        $"FlateDecode output exceeded {options.MaxDecompressedBytes} bytes.");

                if (total >= options.MinBytesForRatioCheck && inputBytes > 0 &&
                    (double)total / inputBytes > options.MaxDecompressionRatio)
                {
                    throw new PdfLimitException(nameof(PdfParserOptions.MaxDecompressionRatio),
                        $"FlateDecode decompression ratio exceeded {options.MaxDecompressionRatio:F1}x.");
                }

                output.Write(buffer, 0, read);
            }

            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static PdfDictionary? GetDecodeParms(PdfDictionary streamDict, int index)
    {
        var parms = streamDict["DecodeParms"] ?? streamDict["DP"];
        if (parms is PdfDictionary d)
            return d;
        if (parms is PdfArray a && index < a.Count && a[index] is PdfDictionary ad)
            return ad;
        return null;
    }
}
