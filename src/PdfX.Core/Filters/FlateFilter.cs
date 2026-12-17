using System.IO.Compression;
using PdfX.Core.IO;

namespace PdfX.Core.Filters;

/// <summary>
/// FlateDecode (Fl) filter per ISO 32000-1 Section 7.4.4 with streaming decompression bomb limits.
/// </summary>
public static class FlateFilter
{
    public static byte[] Decode(byte[] data, PdfParserOptions? options = null)
    {
        options ??= PdfParserOptions.Default;
        if (data.Length == 0)
            return Array.Empty<byte>();

        try
        {
            using var input = new MemoryStream(data, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            return ReadWithLimits(zlib, data.Length, options);
        }
        catch (PdfLimitException)
        {
            throw;
        }
        catch
        {
            try
            {
                using var input = new MemoryStream(data, writable: false);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                return ReadWithLimits(deflate, data.Length, options);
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

    private static byte[] ReadWithLimits(Stream stream, int inputBytes, PdfParserOptions options)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[16384];
        long total = 0;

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
}
