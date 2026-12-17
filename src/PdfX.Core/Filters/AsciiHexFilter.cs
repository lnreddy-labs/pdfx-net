using PdfX.Core.IO;

namespace PdfX.Core.Filters;

/// <summary>
/// ASCIIHexDecode (AHx) filter per ISO 32000-1 Section 7.4.2.
/// </summary>
public static class AsciiHexFilter
{
    public static byte[] Decode(ReadOnlySpan<byte> input, PdfParserOptions? options = null)
    {
        options ??= PdfParserOptions.Default;
        var output = new List<byte>(Math.Min(input.Length / 2 + 1, 65536));
        int high = -1;

        for (int i = 0; i < input.Length; i++)
        {
            byte b = input[i];
            if (b == (byte)'>')
                break;

            if (IsWhitespace(b))
                continue;

            int val = HexValue(b);
            if (val < 0)
                throw new PdfFilterException("ASCIIHexDecode", $"Invalid hex character 0x{b:X2} at offset {i}.");

            if (high < 0)
            {
                high = val;
            }
            else
            {
                output.Add((byte)((high << 4) | val));
                high = -1;
                if (output.Count > options.MaxDecompressedBytes)
                    throw new PdfLimitException(nameof(PdfParserOptions.MaxDecompressedBytes),
                        $"ASCIIHexDecode output exceeded {options.MaxDecompressedBytes} bytes.");
            }
        }

        if (high >= 0)
        {
            output.Add((byte)(high << 4));
            if (output.Count > options.MaxDecompressedBytes)
                throw new PdfLimitException(nameof(PdfParserOptions.MaxDecompressedBytes),
                    $"ASCIIHexDecode output exceeded {options.MaxDecompressedBytes} bytes.");
        }

        return output.ToArray();
    }

    public static byte[] Encode(ReadOnlySpan<byte> input)
    {
        const string Hex = "0123456789ABCDEF";
        var output = new byte[input.Length * 2 + 1];
        for (int i = 0; i < input.Length; i++)
        {
            output[i * 2] = (byte)Hex[input[i] >> 4];
            output[i * 2 + 1] = (byte)Hex[input[i] & 0x0F];
        }
        output[^1] = (byte)'>';
        return output;
    }

    private static bool IsWhitespace(byte b) =>
        b == 0x00 || b == 0x09 || b == 0x0A || b == 0x0C || b == 0x0D || b == 0x20;

    private static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - (byte)'0',
        >= (byte)'a' and <= (byte)'f' => b - (byte)'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - (byte)'A' + 10,
        _ => -1
    };
}
