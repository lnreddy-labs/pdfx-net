using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PdfX.Core.Document;
using PdfX.Core.IO;
using PdfX.Core.Syntax;

namespace PdfX.Core.Security;

public sealed class PdfSignaturePrepareOptions
{
    public string SignerName { get; set; } = "PdfX Signer";
    public string Reason { get; set; } = "Digitally signed via PdfX";
    public string Location { get; set; } = "Client-Side Zero-Upload";

    /// <summary>
    /// Optional signature field name (/T). When null or empty, a unique name (Signature1, Signature2, ...) is generated.
    /// </summary>
    public string? FieldName { get; set; }

    /// <summary>
    /// PDF signature SubFilter name. Defaults to "adbe.pkcs7.detached"; also supports "ETSI.CAdES.detached".
    /// </summary>
    public string SubFilter { get; set; } = "adbe.pkcs7.detached";

    /// <summary>
    /// When true and the document supports incremental saving, appends the signature as a byte-preserving
    /// incremental update so any prior signatures remain intact.
    /// </summary>
    public bool Incremental { get; set; } = true;

    /// <summary>
    /// Reserved raw byte capacity for the DER CMS signature inside /Contents (hex placeholder is 2x this length).
    /// </summary>
    public int ReservedSignatureBytes { get; set; } = 8192;

    /// <summary>
    /// Optional signing timestamp for /M. Defaults to UTC now.
    /// </summary>
    public DateTimeOffset? SigningTime { get; set; }

    /// <summary>
    /// Optional callback that receives the raw CMS SignerInfo signature value bytes and returns a DER-encoded
    /// RFC 3161 TimeStampToken to attach as the unsigned <c>id-aa-signatureTimeStampToken</c> attribute (PAdES-B-T).
    /// </summary>
    public Func<byte[], byte[]>? TimestampTokenProvider { get; set; }

    /// <summary>
    /// Optional pre-built DER-encoded RFC 3161 TimeStampToken to attach as <c>id-aa-signatureTimeStampToken</c>.
    /// </summary>
    public byte[]? TimestampToken { get; set; }

    /// <summary>
    /// Policy OID used when generating local RFC 3161 timestamps via <c>TsaCertificate</c>.
    /// </summary>
    public string TimestampPolicyOid { get; set; } = "1.2.3.4.1";

#if PDFX_HAS_PKCS
    /// <summary>
    /// Optional local TSA signing certificate for offline RFC 3161 timestamping (PAdES-B-T).
    /// When set (and <see cref="TimestampTokenProvider"/> is not set), a local RFC 3161 timestamp token
    /// is automatically generated over the SignerInfo signature value.
    /// </summary>
    public System.Security.Cryptography.X509Certificates.X509Certificate2? TsaCertificate { get; set; }
#endif
}

public sealed class PreparedSignaturePackage
{
    public byte[] PreparedPdfBytes { get; init; } = Array.Empty<byte>();
    public long[] ByteRange { get; init; } = new long[4];
    public string Sha256DigestHex { get; init; } = "";
    public int ContentsHexOffset { get; init; }
    public int ContentsHexLength { get; init; }
    public string FieldName { get; init; } = "";
    public bool UsedIncrementalSave { get; init; }
    public string SubFilter { get; init; } = "adbe.pkcs7.detached";
}

public static class PdfExternalSignature
{
    private const int DefaultReservedSignatureBytes = 4096;
    private const string ByteRangePlaceholder = "[0 1000000000 1000000000 1000000000]";

    public static PreparedSignaturePackage PrepareForExternalSigning(
        PdfDocument doc,
        string signerName,
        string reason = "Digitally signed via PdfX NetWasm",
        string location = "Client-Side Zero-Upload")
    {
        return PrepareForExternalSigning(doc, new PdfSignaturePrepareOptions
        {
            SignerName = signerName,
            Reason = reason,
            Location = location,
            ReservedSignatureBytes = DefaultReservedSignatureBytes
        });
    }

    public static PreparedSignaturePackage PrepareForExternalSigning(
        PdfDocument doc,
        PdfSignaturePrepareOptions options)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(options);

        return PrepareInternal(doc, options, isDocumentTimestamp: false);
    }

    /// <summary>
    /// Prepares a PDF document with an ISO 32000-2 §12.8.5 <c>/Type /DocTimeStamp</c>,
    /// <c>/SubFilter /ETSI.RFC3161</c> placeholder dictionary for PAdES-B-LTA document timestamping.
    /// </summary>
    public static PreparedSignaturePackage PrepareForDocumentTimestamp(
        PdfDocument doc,
        PdfSignaturePrepareOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var effective = options is null
            ? new PdfSignaturePrepareOptions
            {
                SubFilter = "ETSI.RFC3161",
                Incremental = true,
                ReservedSignatureBytes = 8192
            }
            : new PdfSignaturePrepareOptions
            {
                SignerName = options.SignerName,
                Reason = options.Reason,
                Location = options.Location,
                FieldName = options.FieldName,
                SubFilter = "ETSI.RFC3161",
                Incremental = options.Incremental,
                ReservedSignatureBytes = options.ReservedSignatureBytes,
                SigningTime = options.SigningTime
            };

        return PrepareInternal(doc, effective, isDocumentTimestamp: true);
    }

    private static PreparedSignaturePackage PrepareInternal(
        PdfDocument doc,
        PdfSignaturePrepareOptions options,
        bool isDocumentTimestamp)
    {
        if (options.ReservedSignatureBytes < 32)
            throw new ArgumentOutOfRangeException(nameof(options), "ReservedSignatureBytes must be at least 32.");

        int reservedHexLength = options.ReservedSignatureBytes * 2;
        string subFilter = isDocumentTimestamp
            ? "ETSI.RFC3161"
            : string.IsNullOrWhiteSpace(options.SubFilter)
                ? "adbe.pkcs7.detached"
                : options.SubFilter.TrimStart('/');
        DateTimeOffset signingTime = (options.SigningTime ?? DateTimeOffset.UtcNow).ToUniversalTime();

        var sigDict = new PdfDictionary();
        sigDict.SetName("Type", isDocumentTimestamp ? "DocTimeStamp" : "Sig");
        sigDict.SetName("Filter", "Adobe.PPKLite");
        sigDict.SetName("SubFilter", subFilter);
        if (!isDocumentTimestamp)
        {
            if (!string.IsNullOrEmpty(options.SignerName))
                sigDict.SetString("Name", options.SignerName);
            if (!string.IsNullOrEmpty(options.Reason))
                sigDict.SetString("Reason", options.Reason);
            if (!string.IsNullOrEmpty(options.Location))
                sigDict.SetString("Location", options.Location);
            sigDict.SetString("M", FormatPdfDate(signingTime));
        }
        sigDict["ByteRange"] = new PdfArray(
            new PdfInt(0), new PdfInt(1000000000),
            new PdfInt(1000000000), new PdfInt(1000000000));
        sigDict["Contents"] = new PdfString(new byte[options.ReservedSignatureBytes], isHex: true);

        var sigRef = doc.AddObject(sigDict);
        var pages = doc.GetPageRefs();
        var pageRef = pages.Count > 0 ? pages[0] : doc.AddBlankPage();

        var catalog = doc.Catalog ?? throw new InvalidOperationException("PDF document has no /Catalog.");
        var acroObj = catalog["AcroForm"];
        var acro = doc.Resolve(acroObj) as PdfDictionary;
        if (acro is null)
        {
            acro = new PdfDictionary();
            acro["Fields"] = new PdfArray();
            catalog["AcroForm"] = doc.AddObject(acro);
            doc.MarkDirty(doc.CatalogRef);
        }
        else if (acroObj is PdfIndirectRef acroRef)
        {
            doc.MarkDirty(acroRef);
        }
        else
        {
            doc.MarkDirty(doc.CatalogRef);
        }

        acro.SetInt("SigFlags", 3);

        var fieldsObj = acro["Fields"];
        var fields = doc.Resolve(fieldsObj) as PdfArray;
        if (fields is null)
        {
            fields = new PdfArray();
            acro["Fields"] = fields;
        }
        else if (fieldsObj is PdfIndirectRef fieldsRef)
        {
            doc.MarkDirty(fieldsRef);
        }

        string defaultPrefix = isDocumentTimestamp ? "DocTimeStamp" : "Signature";
        string fieldName = ResolveUniqueFieldName(doc, fields, options.FieldName, defaultPrefix);

        var widget = new PdfDictionary();
        widget.SetName("Type", "Annot");
        widget.SetName("Subtype", "Widget");
        widget.SetName("FT", "Sig");
        widget.SetString("T", fieldName);
        widget["V"] = sigRef;
        widget["P"] = pageRef;
        widget.SetInt("F", 132); // Print | Locked
        widget["Rect"] = new PdfArray(new PdfReal(0), new PdfReal(0), new PdfReal(0), new PdfReal(0));
        var widgetRef = doc.AddObject(widget);

        fields.Add(widgetRef);

        if (doc.Resolve(pageRef) is PdfDictionary pageDict)
        {
            var annotsObj = pageDict["Annots"];
            if (doc.Resolve(annotsObj) is PdfArray annots)
            {
                annots.Add(widgetRef);
                if (annotsObj is PdfIndirectRef annotsRef)
                    doc.MarkDirty(annotsRef);
                else
                    doc.MarkDirty(pageRef);
            }
            else
            {
                pageDict["Annots"] = new PdfArray(widgetRef);
                doc.MarkDirty(pageRef);
            }
        }

        var saveResult = doc.SaveDetailed(new PdfSaveOptions { Incremental = options.Incremental });
        byte[] rawPdf = saveResult.Bytes;
        int searchStart = saveResult.UsedIncrementalSave ? saveResult.PreservedOriginalBytes : 0;

        byte[] hexNeedle = Encoding.ASCII.GetBytes("<" + new string('0', reservedHexLength) + ">");
        int relContentsStart = rawPdf.AsSpan(searchStart).IndexOf(hexNeedle);
        if (relContentsStart < 0)
            throw new InvalidOperationException("Signature /Contents placeholder not found.");

        int contentsStart = searchStart + relContentsStart;
        int contentsEnd = contentsStart + hexNeedle.Length;
        long[] byteRange = [0, contentsStart, contentsEnd, rawPdf.Length - contentsEnd];

        byte[] brNeedle = Encoding.ASCII.GetBytes(ByteRangePlaceholder);
        int relBrIdx = rawPdf.AsSpan(searchStart).IndexOf(brNeedle);
        if (relBrIdx < 0)
            throw new InvalidOperationException("Signature /ByteRange placeholder not found.");

        int brIdx = searchStart + relBrIdx;
        string actual = $"[{byteRange[0]} {byteRange[1]} {byteRange[2]} {byteRange[3]}]";
        if (actual.Length > brNeedle.Length)
            throw new InvalidOperationException("Computed /ByteRange exceeds reserved placeholder width.");

        string padded = actual.PadRight(brNeedle.Length, ' ');
        Encoding.ASCII.GetBytes(padded).CopyTo(rawPdf, brIdx);

        byte[] digest = ComputeSha256OverByteRange(rawPdf, byteRange);

        return new PreparedSignaturePackage
        {
            PreparedPdfBytes = rawPdf,
            ByteRange = byteRange,
            Sha256DigestHex = Convert.ToHexString(digest).ToLowerInvariant(),
            ContentsHexOffset = contentsStart + 1,
            ContentsHexLength = reservedHexLength,
            FieldName = fieldName,
            UsedIncrementalSave = saveResult.UsedIncrementalSave,
            SubFilter = subFilter
        };
    }

    public static byte[] InjectDetachedCmsSignature(PreparedSignaturePackage pkg, ReadOnlySpan<byte> derCmsSignature)
    {
        ArgumentNullException.ThrowIfNull(pkg);
        if (derCmsSignature.IsEmpty)
            throw new ArgumentException("DER CMS signature cannot be empty.", nameof(derCmsSignature));

        int requiredHexLen = derCmsSignature.Length * 2;
        if (requiredHexLen > pkg.ContentsHexLength)
            throw new ArgumentException(
                $"Signature ({derCmsSignature.Length} bytes / {requiredHexLen} hex chars) exceeds reserved placeholder buffer ({pkg.ContentsHexLength / 2} bytes / {pkg.ContentsHexLength} hex chars).",
                nameof(derCmsSignature));

        if (pkg.ContentsHexOffset < 1 || pkg.ContentsHexOffset + pkg.ContentsHexLength >= pkg.PreparedPdfBytes.Length)
            throw new InvalidOperationException("Invalid /Contents hex offset in prepared signature package.");

        byte[] result = pkg.PreparedPdfBytes.ToArray();
        string hex = Convert.ToHexString(derCmsSignature);
        string paddedHex = hex.PadRight(pkg.ContentsHexLength, '0');
        Encoding.ASCII.GetBytes(paddedHex).CopyTo(result, pkg.ContentsHexOffset);
        return result;
    }

    /// <summary>
    /// Given a prepared PDF (with a zero-filled /Contents placeholder and finalized /ByteRange) and a DER-encoded
    /// CMS/PKCS#7 detached signature, hex-encodes and patches the signature into /Contents with zero-padding,
    /// verifying it fits the reserved size without shifting any bytes.
    /// </summary>
    public static byte[] EmbedDetachedCmsSignature(ReadOnlySpan<byte> preparedPdfBytes, ReadOnlySpan<byte> derCmsSignature)
    {
        if (preparedPdfBytes.IsEmpty)
            throw new ArgumentException("Prepared PDF bytes cannot be empty.", nameof(preparedPdfBytes));
        if (derCmsSignature.IsEmpty)
            throw new ArgumentException("DER CMS signature cannot be empty.", nameof(derCmsSignature));

        byte[] copy = preparedPdfBytes.ToArray();
        using var doc = PdfDocument.Open(copy);

        long[]? matchedByteRange = null;
        int matchedHexOffset = -1;
        int matchedHexLength = -1;

        foreach (var kv in doc.Objects)
        {
            if (kv.Value is not PdfDictionary dict) continue;
            if (!IsSignatureDictionary(dict)) continue;

            if (!TryReadByteRange(doc.Resolve(dict["ByteRange"]) as PdfArray, out long[] br))
                continue;

            if (br[0] != 0 || br[1] <= 0 || br[2] <= br[1] + 2 || br[3] < 0)
                continue;
            if (br[2] + br[3] != copy.Length)
                continue;

            int openAngle = (int)br[1];
            int closeAngle = (int)br[2] - 1;
            if (copy[openAngle] != (byte)'<' || copy[closeAngle] != (byte)'>')
                continue;

            int hexOffset = openAngle + 1;
            int hexLen = closeAngle - hexOffset;
            if (hexLen <= 0 || (hexLen & 1) != 0)
                continue;

            if (!IsAllAsciiZero(copy.AsSpan(hexOffset, hexLen)))
                continue;

            matchedByteRange = br;
            matchedHexOffset = hexOffset;
            matchedHexLength = hexLen;
            break;
        }

        if (matchedByteRange is null)
            throw new InvalidOperationException("No prepared signature placeholder with matching /ByteRange and zero-filled /Contents was found.");

        int requiredHexLen = derCmsSignature.Length * 2;
        if (requiredHexLen > matchedHexLength)
            throw new ArgumentException(
                $"Signature ({derCmsSignature.Length} bytes / {requiredHexLen} hex chars) exceeds reserved /Contents placeholder ({matchedHexLength / 2} bytes / {matchedHexLength} hex chars).",
                nameof(derCmsSignature));

        string hex = Convert.ToHexString(derCmsSignature);
        string paddedHex = hex.PadRight(matchedHexLength, '0');
        Encoding.ASCII.GetBytes(paddedHex).CopyTo(copy, matchedHexOffset);
        return copy;
    }

    public static byte[] ExtractSignedBytes(ReadOnlySpan<byte> pdfBytes, long[] byteRange)
    {
        if (byteRange is null || byteRange.Length != 4)
            throw new ArgumentException("ByteRange must contain 4 elements.", nameof(byteRange));

        long b0 = byteRange[0], b1 = byteRange[1], b2 = byteRange[2], b3 = byteRange[3];
        if (b0 < 0 || b1 < 0 || b2 < 0 || b3 < 0
            || b0 + b1 > pdfBytes.Length
            || b2 + b3 > pdfBytes.Length)
            throw new ArgumentOutOfRangeException(nameof(byteRange), "ByteRange exceeds PDF buffer bounds.");

        var combined = new byte[checked((int)(b1 + b3))];
        pdfBytes.Slice((int)b0, (int)b1).CopyTo(combined.AsSpan(0, (int)b1));
        pdfBytes.Slice((int)b2, (int)b3).CopyTo(combined.AsSpan((int)b1, (int)b3));
        return combined;
    }

    public static byte[] ComputeSha256OverByteRange(ReadOnlySpan<byte> pdfBytes, long[] byteRange)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(pdfBytes.Slice((int)byteRange[0], (int)byteRange[1]));
        hasher.AppendData(pdfBytes.Slice((int)byteRange[2], (int)byteRange[3]));
        return hasher.GetHashAndReset();
    }

    internal static bool IsSignatureDictionary(PdfDictionary dict)
    {
        string? type = dict.GetName("Type");
        if (string.Equals(type, "Sig", StringComparison.Ordinal)
            || string.Equals(type, "DocTimeStamp", StringComparison.Ordinal))
            return true;
        return dict.ContainsKey("ByteRange") && dict.ContainsKey("Contents") && dict.ContainsKey("Filter");
    }

    internal static bool TryReadByteRange(PdfArray? arr, out long[] byteRange)
    {
        byteRange = Array.Empty<long>();
        if (arr is null || arr.Count != 4)
            return false;

        var values = new long[4];
        for (int i = 0; i < 4; i++)
        {
            if (arr[i] is not PdfInt pi)
                return false;
            values[i] = pi.Value;
        }
        byteRange = values;
        return true;
    }

    private static bool IsAllAsciiZero(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != (byte)'0')
                return false;
        }
        return true;
    }

    private static string ResolveUniqueFieldName(PdfDocument doc, PdfArray fields, string? requestedName, string defaultPrefix = "Signature")
    {
        var existing = new HashSet<string>(StringComparer.Ordinal);
        CollectFieldNames(doc, fields, "", existing);

        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            if (!existing.Contains(requestedName))
                return requestedName;

            int suffix = 2;
            while (existing.Contains($"{requestedName}_{suffix}"))
                suffix++;
            return $"{requestedName}_{suffix}";
        }

        int index = 1;
        while (existing.Contains($"{defaultPrefix}{index}"))
            index++;
        return $"{defaultPrefix}{index}";
    }

    private static void CollectFieldNames(PdfDocument doc, PdfArray fields, string prefix, HashSet<string> names)
    {
        foreach (var item in fields.Items)
        {
            if (doc.Resolve(item) is not PdfDictionary dict) continue;
            string part = dict.GetString("T") ?? "";
            string full = string.IsNullOrEmpty(prefix) ? part : string.IsNullOrEmpty(part) ? prefix : $"{prefix}.{part}";
            if (!string.IsNullOrEmpty(full))
                names.Add(full);
            if (doc.Resolve(dict["Kids"]) is PdfArray kids && kids.Count > 0)
                CollectFieldNames(doc, kids, full, names);
        }
    }

    private static string FormatPdfDate(DateTimeOffset utc) =>
        string.Create(CultureInfo.InvariantCulture, $"D:{utc:yyyyMMddHHmmss}+00'00'");
}
