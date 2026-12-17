using System.Security.Cryptography;
using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Syntax;

namespace PdfX.Core.Security;

public sealed class PreparedSignaturePackage
{
    public byte[] PreparedPdfBytes { get; init; } = Array.Empty<byte>();
    public long[] ByteRange { get; init; } = new long[4];
    public string Sha256DigestHex { get; init; } = "";
    public int ContentsHexOffset { get; init; }
    public int ContentsHexLength { get; init; }
}

public static class PdfExternalSignature
{
    private const int SignatureHexSize = 8192;

    public static PreparedSignaturePackage PrepareForExternalSigning(
        PdfDocument doc,
        string signerName,
        string reason = "Digitally signed via PdfX NetWasm",
        string location = "Client-Side Zero-Upload")
    {
        var sigDict = new PdfDictionary();
        sigDict.SetName("Type", "Sig");
        sigDict.SetName("Filter", "Adobe.PPKLite");
        sigDict.SetName("SubFilter", "adbe.pkcs7.detached");
        sigDict.SetString("Name", signerName);
        sigDict.SetString("Reason", reason);
        sigDict.SetString("Location", location);
        sigDict["ByteRange"] = new PdfArray(
            new PdfInt(0), new PdfInt(1000000000),
            new PdfInt(1000000000), new PdfInt(1000000000));
        sigDict["Contents"] = new PdfString(new byte[SignatureHexSize / 2], isHex: true);

        var sigRef = doc.AddObject(sigDict);
        var pages = doc.GetPageRefs();
        var pageRef = pages.Count > 0 ? pages[0] : doc.AddBlankPage();

        var widget = new PdfDictionary();
        widget.SetName("Type", "Annot");
        widget.SetName("Subtype", "Widget");
        widget.SetName("FT", "Sig");
        widget.SetString("T", "PdfXSignature1");
        widget["V"] = sigRef;
        widget["P"] = pageRef;
        widget["Rect"] = new PdfArray(new PdfReal(0), new PdfReal(0), new PdfReal(0), new PdfReal(0));
        var widgetRef = doc.AddObject(widget);

        var acro = doc.Resolve(doc.Catalog!["AcroForm"]) as PdfDictionary;
        if (acro is null)
        {
            acro = new PdfDictionary();
            acro["Fields"] = new PdfArray();
            doc.Catalog["AcroForm"] = doc.AddObject(acro);
        }
        acro.SetInt("SigFlags", 3);
        ((PdfArray)doc.Resolve(acro["Fields"])!).Add(widgetRef);

        byte[] rawPdf = doc.ToArray();
        var hexNeedle = Encoding.ASCII.GetBytes("<" + new string('0', SignatureHexSize) + ">");
        int contentsStart = rawPdf.AsSpan().IndexOf(hexNeedle);
        if (contentsStart < 0)
            throw new InvalidOperationException("Signature /Contents placeholder not found.");

        int contentsEnd = contentsStart + hexNeedle.Length;
        long[] byteRange = [0, contentsStart, contentsEnd, rawPdf.Length - contentsEnd];

        var brNeedle = Encoding.ASCII.GetBytes("[0 1000000000 1000000000 1000000000]");
        int brIdx = rawPdf.AsSpan().IndexOf(brNeedle);
        if (brIdx >= 0)
        {
            string actual = $"[{byteRange[0]} {byteRange[1]} {byteRange[2]} {byteRange[3]}]";
            string padded = actual.PadRight(brNeedle.Length, ' ');
            Encoding.ASCII.GetBytes(padded).CopyTo(rawPdf, brIdx);
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(rawPdf, (int)byteRange[0], (int)byteRange[1]);
        hasher.AppendData(rawPdf, (int)byteRange[2], (int)byteRange[3]);
        byte[] digest = hasher.GetHashAndReset();

        return new PreparedSignaturePackage
        {
            PreparedPdfBytes = rawPdf,
            ByteRange = byteRange,
            Sha256DigestHex = Convert.ToHexString(digest).ToLowerInvariant(),
            ContentsHexOffset = contentsStart + 1,
            ContentsHexLength = SignatureHexSize
        };
    }

    public static byte[] InjectDetachedCmsSignature(PreparedSignaturePackage pkg, ReadOnlySpan<byte> derCmsSignature)
    {
        string hex = Convert.ToHexString(derCmsSignature);
        if (hex.Length > pkg.ContentsHexLength)
            throw new ArgumentException("Signature exceeds reserved placeholder buffer.");

        byte[] result = pkg.PreparedPdfBytes.ToArray();
        string paddedHex = hex.PadRight(pkg.ContentsHexLength, '0');
        Encoding.ASCII.GetBytes(paddedHex).CopyTo(result, pkg.ContentsHexOffset);
        return result;
    }
}
