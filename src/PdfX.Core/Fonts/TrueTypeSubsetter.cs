using System.Buffers.Binary;
using System.Text;

namespace PdfX.Core.Fonts;

public sealed class TrueTypeFontMetrics
{
    public string PostScriptName { get; init; } = "Helvetica";
    public ushort UnitsPerEm { get; init; } = 1000;
    public short Ascender { get; init; } = 750;
    public short Descender { get; init; } = -250;
    public Dictionary<int, int> CharWidths { get; } = [];

    public double MeasureText(string text, double fontSize)
    {
        double total = 0;
        foreach (char c in text)
        {
            int w = CharWidths.TryGetValue(c, out int cw) ? cw : EstimateHelveticaWidth(c);
            total += w;
        }
        return (total / UnitsPerEm) * fontSize;
    }

    public static int EstimateHelveticaWidth(char c) => c switch
    {
        ' ' => 278,
        'i' or 'l' or '!' or '|' or '.' or ',' or ':' or ';' or '\'' => 278,
        'I' or 'j' or 't' or 'r' or 'f' or '(' or ')' or '[' or ']' => 333,
        'm' or 'w' or 'M' or 'W' => 833,
        'A' or 'B' or 'C' or 'D' or 'E' or 'G' or 'H' or 'K' or 'N' or 'O' or 'P' or 'Q' or 'R' or 'S' or 'U' or 'V' or 'X' or 'Y' => 680,
        >= '0' and <= '9' => 556,
        _ => 556
    };
}

public static class TrueTypeSubsetter
{
    public static TrueTypeFontMetrics ParseMetrics(ReadOnlySpan<byte> ttfBytes, string fallbackName = "EmbeddedTTF")
    {
        if (ttfBytes.Length < 12)
            return new TrueTypeFontMetrics { PostScriptName = fallbackName };

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(ttfBytes.Slice(4, 2));
        var tables = new Dictionary<string, (int Offset, int Length)>(StringComparer.Ordinal);

        int dirPos = 12;
        for (int i = 0; i < numTables && dirPos + 16 <= ttfBytes.Length; i++)
        {
            string tag = Encoding.ASCII.GetString(ttfBytes.Slice(dirPos, 4));
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(ttfBytes.Slice(dirPos + 8, 4));
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(ttfBytes.Slice(dirPos + 12, 4));
            tables[tag] = (offset, length);
            dirPos += 16;
        }

        ushort unitsPerEm = 1000;
        short ascender = 750;
        short descender = -250;

        if (tables.TryGetValue("head", out var head) && head.Offset + 20 <= ttfBytes.Length)
            unitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(ttfBytes.Slice(head.Offset + 18, 2));

        if (tables.TryGetValue("hhea", out var hhea) && hhea.Offset + 36 <= ttfBytes.Length)
        {
            ascender = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(hhea.Offset + 4, 2));
            descender = BinaryPrimitives.ReadInt16BigEndian(ttfBytes.Slice(hhea.Offset + 6, 2));
        }

        return new TrueTypeFontMetrics
        {
            PostScriptName = fallbackName,
            UnitsPerEm = unitsPerEm == 0 ? (ushort)1000 : unitsPerEm,
            Ascender = ascender,
            Descender = descender
        };
    }
}
