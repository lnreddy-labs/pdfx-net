using System.Text;
using PdfX.Core.Syntax;

namespace PdfX.Core.Text;

/// <summary>
/// Represents a codespace range entry from a PDF CMap (<c>begincodespacerange</c>).
/// </summary>
public readonly record struct CodespaceRange(uint Low, uint High, int ByteLength)
{
    /// <summary>
    /// Checks whether <paramref name="code"/> falls within this codespace range byte-by-byte
    /// per PDF spec 9.7.6.2 (each byte of the code must lie within the corresponding low..high byte).
    /// </summary>
    public bool Contains(uint code)
    {
        for (int i = 0; i < ByteLength; i++)
        {
            int shift = i * 8;
            byte b = (byte)((code >> shift) & 0xFF);
            byte lo = (byte)((Low >> shift) & 0xFF);
            byte hi = (byte)((High >> shift) & 0xFF);
            if (b < lo || b > hi)
                return false;
        }
        return true;
    }
}

/// <summary>
/// Parser and lookup table for PDF <c>/ToUnicode</c> CMaps.
/// Supports <c>begincodespacerange</c>/<c>endcodespacerange</c> (1- to 4-byte codes),
/// <c>beginbfchar</c>/<c>endbfchar</c>, and <c>beginbfrange</c>/<c>endbfrange</c>
/// (both scalar increment and array forms) with UTF-16BE + surrogate pair decoding.
/// </summary>
public sealed class ToUnicodeCMap
{
    private readonly List<CodespaceRange> _codespaceRanges = [];
    // Keyed by (ByteLength << 32) | code so 1-byte 0x0041 and 2-byte 0x0041 do not collide
    private readonly Dictionary<ulong, string> _charMap = [];
    private int _minCodeBytes = int.MaxValue;
    private int _maxCodeBytes = 0;

    public IReadOnlyList<CodespaceRange> CodespaceRanges => _codespaceRanges;
    public int EntryCount => _charMap.Count;
    public bool HasTwoByteCodes => _maxCodeBytes >= 2;

    public static ToUnicodeCMap Parse(ReadOnlySpan<byte> cmapBytes)
    {
        var cmap = new ToUnicodeCMap();
        var lexer = new PdfLexer(cmapBytes, 0);

        while (!lexer.IsAtEnd)
        {
            var tok = lexer.NextToken();
            if (tok.Kind == PdfTokenKind.Eof) break;
            if (tok.Kind != PdfTokenKind.Keyword) continue;

            var kw = tok.Slice(cmapBytes);
            if (kw.SequenceEqual("begincodespacerange"u8))
            {
                ParseCodespaceRanges(ref lexer, cmapBytes, cmap);
            }
            else if (kw.SequenceEqual("beginbfchar"u8))
            {
                ParseBfChar(ref lexer, cmapBytes, cmap);
            }
            else if (kw.SequenceEqual("beginbfrange"u8))
            {
                ParseBfRange(ref lexer, cmapBytes, cmap);
            }
        }

        // Order codespace ranges by shortest byte length first (PDF spec 9.7.6.2)
        cmap._codespaceRanges.Sort((a, b) => a.ByteLength.CompareTo(b.ByteLength));
        return cmap;
    }

    public bool TryMapCode(uint code, int byteLength, out string unicode)
    {
        if (_charMap.TryGetValue(MakeKey(code, byteLength), out unicode!))
            return true;

        // Fallback: if byteLength wasn't matched directly, try common alternate length
        if (byteLength != 2 && _charMap.TryGetValue(MakeKey(code, 2), out unicode!))
            return true;
        if (byteLength != 1 && _charMap.TryGetValue(MakeKey(code, 1), out unicode!))
            return true;

        unicode = "";
        return false;
    }

    /// <summary>
    /// Reads the next character code from <paramref name="bytes"/> starting at <paramref name="offset"/>
    /// according to the parsed codespace ranges (or <paramref name="defaultCodeBytes"/> if no codespace ranges exist).
    /// </summary>
    public (uint Code, int ByteLength) ReadNextCode(ReadOnlySpan<byte> bytes, int offset, int defaultCodeBytes = 1)
    {
        int remaining = bytes.Length - offset;
        if (remaining <= 0) return (0, 0);

        if (_codespaceRanges.Count > 0)
        {
            // Try shortest matching codespace range first
            for (int len = _minCodeBytes; len <= _maxCodeBytes && len <= remaining; len++)
            {
                uint candidate = ReadBigEndianUint(bytes.Slice(offset, len));
                for (int r = 0; r < _codespaceRanges.Count; r++)
                {
                    var range = _codespaceRanges[r];
                    if (range.ByteLength == len && range.Contains(candidate))
                        return (candidate, len);
                }
            }

            // If no codespace range matched, consume min(defaultCodeBytes, remaining)
            int fallbackLen = Math.Min(Math.Max(1, _minCodeBytes <= 4 ? _minCodeBytes : defaultCodeBytes), remaining);
            return (ReadBigEndianUint(bytes.Slice(offset, fallbackLen)), fallbackLen);
        }

        int step = Math.Min(Math.Max(1, defaultCodeBytes), remaining);
        return (ReadBigEndianUint(bytes.Slice(offset, step)), step);
    }

    public string DecodeBytes(ReadOnlySpan<byte> rawBytes, int defaultCodeBytes = 1)
    {
        var sb = new StringBuilder(rawBytes.Length);
        int offset = 0;
        while (offset < rawBytes.Length)
        {
            var (code, len) = ReadNextCode(rawBytes, offset, defaultCodeBytes);
            if (len <= 0) break;
            offset += len;

            if (TryMapCode(code, len, out var mapped))
            {
                sb.Append(mapped);
            }
            else if (code > 0 && code <= 0x10FFFF && !(code >= 0xD800 && code <= 0xDFFF))
            {
                sb.Append(char.ConvertFromUtf32((int)code));
            }
        }
        return sb.ToString();
    }

    private static void ParseCodespaceRanges(ref PdfLexer lexer, ReadOnlySpan<byte> data, ToUnicodeCMap cmap)
    {
        while (!lexer.IsAtEnd)
        {
            var loTok = lexer.NextToken();
            if (loTok.Kind == PdfTokenKind.Eof) break;
            if (loTok.Kind == PdfTokenKind.Keyword && loTok.Slice(data).SequenceEqual("endcodespacerange"u8))
                break;

            if (loTok.Kind != PdfTokenKind.HexString) continue;

            var hiTok = lexer.NextToken();
            if (hiTok.Kind != PdfTokenKind.HexString) continue;

            byte[] loBytes = PdfLexer.DecodeHexString(loTok.Slice(data));
            byte[] hiBytes = PdfLexer.DecodeHexString(hiTok.Slice(data));
            int len = Math.Max(loBytes.Length, hiBytes.Length);
            if (len is < 1 or > 4) continue;

            uint lo = ReadBigEndianUint(loBytes);
            uint hi = ReadBigEndianUint(hiBytes);
            cmap._codespaceRanges.Add(new CodespaceRange(lo, hi, len));
            if (len < cmap._minCodeBytes) cmap._minCodeBytes = len;
            if (len > cmap._maxCodeBytes) cmap._maxCodeBytes = len;
        }
    }

    private static void ParseBfChar(ref PdfLexer lexer, ReadOnlySpan<byte> data, ToUnicodeCMap cmap)
    {
        while (!lexer.IsAtEnd)
        {
            var srcTok = lexer.NextToken();
            if (srcTok.Kind == PdfTokenKind.Eof) break;
            if (srcTok.Kind == PdfTokenKind.Keyword && srcTok.Slice(data).SequenceEqual("endbfchar"u8))
                break;

            if (srcTok.Kind != PdfTokenKind.HexString) continue;

            var dstTok = lexer.NextToken();
            if (dstTok.Kind == PdfTokenKind.Eof) break;

            byte[] srcBytes = PdfLexer.DecodeHexString(srcTok.Slice(data));
            if (srcBytes.Length is < 1 or > 4) continue;

            uint srcCode = ReadBigEndianUint(srcBytes);
            string? unicode = DecodeDestinationToken(dstTok, data);
            if (unicode is not null)
            {
                cmap._charMap[MakeKey(srcCode, srcBytes.Length)] = unicode;
                cmap.UpdateObservedCodeLength(srcBytes.Length);
            }
        }
    }

    private static void ParseBfRange(ref PdfLexer lexer, ReadOnlySpan<byte> data, ToUnicodeCMap cmap)
    {
        while (!lexer.IsAtEnd)
        {
            var loTok = lexer.NextToken();
            if (loTok.Kind == PdfTokenKind.Eof) break;
            if (loTok.Kind == PdfTokenKind.Keyword && loTok.Slice(data).SequenceEqual("endbfrange"u8))
                break;

            if (loTok.Kind != PdfTokenKind.HexString) continue;

            var hiTok = lexer.NextToken();
            if (hiTok.Kind != PdfTokenKind.HexString) continue;

            byte[] loBytes = PdfLexer.DecodeHexString(loTok.Slice(data));
            byte[] hiBytes = PdfLexer.DecodeHexString(hiTok.Slice(data));
            int codeLen = Math.Max(loBytes.Length, hiBytes.Length);
            if (codeLen is < 1 or > 4) continue;

            uint loCode = ReadBigEndianUint(loBytes);
            uint hiCode = ReadBigEndianUint(hiBytes);
            if (hiCode < loCode) continue;

            // Cap pathological ranges to avoid memory exhaustion on malformed PDFs
            const uint maxRangeSpan = 65536;
            if (hiCode - loCode > maxRangeSpan)
                hiCode = loCode + maxRangeSpan;

            var dstTok = lexer.NextToken();
            if (dstTok.Kind == PdfTokenKind.Eof) break;

            if (dstTok.Kind == PdfTokenKind.ArrayStart)
            {
                // Array form: <srcLo> <srcHi> [<dst0> <dst1> ...]
                uint curCode = loCode;
                while (!lexer.IsAtEnd)
                {
                    var elem = lexer.NextToken();
                    if (elem.Kind == PdfTokenKind.Eof || elem.Kind == PdfTokenKind.ArrayEnd)
                        break;

                    if (curCode <= hiCode)
                    {
                        string? unicode = DecodeDestinationToken(elem, data);
                        if (unicode is not null)
                        {
                            cmap._charMap[MakeKey(curCode, codeLen)] = unicode;
                            cmap.UpdateObservedCodeLength(codeLen);
                        }
                    }
                    curCode++;
                }
            }
            else if (dstTok.Kind == PdfTokenKind.HexString)
            {
                // Scalar increment form: <srcLo> <srcHi> <dstLo>
                byte[] dstBytes = PdfLexer.DecodeHexString(dstTok.Slice(data));
                if (dstBytes.Length == 0) continue;

                byte[] currentDst = dstBytes.ToArray();
                for (uint code = loCode; ; code++)
                {
                    string unicode = DecodeUtf16BeBytes(currentDst);
                    cmap._charMap[MakeKey(code, codeLen)] = unicode;
                    cmap.UpdateObservedCodeLength(codeLen);

                    if (code == hiCode) break;
                    IncrementDestinationBytes(currentDst);
                }
            }
        }
    }

    private void UpdateObservedCodeLength(int len)
    {
        if (len < _minCodeBytes) _minCodeBytes = len;
        if (len > _maxCodeBytes) _maxCodeBytes = len;
    }

    private static string? DecodeDestinationToken(PdfToken tok, ReadOnlySpan<byte> data)
    {
        if (tok.Kind == PdfTokenKind.HexString)
        {
            byte[] dstBytes = PdfLexer.DecodeHexString(tok.Slice(data));
            return DecodeUtf16BeBytes(dstBytes);
        }
        if (tok.Kind == PdfTokenKind.Name)
        {
            string glyphName = PdfLexer.DecodeName(tok.Slice(data));
            return PdfEncodings.GlyphNameToUnicode(glyphName);
        }
        return null;
    }

    internal static string DecodeUtf16BeBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return "";
        if (bytes.Length == 1)
            return ((char)bytes[0]).ToString();

        // Standard UTF-16BE (handles BMP and UTF-16 surrogate pairs like D83D DE00)
        if ((bytes.Length & 1) == 0)
            return Encoding.BigEndianUnicode.GetString(bytes);

        // Odd length > 1: pad leading 0 byte
        byte[] padded = new byte[bytes.Length + 1];
        bytes.CopyTo(padded.AsSpan(1));
        return Encoding.BigEndianUnicode.GetString(padded);
    }

    /// <summary>
    /// Increments the UTF-16BE destination byte sequence for <c>beginbfrange</c>.
    /// Per PDF spec 9.10.3, the last byte is incremented (with carry across bytes;
    /// for UTF-16 surrogate pairs, increments the low surrogate and carries into high surrogate).
    /// </summary>
    private static void IncrementDestinationBytes(byte[] dst)
    {
        // Check for UTF-16BE surrogate pair in the last 4 bytes
        if (dst.Length >= 4)
        {
            ushort hi = (ushort)((dst[^4] << 8) | dst[^3]);
            ushort lo = (ushort)((dst[^2] << 8) | dst[^1]);
            if (hi is >= 0xD800 and <= 0xDBFF && lo is >= 0xDC00 and <= 0xDFFF)
            {
                int cp = 0x10000 + ((hi - 0xD800) << 10) + (lo - 0xDC00) + 1;
                if (cp <= 0x10FFFF)
                {
                    int adj = cp - 0x10000;
                    ushort newHi = (ushort)(0xD800 + (adj >> 10));
                    ushort newLo = (ushort)(0xDC00 + (adj & 0x3FF));
                    dst[^4] = (byte)(newHi >> 8);
                    dst[^3] = (byte)(newHi & 0xFF);
                    dst[^2] = (byte)(newLo >> 8);
                    dst[^1] = (byte)(newLo & 0xFF);
                    return;
                }
            }
        }

        // Standard big-endian increment of the last code unit (up to last 2 bytes)
        int start = Math.Max(0, dst.Length - 2);
        for (int i = dst.Length - 1; i >= start; i--)
        {
            if (dst[i] < 0xFF)
            {
                dst[i]++;
                return;
            }
            dst[i] = 0x00;
        }
    }

    private static uint ReadBigEndianUint(ReadOnlySpan<byte> bytes)
    {
        uint val = 0;
        for (int i = 0; i < bytes.Length; i++)
            val = (val << 8) | bytes[i];
        return val;
    }

    private static ulong MakeKey(uint code, int byteLength) =>
        ((ulong)(uint)byteLength << 32) | code;
}
