using PdfX.Core.IO;

namespace PdfX.Core.Filters;

/// <summary>
/// RunLengthDecode (RL) filter per ISO 32000-1 Section 7.4.5.
/// </summary>
public static class RunLengthFilter
{
    public static byte[] Decode(ReadOnlySpan<byte> input, PdfParserOptions? options = null)
    {
        options ??= PdfParserOptions.Default;
        var output = new List<byte>(Math.Min(input.Length * 2, 65536));
        int i = 0;

        while (i < input.Length)
        {
            byte len = input[i++];
            if (len == 128)
                break;

            if (len < 128)
            {
                int copyCount = len + 1;
                if (i + copyCount > input.Length)
                    copyCount = input.Length - i;

                CheckLimits((long)output.Count + copyCount, input.Length, options);
                for (int k = 0; k < copyCount; k++)
                    output.Add(input[i++]);
            }
            else
            {
                if (i >= input.Length)
                    break;

                int repeatCount = 257 - len;
                byte val = input[i++];
                CheckLimits((long)output.Count + repeatCount, input.Length, options);
                for (int k = 0; k < repeatCount; k++)
                    output.Add(val);
            }
        }

        return output.ToArray();
    }

    public static byte[] Encode(ReadOnlySpan<byte> input)
    {
        var output = new List<byte>(input.Length + 8);
        int i = 0;

        while (i < input.Length)
        {
            // Check for run of identical bytes (length >= 3)
            int runLen = 1;
            while (i + runLen < input.Length && runLen < 128 && input[i + runLen] == input[i])
                runLen++;

            if (runLen >= 3)
            {
                output.Add((byte)(257 - runLen));
                output.Add(input[i]);
                i += runLen;
            }
            else
            {
                int litStart = i;
                int litLen = 0;
                while (i < input.Length && litLen < 128)
                {
                    if (i + 2 < input.Length && input[i] == input[i + 1] && input[i] == input[i + 2])
                        break;
                    i++;
                    litLen++;
                }
                output.Add((byte)(litLen - 1));
                for (int k = 0; k < litLen; k++)
                    output.Add(input[litStart + k]);
            }
        }

        output.Add(128);
        return output.ToArray();
    }

    private static void CheckLimits(long projectedOutputBytes, int inputBytes, PdfParserOptions options)
    {
        if (projectedOutputBytes > options.MaxDecompressedBytes)
            throw new PdfLimitException(nameof(PdfParserOptions.MaxDecompressedBytes),
                $"RunLengthDecode output exceeded {options.MaxDecompressedBytes} bytes.");

        if (projectedOutputBytes >= options.MinBytesForRatioCheck && inputBytes > 0 &&
            (double)projectedOutputBytes / inputBytes > options.MaxDecompressionRatio)
        {
            throw new PdfLimitException(nameof(PdfParserOptions.MaxDecompressionRatio),
                $"RunLengthDecode decompression ratio exceeded {options.MaxDecompressionRatio:F1}x.");
        }
    }
}
