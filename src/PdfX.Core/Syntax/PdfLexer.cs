using System.Buffers;
using System.Globalization;
using System.Text;

namespace PdfX.Core.Syntax;

/// <summary>
/// Zero-allocation forward scanner over a raw PDF byte span (PDF 1.4 - 2.0).
/// </summary>
public ref struct PdfLexer
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public PdfLexer(ReadOnlySpan<byte> data, int startPosition = 0)
    {
        _data = data;
        _pos = startPosition;
    }

    public int Position
    {
        readonly get => _pos;
        set => _pos = value;
    }

    public readonly int Length => _data.Length;
    public readonly bool IsAtEnd => _pos >= _data.Length;

    public void SkipWhitespaceAndComments()
    {
        while (_pos < _data.Length)
        {
            byte b = _data[_pos];
            if (IsWhitespace(b))
            {
                _pos++;
                continue;
            }
            if (b == (byte)'%')
            {
                _pos++;
                while (_pos < _data.Length && _data[_pos] != (byte)'\n' && _data[_pos] != (byte)'\r')
                    _pos++;
                continue;
            }
            break;
        }
    }

    public PdfToken NextToken()
    {
        SkipWhitespaceAndComments();
        if (_pos >= _data.Length)
            return new PdfToken(PdfTokenKind.Eof, _pos, 0);

        int start = _pos;
        byte b = _data[_pos];

        switch (b)
        {
            case (byte)'[':
                _pos++;
                return new PdfToken(PdfTokenKind.ArrayStart, start, 1);

            case (byte)']':
                _pos++;
                return new PdfToken(PdfTokenKind.ArrayEnd, start, 1);

            case (byte)'<':
                if (_pos + 1 < _data.Length && _data[_pos + 1] == (byte)'<')
                {
                    _pos += 2;
                    return new PdfToken(PdfTokenKind.DictStart, start, 2);
                }
                return ReadHexString();

            case (byte)'>':
                if (_pos + 1 < _data.Length && _data[_pos + 1] == (byte)'>')
                {
                    _pos += 2;
                    return new PdfToken(PdfTokenKind.DictEnd, start, 2);
                }
                _pos++;
                return new PdfToken(PdfTokenKind.Keyword, start, 1);

            case (byte)'/':
                return ReadName();

            case (byte)'(':
                return ReadLiteralString();

            case (byte)')':
            case (byte)'{':
            case (byte)'}':
                _pos++;
                return new PdfToken(PdfTokenKind.Keyword, start, 1);

            default:
                if (b == (byte)'+' || b == (byte)'-' || b == (byte)'.' || (b >= (byte)'0' && b <= (byte)'9'))
                    return ReadNumber();
                return ReadKeyword();
        }
    }

    public PdfToken PeekToken()
    {
        int saved = _pos;
        var token = NextToken();
        _pos = saved;
        return token;
    }

    private PdfToken ReadName()
    {
        int start = _pos++;
        while (_pos < _data.Length && !IsWhitespace(_data[_pos]) && !IsDelimiter(_data[_pos]))
            _pos++;
        return new PdfToken(PdfTokenKind.Name, start, _pos - start);
    }

    private PdfToken ReadLiteralString()
    {
        int start = _pos++;
        int depth = 1;
        while (_pos < _data.Length && depth > 0)
        {
            byte c = _data[_pos++];
            if (c == (byte)'\\' && _pos < _data.Length)
            {
                _pos++;
                continue;
            }
            if (c == (byte)'(') depth++;
            else if (c == (byte)')') depth--;
        }
        return new PdfToken(PdfTokenKind.LiteralString, start, _pos - start);
    }

    private PdfToken ReadHexString()
    {
        int start = _pos++;
        while (_pos < _data.Length && _data[_pos] != (byte)'>')
            _pos++;
        if (_pos < _data.Length) _pos++;
        return new PdfToken(PdfTokenKind.HexString, start, _pos - start);
    }

    private PdfToken ReadNumber()
    {
        int start = _pos;
        bool hasDot = false;
        if (_data[_pos] == (byte)'+' || _data[_pos] == (byte)'-')
            _pos++;

        while (_pos < _data.Length)
        {
            byte c = _data[_pos];
            if (c == (byte)'.' && !hasDot)
            {
                hasDot = true;
                _pos++;
            }
            else if (c >= (byte)'0' && c <= (byte)'9')
            {
                _pos++;
            }
            else
            {
                break;
            }
        }

        if (_pos < _data.Length && !IsWhitespace(_data[_pos]) && !IsDelimiter(_data[_pos]))
        {
            while (_pos < _data.Length && !IsWhitespace(_data[_pos]) && !IsDelimiter(_data[_pos]))
                _pos++;
            return new PdfToken(PdfTokenKind.Keyword, start, _pos - start);
        }

        return new PdfToken(hasDot ? PdfTokenKind.Real : PdfTokenKind.Integer, start, _pos - start);
    }

    private PdfToken ReadKeyword()
    {
        int start = _pos;
        while (_pos < _data.Length && !IsWhitespace(_data[_pos]) && !IsDelimiter(_data[_pos]))
            _pos++;
        if (_pos == start && _pos < _data.Length)
            _pos++;
        return new PdfToken(PdfTokenKind.Keyword, start, _pos - start);
    }

    public static bool IsWhitespace(byte b) =>
        b == 0x00 || b == 0x09 || b == 0x0A || b == 0x0C || b == 0x0D || b == 0x20;

    public static bool IsDelimiter(byte b) =>
        b == (byte)'(' || b == (byte)')' || b == (byte)'<' || b == (byte)'>' ||
        b == (byte)'[' || b == (byte)']' || b == (byte)'{' || b == (byte)'}' ||
        b == (byte)'/' || b == (byte)'%';

    public static string DecodeName(ReadOnlySpan<byte> rawName)
    {
        if (rawName.Length > 0 && rawName[0] == (byte)'/')
            rawName = rawName.Slice(1);

        var sb = new StringBuilder(rawName.Length);
        for (int i = 0; i < rawName.Length; i++)
        {
            if (rawName[i] == (byte)'#' && i + 2 < rawName.Length)
            {
                int hi = HexValue(rawName[i + 1]);
                int lo = HexValue(rawName[i + 2]);
                if (hi >= 0 && lo >= 0)
                {
                    sb.Append((char)((hi << 4) | lo));
                    i += 2;
                    continue;
                }
            }
            sb.Append((char)rawName[i]);
        }
        return sb.ToString();
    }

    public static byte[] DecodeLiteralString(ReadOnlySpan<byte> raw)
    {
        if (raw.Length >= 2 && raw[0] == (byte)'(' && raw[^1] == (byte)')')
            raw = raw.Slice(1, raw.Length - 2);

        var output = new List<byte>(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            byte c = raw[i];
            if (c == (byte)'\\' && i + 1 < raw.Length)
            {
                byte next = raw[++i];
                switch (next)
                {
                    case (byte)'n': output.Add((byte)'\n'); break;
                    case (byte)'r': output.Add((byte)'\r'); break;
                    case (byte)'t': output.Add((byte)'\t'); break;
                    case (byte)'b': output.Add((byte)'\b'); break;
                    case (byte)'f': output.Add((byte)'\f'); break;
                    case (byte)'(': output.Add((byte)'('); break;
                    case (byte)')': output.Add((byte)')'); break;
                    case (byte)'\\': output.Add((byte)'\\'); break;
                    case (byte)'\r':
                        if (i + 1 < raw.Length && raw[i + 1] == (byte)'\n') i++;
                        break;
                    case (byte)'\n':
                        break;
                    default:
                        if (next >= (byte)'0' && next <= (byte)'7')
                        {
                            int val = next - (byte)'0';
                            for (int k = 0; k < 2 && i + 1 < raw.Length; k++)
                            {
                                byte oct = raw[i + 1];
                                if (oct >= (byte)'0' && oct <= (byte)'7')
                                {
                                    val = (val << 3) | (oct - (byte)'0');
                                    i++;
                                }
                                else break;
                            }
                            output.Add((byte)(val & 0xFF));
                        }
                        else
                        {
                            output.Add(next);
                        }
                        break;
                }
            }
            else
            {
                output.Add(c);
            }
        }
        return output.ToArray();
    }

    public static byte[] DecodeHexString(ReadOnlySpan<byte> raw)
    {
        if (raw.Length >= 2 && raw[0] == (byte)'<' && raw[^1] == (byte)'>')
            raw = raw.Slice(1, raw.Length - 2);

        var output = new List<byte>(raw.Length / 2 + 1);
        int high = -1;
        for (int i = 0; i < raw.Length; i++)
        {
            int val = HexValue(raw[i]);
            if (val < 0) continue;
            if (high < 0) high = val;
            else
            {
                output.Add((byte)((high << 4) | val));
                high = -1;
            }
        }
        if (high >= 0) output.Add((byte)(high << 4));
        return output.ToArray();
    }

    public static long ParseInt(ReadOnlySpan<byte> span)
    {
        if (System.Buffers.Text.Utf8Parser.TryParse(span, out long value, out _))
            return value;
        return 0;
    }

    public static double ParseDouble(ReadOnlySpan<byte> span)
    {
        if (System.Buffers.Text.Utf8Parser.TryParse(span, out double value, out _))
            return value;
        return 0.0;
    }

    private static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - (byte)'0',
        >= (byte)'a' and <= (byte)'f' => b - (byte)'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - (byte)'A' + 10,
        _ => -1
    };
}
