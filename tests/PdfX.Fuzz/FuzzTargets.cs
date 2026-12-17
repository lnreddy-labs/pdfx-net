using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.IO;
using PdfX.Core.Redaction;
using PdfX.Core.Security;
using PdfX.Core.Syntax;

namespace PdfX.Fuzz;

public static class FuzzTargets
{
    public static readonly string[] AllTargetNames = ["lexer", "parser", "stream", "redaction"];

    public static void RunTarget(string targetName, ReadOnlySpan<byte> data, bool swallowGraceful)
    {
        try
        {
            switch (targetName)
            {
                case "lexer":
                    FuzzLexer(data);
                    break;
                case "parser":
                    FuzzParserAndOpen(data);
                    break;
                case "stream":
                    FuzzStreamDecode(data);
                    break;
                case "redaction":
                    FuzzRedactionAudit(data);
                    break;
                default:
                    throw new ArgumentException($"Unknown fuzz target '{targetName}'.");
            }
        }
        catch (Exception ex) when (swallowGraceful && IsGracefulRejection(ex))
        {
            // Expected graceful rejection of malformed PDF input.
        }
    }

    public static void FuzzLexer(ReadOnlySpan<byte> data)
    {
        var lexer = new PdfLexer(data, 0);
        int maxTokens = Math.Min(data.Length + 16, 200_000);
        int count = 0;

        while (!lexer.IsAtEnd && count++ < maxTokens)
        {
            int before = lexer.Position;
            var tok = lexer.NextToken();
            if (tok.Kind == PdfTokenKind.Eof) break;

            var slice = tok.Slice(data);
            switch (tok.Kind)
            {
                case PdfTokenKind.Name:
                    _ = PdfLexer.DecodeName(slice);
                    break;
                case PdfTokenKind.LiteralString:
                    _ = PdfLexer.DecodeLiteralString(slice);
                    break;
                case PdfTokenKind.HexString:
                    _ = PdfLexer.DecodeHexString(slice);
                    break;
                case PdfTokenKind.Integer:
                    _ = PdfLexer.ParseInt(slice);
                    break;
                case PdfTokenKind.Real:
                    _ = PdfLexer.ParseDouble(slice);
                    break;
            }

            if (lexer.Position <= before)
                throw new InvalidOperationException($"PdfLexer failed to advance at position {before} on token {tok.Kind}.");
        }
    }

    public static void FuzzParserAndOpen(ReadOnlySpan<byte> data)
    {
        byte[] bytes = data.ToArray();
        var parser = new PdfParser(bytes);
        _ = parser.ParseAll();

        using var doc = PdfDocument.Open(bytes);
        int pages = doc.PageCount;
        _ = doc.GetPagesInfo();
        _ = doc.GetMetadata();
        _ = PdfSecurityHandler.InspectSecurity(doc);
        _ = PdfFontAuditor.AuditFonts(doc);
        _ = doc.ListBookmarkTitles();
        _ = doc.ListLayerNames();
        _ = doc.ListAttachmentNames();

        if (pages > 0)
        {
            try
            {
                _ = doc.GetPageContentBytes(0);
            }
            catch (Exception ex) when (IsGracefulRejection(ex))
            {
            }
        }

        _ = doc.ToArray(new PdfSaveOptions { Incremental = false });
    }

    public static void FuzzStreamDecode(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return;

        // Mode 1: interpret first byte as filter/predictor configuration, rest as raw stream payload.
        byte selector = data[0];
        byte[] payload = data.Slice(1).ToArray();
        var dict = new PdfDictionary();

        switch (selector & 0x07)
        {
            case 0:
                dict.SetName("Filter", "FlateDecode");
                break;
            case 1:
                dict.SetName("Filter", "FlateDecode");
                if (payload.Length >= 4)
                {
                    var parms = new PdfDictionary();
                    parms.SetInt("Predictor", 10 + (payload[0] % 6));
                    parms.SetInt("Columns", Math.Clamp((int)payload[1], 1, 64));
                    parms.SetInt("Colors", Math.Clamp((payload[2] % 4) + 1, 1, 4));
                    parms.SetInt("BitsPerComponent", (payload[3] & 1) == 0 ? 8 : 16);
                    dict["DecodeParms"] = parms;
                    payload = payload[4..];
                }
                break;
            case 2:
                dict.SetName("Filter", "ASCIIHexDecode");
                break;
            case 3:
                dict.SetName("Filter", "ASCII85Decode");
                break;
            case 4:
                dict.SetName("Filter", "LZWDecode");
                break;
            case 5:
                dict.SetName("Filter", "RunLengthDecode");
                break;
            case 6:
                dict["Filter"] = new PdfArray(new PdfName("ASCIIHexDecode"), new PdfName("FlateDecode"));
                break;
            default:
                dict["Filter"] = new PdfArray(new PdfName("ASCII85Decode"), new PdfName("FlateDecode"));
                break;
        }

        var stm = new PdfStream(dict, payload);
        _ = stm.GetDecodedBytes();

        // Mode 2: if input looks like a PDF, decode every stream object inside it.
        if (data.Length >= 5 && data[0] == (byte)'%' && data[1] == (byte)'P')
        {
            using var doc = PdfDocument.Open(data.ToArray());
            foreach (var obj in doc.Objects.Values)
            {
                if (obj is PdfStream pdfStream)
                {
                    try
                    {
                        _ = pdfStream.GetDecodedBytes();
                    }
                    catch (Exception ex) when (IsGracefulRejection(ex))
                    {
                    }
                }
            }
        }
    }

    public static void FuzzRedactionAudit(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return;

        // If input starts with %PDF-, audit the full document; otherwise treat input as a raw content stream.
        if (data.Length >= 5 && data[0] == (byte)'%' && data[1] == (byte)'P')
        {
            using var doc = PdfDocument.Open(data.ToArray());
            _ = PdfRedactor.AuditFakeRedactions(doc);
            _ = PdfRedactor.Redact(doc, new RedactionOptions
            {
                Patterns = [@"\d{3}-\d{2}-\d{4}"],
                DrawBlackoutBar = true,
                ScrubMetadata = true
            });
            return;
        }

        using var synth = PdfDocument.Create();
        synth.AddBlankPage();
        synth.SetPageContentBytes(0, data.ToArray(), compress: false);
        _ = PdfRedactor.AuditFakeRedactions(synth);
        _ = PdfRedactor.Redact(synth, new RedactionOptions
        {
            Patterns = [@"secret|\d{3}-\d{2}-\d{4}"],
            DrawBlackoutBar = true,
            ScrubMetadata = false
        });
    }

    public static bool IsGracefulRejection(Exception ex)
    {
        if (ex is FormatException or InvalidDataException or NotSupportedException)
            return true;

        string? ns = ex.GetType().Namespace;
        if (ns is not null && (ns.Equals("PdfX", StringComparison.Ordinal) || ns.StartsWith("PdfX.", StringComparison.Ordinal)))
            return true;

        return false;
    }
}
