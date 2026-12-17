using PdfX.Core.IO;

namespace PdfX.Core.Filters;

/// <summary>
/// ASCII85Decode (A85) filter per ISO 32000-1 Section 7.4.3.
/// </summary>
public static class Ascii85Filter
{
    public static byte[] Decode(ReadOnlySpan<byte> input, PdfParserOptions? options = null)
    {
        options ??= PdfParserOptions.Default;
        var output = new List<byte>(Math.Min(input.Length, 65536));
        Span<uint> tuple = stackalloc uint[5];
        int count = 0;

        for (int i = 0; i < input.Length; i++)
        {
            byte b = input[i];
            if (IsWhitespace(b))
                continue;

            if (b == (byte)'~')
            {
                // EOD marker ~>
                int next = i + 1;
                while (next < input.Length && IsWhitespace(input[next])) next++;
                if (next < input.Length && input[next] == (byte)'>')
                    break;
                throw new PdfFilterException("ASCII85Decode", $"Unexpected '~' without '>' at offset {i}.");
            }

            if (b == (byte)'z')
            {
                if (count != 0)
                    throw new PdfFilterException("ASCII85Decode", $"'z' is not allowed inside a 5-tuple at offset {i}.");

                output.Add(0);
                output.Add(0);
                output.Add(0);
                output.Add(0);
                CheckLimits(output.Count, input.Length, options);
                continue;
            }

            if (b < (byte)'!' || b > (byte)'u')
                throw new PdfFilterException("ASCII85Decode", $"Invalid ASCII85 character 0x{b:X2} at offset {i}.");

            tuple[count++] = (uint)(b - (byte)'!');
            if (count == 5)
            {
                ulong val = (((tuple[0] * 85UL + tuple[1]) * 85UL + tuple[2]) * 85UL + tuple[3]) * 85UL + tuple[4];
                if (val > 0xFFFFFFFFUL)
                    throw new PdfFilterException("ASCII85Decode", $"ASCII85 5-tuple overflow at offset {i}.");

                uint v = (uint)val;
                output.Add((byte)(v >> 24));
                output.Add((byte)(v >> 16));
                output.Add((byte)(v >> 8));
                output.Add((byte)v);
                count = 0;
                CheckLimits(output.Count, input.Length, options);
            }
        }

        if (count == 1)
            throw new PdfFilterException("ASCII85Decode", "Truncated ASCII85 group of length 1.");

        if (count > 1)
        {
            for (int j = count; j < 5; j++)
                tuple[j] = 84;

            ulong val = (((tuple[0] * 85UL + tuple[1]) * 85UL + tuple[2]) * 85UL + tuple[3]) * 85UL + tuple[4];
            if (val > 0xFFFFFFFFUL)
                throw new PdfFilterException("ASCII85Decode", "ASCII85 final partial tuple overflow.");

            uint v = (uint)val;
            int emit = count - 1;
            if (emit >= 1) output.Add((byte)(v >> 24));
            if (emit >= 2) output.Add((byte)(v >> 16));
            if (emit >= 3) output.Add((byte)(v >> 8));
            CheckLimits(output.Count, input.Length, options);
        }

        return output.ToArray();
    }

    public static byte[] Encode(ReadOnlySpan<byte> input)
    {
        var output = new List<byte>((input.Length * 5) / 4 + 4);
        int i = 0;
        Span<byte> block = stackalloc byte[5];

        while (i + 4 <= input.Length)
        {
            uint val = ((uint)input[i] << 24) | ((uint)input[i + 1] << 16) | ((uint)input[i + 2] << 8) | input[i + 3];
            if (val == 0)
            {
                output.Add((byte)'z');
            }
            else
            {
                for (int k = 4; k >= 0; k--)
                {
                    block[k] = (byte)((val % 85) + (byte)'!');
                    val /= 85;
                }
                for (int k = 0; k < 5; k++)
                    output.Add(block[k]);
            }
            i += 4;
        }

        int rem = input.Length - i;
        if (rem > 0)
        {
            uint val = 0;
            for (int k = 0; k < 4; k++)
            {
                val <<= 8;
                if (k < rem) val |= input[i + k];
            }
            for (int k = 4; k >= 0; k--)
            {
                block[k] = (byte)((val % 85) + (byte)'!');
                val /= 85;
            }
            for (int k = 0; k < rem + 1; k++)
                output.Add(block[k]);
        }

        output.Add((byte)'~');
        output.Add((byte)'>');
        return output.ToArray();
    }

    private static void CheckLimits(long outputBytes, int inputBytes, PdfParserOptions options)
    {
        if (outputBytes > options.MaxDecompressedBytes)
            throw new PdfLimitException(nameof(PdfParserOptions.MaxDecompressedBytes),
                $"ASCII85Decode output exceeded {options.MaxDecompressedBytes} bytes.");

        if (outputBytes >= options.MinBytesForRatioCheck && inputBytes > 0 &&
            (double)outputBytes / inputBytes > options.MaxDecompressionRatio)
        {
            throw new PdfLimitException(nameof(PdfParserOptions.MaxDecompressionRatio),
                $"ASCII85Decode decompression ratio exceeded {options.MaxDecompressionRatio:F1}x.");
        }
    }

    private static bool IsWhitespace(byte b) =>
        b == 0x00 || b == 0x09 || b == 0x0A || b == 0x0C || b == 0x0D || b == 0x20;
}
