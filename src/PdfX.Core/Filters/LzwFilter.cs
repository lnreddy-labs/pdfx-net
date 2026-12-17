using PdfX.Core.IO;

namespace PdfX.Core.Filters;

/// <summary>
/// LZWDecode (LZW) filter per ISO 32000-1 Section 7.4.4, supporting /EarlyChange (default 1).
/// </summary>
public static class LzwFilter
{
    private const int ClearCode = 256;
    private const int EodCode = 257;
    private const int FirstEntry = 258;
    private const int MaxTableSize = 4096;

    public static byte[] Decode(ReadOnlySpan<byte> input, bool earlyChange = true, PdfParserOptions? options = null)
    {
        options ??= PdfParserOptions.Default;

        int[] prefix = new int[MaxTableSize];
        byte[] suffix = new byte[MaxTableSize];
        byte[] firstChar = new byte[MaxTableSize];
        byte[] decodeStack = new byte[MaxTableSize];

        for (int i = 0; i < 256; i++)
        {
            prefix[i] = -1;
            suffix[i] = (byte)i;
            firstChar[i] = (byte)i;
        }

        var output = new List<byte>(Math.Min(input.Length * 2, 65536));
        int bitPos = 0;
        int totalBits = input.Length * 8;
        int codeSize = 9;
        int nextCode = FirstEntry;
        int prevCode = -1;
        int earlyAdj = earlyChange ? 1 : 0;

        while (bitPos + codeSize <= totalBits)
        {
            int code = ReadBitsMsb(input, ref bitPos, codeSize);
            if (code == EodCode)
                break;

            if (code == ClearCode)
            {
                codeSize = 9;
                nextCode = FirstEntry;
                prevCode = -1;
                continue;
            }

            if (prevCode == -1)
            {
                if (code >= 256)
                    throw new PdfFilterException("LZWDecode", $"Invalid initial LZW code {code}.");

                output.Add((byte)code);
                CheckLimits(output.Count, input.Length, options);
                prevCode = code;
                continue;
            }

            int stackTop = 0;
            int cur;
            if (code < nextCode)
            {
                cur = code;
            }
            else if (code == nextCode)
            {
                decodeStack[stackTop++] = firstChar[prevCode];
                cur = prevCode;
            }
            else
            {
                throw new PdfFilterException("LZWDecode", $"Invalid LZW code {code} (table size {nextCode}).");
            }

            while (cur >= 0)
            {
                if (stackTop >= MaxTableSize)
                    throw new PdfFilterException("LZWDecode", "LZW dictionary cycle or overflow.");
                decodeStack[stackTop++] = suffix[cur];
                cur = prefix[cur];
            }

            byte codeFirst = decodeStack[stackTop - 1];
            CheckLimits((long)output.Count + stackTop, input.Length, options);
            for (int i = stackTop - 1; i >= 0; i--)
                output.Add(decodeStack[i]);

            if (nextCode < MaxTableSize)
            {
                prefix[nextCode] = prevCode;
                suffix[nextCode] = codeFirst;
                firstChar[nextCode] = firstChar[prevCode];
                nextCode++;

                if (codeSize < 12 && nextCode == (1 << codeSize) - earlyAdj)
                    codeSize++;
            }

            prevCode = code;
        }

        return output.ToArray();
    }

    public static byte[] Encode(ReadOnlySpan<byte> input, bool earlyChange = true)
    {
        var output = new List<byte>(input.Length + 16);
        int bitBuf = 0;
        int bitCount = 0;

        void WriteBits(int value, int width)
        {
            bitBuf = (bitBuf << width) | (value & ((1 << width) - 1));
            bitCount += width;
            while (bitCount >= 8)
            {
                bitCount -= 8;
                output.Add((byte)((bitBuf >> bitCount) & 0xFF));
            }
        }

        int codeSize = 9;
        int nextCode = FirstEntry;
        int earlyBumpThreshold = earlyChange ? 0 : 1;
        var table = new Dictionary<long, int>(4096);

        WriteBits(ClearCode, codeSize);

        if (input.Length > 0)
        {
            int w = input[0];
            for (int i = 1; i < input.Length; i++)
            {
                byte k = input[i];
                long key = ((long)w << 8) | k;
                if (table.TryGetValue(key, out int existing))
                {
                    w = existing;
                }
                else
                {
                    WriteBits(w, codeSize);
                    if (nextCode < MaxTableSize)
                    {
                        table[key] = nextCode++;
                        if (codeSize < 12 && nextCode == (1 << codeSize) + earlyBumpThreshold)
                            codeSize++;
                    }
                    else
                    {
                        WriteBits(ClearCode, codeSize);
                        table.Clear();
                        codeSize = 9;
                        nextCode = FirstEntry;
                    }
                    w = k;
                }
            }
            WriteBits(w, codeSize);
        }

        WriteBits(EodCode, codeSize);
        if (bitCount > 0)
            output.Add((byte)((bitBuf << (8 - bitCount)) & 0xFF));

        return output.ToArray();
    }

    private static int ReadBitsMsb(ReadOnlySpan<byte> data, ref int bitPos, int width)
    {
        int value = 0;
        int remaining = width;
        while (remaining > 0)
        {
            int byteIndex = bitPos >> 3;
            int bitOffset = bitPos & 7;
            int bitsAvailable = 8 - bitOffset;
            int take = Math.Min(remaining, bitsAvailable);
            int shift = bitsAvailable - take;
            int mask = (1 << take) - 1;
            value = (value << take) | ((data[byteIndex] >> shift) & mask);
            bitPos += take;
            remaining -= take;
        }
        return value;
    }

    private static void CheckLimits(long projectedOutputBytes, int inputBytes, PdfParserOptions options)
    {
        if (projectedOutputBytes > options.MaxDecompressedBytes)
            throw new PdfLimitException(nameof(PdfParserOptions.MaxDecompressedBytes),
                $"LZWDecode output exceeded {options.MaxDecompressedBytes} bytes.");

        if (projectedOutputBytes >= options.MinBytesForRatioCheck && inputBytes > 0 &&
            (double)projectedOutputBytes / inputBytes > options.MaxDecompressionRatio)
        {
            throw new PdfLimitException(nameof(PdfParserOptions.MaxDecompressionRatio),
                $"LZWDecode decompression ratio exceeded {options.MaxDecompressionRatio:F1}x.");
        }
    }
}
