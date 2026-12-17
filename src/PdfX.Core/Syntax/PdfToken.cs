namespace PdfX.Core.Syntax;

public enum PdfTokenKind : byte
{
    None = 0,
    Eof,
    Integer,
    Real,
    Name,
    LiteralString,
    HexString,
    ArrayStart,      // [
    ArrayEnd,        // ]
    DictStart,       // <<
    DictEnd,         // >>
    Keyword,         // obj, endobj, stream, endstream, xref, trailer, startxref, R, true, false, null
}

public readonly struct PdfToken
{
    public PdfTokenKind Kind { get; }
    public int Start { get; }
    public int Length { get; }

    public PdfToken(PdfTokenKind kind, int start, int length)
    {
        Kind = kind;
        Start = start;
        Length = length;
    }

    public ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> source) => source.Slice(Start, Length);
}
