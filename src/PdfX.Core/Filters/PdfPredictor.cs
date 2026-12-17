using PdfX.Core.IO;
using PdfX.Core.Syntax;

namespace PdfX.Core.Filters;

/// <summary>
/// Implements TIFF Predictor 2 and PNG Predictors (10-15) per ISO 32000-1 Section 7.4.4.4.
/// </summary>
public static class PdfPredictor
{
    public static byte[] Decode(byte[] data, PdfDictionary parms, PdfParserOptions? options = null)
    {
        options ??= PdfParserOptions.Default;
        int predictor = (int)(parms.GetInt("Predictor") ?? 1);
        if (predictor <= 1)
            return data;

        int columns = (int)(parms.GetInt("Columns") ?? 1);
        int colors = (int)(parms.GetInt("Colors") ?? 1);
        int bpc = (int)(parms.GetInt("BitsPerComponent") ?? 8);

        if (columns <= 0 || colors <= 0 || (bpc != 1 && bpc != 2 && bpc != 4 && bpc != 8 && bpc != 16))
            throw new PdfFilterException("Predictor",
                $"Invalid predictor parameters: Predictor={predictor}, Columns={columns}, Colors={colors}, BitsPerComponent={bpc}.");

        if (predictor == 2)
            return DecodeTiffPredictor2(data, columns, colors, bpc);

        if (predictor >= 10 && predictor <= 15)
            return DecodePngPredictor(data, columns, colors, bpc, options);

        throw new PdfFilterException("Predictor", $"Unsupported predictor value: {predictor}.");
    }

    private static byte[] DecodeTiffPredictor2(byte[] data, int columns, int colors, int bpc)
    {
        long bitsPerRow = (long)columns * colors * bpc;
        int rowBytes = (int)((bitsPerRow + 7) / 8);
        if (rowBytes <= 0 || data.Length == 0)
            return data;

        var output = (byte[])data.Clone();
        int rows = output.Length / rowBytes;

        if (bpc == 8)
        {
            for (int r = 0; r < rows; r++)
            {
                int rowStart = r * rowBytes;
                for (int c = colors; c < rowBytes; c++)
                    output[rowStart + c] = (byte)(output[rowStart + c] + output[rowStart + c - colors]);
            }
            return output;
        }

        if (bpc == 16)
        {
            int compBytes = colors * 2;
            for (int r = 0; r < rows; r++)
            {
                int rowStart = r * rowBytes;
                for (int c = compBytes; c + 1 < rowBytes; c += 2)
                {
                    int prev = (output[rowStart + c - compBytes] << 8) | output[rowStart + c - compBytes + 1];
                    int diff = (output[rowStart + c] << 8) | output[rowStart + c + 1];
                    int sum = (prev + diff) & 0xFFFF;
                    output[rowStart + c] = (byte)(sum >> 8);
                    output[rowStart + c + 1] = (byte)sum;
                }
            }
            return output;
        }

        // Sub-byte components (1, 2, or 4 bits per component)
        int mask = (1 << bpc) - 1;
        int samplesPerRow = columns * colors;
        int[] samples = new int[samplesPerRow];

        for (int r = 0; r < rows; r++)
        {
            int rowStart = r * rowBytes;
            int bitIdx = 0;
            for (int s = 0; s < samplesPerRow; s++)
            {
                int byteIdx = rowStart + (bitIdx >> 3);
                int shift = 8 - bpc - (bitIdx & 7);
                samples[s] = (output[byteIdx] >> shift) & mask;
                bitIdx += bpc;
            }

            for (int s = colors; s < samplesPerRow; s++)
                samples[s] = (samples[s] + samples[s - colors]) & mask;

            Array.Clear(output, rowStart, rowBytes);
            bitIdx = 0;
            for (int s = 0; s < samplesPerRow; s++)
            {
                int byteIdx = rowStart + (bitIdx >> 3);
                int shift = 8 - bpc - (bitIdx & 7);
                output[byteIdx] |= (byte)(samples[s] << shift);
                bitIdx += bpc;
            }
        }

        return output;
    }

    private static byte[] DecodePngPredictor(byte[] data, int columns, int colors, int bpc, PdfParserOptions options)
    {
        int bytesPerPixel = Math.Max(1, (colors * bpc + 7) / 8);
        long bitsPerRow = (long)columns * colors * bpc;
        int rowBytes = (int)((bitsPerRow + 7) / 8);
        int stride = rowBytes + 1;

        if (stride <= 1 || data.Length < stride)
            return data;

        int rows = data.Length / stride;
        long totalOut = (long)rows * rowBytes;
        if (totalOut > options.MaxDecompressedBytes)
            throw new PdfLimitException(nameof(PdfParserOptions.MaxDecompressedBytes),
                $"PNG predictor output exceeded {options.MaxDecompressedBytes} bytes.");

        var output = new byte[totalOut];
        var prevRow = new byte[rowBytes];

        for (int r = 0; r < rows; r++)
        {
            int srcOffset = r * stride;
            int dstOffset = r * rowBytes;
            byte filterType = data[srcOffset];

            for (int c = 0; c < rowBytes; c++)
            {
                byte raw = data[srcOffset + 1 + c];
                byte left = c >= bytesPerPixel ? output[dstOffset + c - bytesPerPixel] : (byte)0;
                byte up = prevRow[c];
                byte upLeft = c >= bytesPerPixel ? prevRow[c - bytesPerPixel] : (byte)0;

                byte decoded = filterType switch
                {
                    0 => raw,
                    1 => (byte)(raw + left),
                    2 => (byte)(raw + up),
                    3 => (byte)(raw + ((left + up) >> 1)),
                    4 => (byte)(raw + Paeth(left, up, upLeft)),
                    _ => raw
                };
                output[dstOffset + c] = decoded;
            }

            Buffer.BlockCopy(output, dstOffset, prevRow, 0, rowBytes);
        }

        return output;
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }
}
