using PdfX.Core.IO;
using PdfX.Core.Syntax;

namespace PdfX.Core.Filters;

/// <summary>
/// Orchestrates PDF stream filter chains, abbreviated filter names, /DecodeParms alignment,
/// predictors, decompression limits, and pass-through image codecs.
/// </summary>
public static class PdfFilterPipeline
{
    public static PdfFilterDecodeResult Decode(PdfDictionary streamDict, byte[] rawBytes, PdfParserOptions? options = null)
    {
        options ??= PdfParserOptions.Default;

        var filterObj = streamDict["Filter"];
        if (filterObj is null)
            return new PdfFilterDecodeResult { Bytes = rawBytes };

        var filters = new List<string>();
        if (filterObj is PdfName single)
        {
            filters.Add(single.Value);
        }
        else if (filterObj is PdfArray arr)
        {
            foreach (var item in arr.Items)
            {
                if (item is PdfName n)
                    filters.Add(n.Value);
            }
        }
        else
        {
            throw new PdfFilterException("Filter", "Invalid /Filter entry: expected a name or array of names.");
        }

        byte[] current = rawBytes;
        for (int i = 0; i < filters.Count; i++)
        {
            string rawName = filters[i];
            string canonical = NormalizeFilterName(rawName);
            PdfDictionary? decodeParms = GetDecodeParms(streamDict, i);

            switch (canonical)
            {
                case "FlateDecode":
                    current = FlateFilter.Decode(current, options);
                    if (decodeParms is not null)
                        current = PdfPredictor.Decode(current, decodeParms, options);
                    break;

                case "LZWDecode":
                    bool earlyChange = (decodeParms?.GetInt("EarlyChange") ?? 1) != 0;
                    current = LzwFilter.Decode(current, earlyChange, options);
                    if (decodeParms is not null)
                        current = PdfPredictor.Decode(current, decodeParms, options);
                    break;

                case "ASCIIHexDecode":
                    current = AsciiHexFilter.Decode(current, options);
                    break;

                case "ASCII85Decode":
                    current = Ascii85Filter.Decode(current, options);
                    break;

                case "RunLengthDecode":
                    current = RunLengthFilter.Decode(current, options);
                    break;

                case "DCTDecode":
                case "JPXDecode":
                case "CCITTFaxDecode":
                case "JBIG2Decode":
                    return new PdfFilterDecodeResult
                    {
                        Bytes = current,
                        HaltedAtFilter = canonical
                    };

                default:
                    throw new PdfFilterException(rawName, $"Unsupported PDF stream filter: '{rawName}'.");
            }
        }

        return new PdfFilterDecodeResult { Bytes = current };
    }

    public static string NormalizeFilterName(string name) => name switch
    {
        "AHx" or "ASCIIHexDecode" => "ASCIIHexDecode",
        "A85" or "ASCII85Decode" => "ASCII85Decode",
        "LZW" or "LZWDecode" => "LZWDecode",
        "Fl" or "FlateDecode" => "FlateDecode",
        "RL" or "RunLengthDecode" => "RunLengthDecode",
        "DCT" or "DCTDecode" => "DCTDecode",
        "CCF" or "CCITTFaxDecode" => "CCITTFaxDecode",
        "JPXDecode" => "JPXDecode",
        "JBIG2Decode" => "JBIG2Decode",
        _ => name
    };

    private static PdfDictionary? GetDecodeParms(PdfDictionary streamDict, int index)
    {
        var parms = streamDict["DecodeParms"] ?? streamDict["DP"];
        if (parms is PdfDictionary d)
            return d;
        if (parms is PdfArray a && index < a.Count && a[index] is PdfDictionary ad)
            return ad;
        return null;
    }
}
