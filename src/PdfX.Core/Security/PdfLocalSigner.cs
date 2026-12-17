#if PDFX_HAS_PKCS
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using PdfX.Core.Document;

namespace PdfX.Core.Security;

public sealed class PdfSignResult
{
    public byte[] SignedPdfBytes { get; init; } = Array.Empty<byte>();
    public long[] ByteRange { get; init; } = new long[4];
    public string Sha256DigestHex { get; init; } = "";
    public string FieldName { get; init; } = "";
    public string SubFilter { get; init; } = "adbe.pkcs7.detached";
    public bool UsedIncrementalSave { get; init; }
    public int CmsSignatureLength { get; init; }
}

/// <summary>
/// Local CMS/PKCS#7 detached signer using X509Certificate2 and SignedCms (net10.0).
/// Supports adbe.pkcs7.detached and ETSI.CAdES.detached with SHA-256 and signing-time attribute.
/// </summary>
public static class PdfLocalSigner
{
    private const string Sha256Oid = "2.16.840.1.101.3.4.2.1";
    private const string SigningCertificateV2Oid = "1.2.840.113549.1.9.16.2.47";

    public static PdfSignResult SignDocument(
        PdfDocument doc,
        X509Certificate2 certificate,
        PdfSignaturePrepareOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(certificate);

        options ??= new PdfSignaturePrepareOptions();
        if (string.IsNullOrWhiteSpace(options.SignerName))
            options.SignerName = certificate.GetNameInfo(X509NameType.SimpleName, false) ?? certificate.Subject;

        DateTimeOffset signingTime = (options.SigningTime ?? DateTimeOffset.UtcNow).ToUniversalTime();
        options.SigningTime = signingTime;

        var pkg = PdfExternalSignature.PrepareForExternalSigning(doc, options);
        byte[] signedData = PdfExternalSignature.ExtractSignedBytes(pkg.PreparedPdfBytes, pkg.ByteRange);

        bool cades = string.Equals(pkg.SubFilter, "ETSI.CAdES.detached", StringComparison.OrdinalIgnoreCase);
        byte[] derCms = ComputeDetachedCmsSignature(signedData, certificate, signingTime, includeCadesSigningCertV2: cades);
        byte[] signedPdf = PdfExternalSignature.InjectDetachedCmsSignature(pkg, derCms);

        return new PdfSignResult
        {
            SignedPdfBytes = signedPdf,
            ByteRange = pkg.ByteRange,
            Sha256DigestHex = pkg.Sha256DigestHex,
            FieldName = pkg.FieldName,
            SubFilter = pkg.SubFilter,
            UsedIncrementalSave = pkg.UsedIncrementalSave,
            CmsSignatureLength = derCms.Length
        };
    }

    public static PdfSignResult SignBytes(
        ReadOnlyMemory<byte> pdfBytes,
        X509Certificate2 certificate,
        PdfSignaturePrepareOptions? options = null)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        return SignDocument(doc, certificate, options);
    }

    public static byte[] ComputeDetachedCmsSignature(
        byte[] contentBytes,
        X509Certificate2 certificate,
        DateTimeOffset? signingTime = null,
        bool includeCadesSigningCertV2 = false)
    {
        ArgumentNullException.ThrowIfNull(contentBytes);
        ArgumentNullException.ThrowIfNull(certificate);

        if (!certificate.HasPrivateKey)
            throw new ArgumentException("Signing certificate must contain a private key.", nameof(certificate));

        var contentInfo = new ContentInfo(contentBytes);
        var signedCms = new SignedCms(contentInfo, detached: true);

        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, certificate)
        {
            DigestAlgorithm = new Oid(Sha256Oid),
            IncludeOption = X509IncludeOption.WholeChain
        };

        DateTime utcTime = (signingTime ?? DateTimeOffset.UtcNow).UtcDateTime;
        signer.SignedAttributes.Add(new Pkcs9SigningTime(utcTime));

        if (includeCadesSigningCertV2)
        {
            byte[] certHash = SHA256.HashData(certificate.RawData);
            byte[] signingCertV2Der = EncodeSigningCertificateV2(certHash);
            signer.SignedAttributes.Add(new CryptographicAttributeObject(
                new Oid(SigningCertificateV2Oid),
                new AsnEncodedDataCollection(new AsnEncodedData(SigningCertificateV2Oid, signingCertV2Der))));
        }

        signedCms.ComputeSignature(signer, silent: true);
        return signedCms.Encode();
    }

    private static byte[] EncodeSigningCertificateV2(byte[] certSha256Hash)
    {
        // RFC 5035:
        // SigningCertificateV2 ::= SEQUENCE { certs SEQUENCE OF ESSCertIDv2 }
        // ESSCertIDv2 ::= SEQUENCE { hashAlgorithm DEFAULT sha256, certHash OCTET STRING }
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        using (writer.PushSequence())
        using (writer.PushSequence())
        {
            writer.WriteOctetString(certSha256Hash);
        }
        return writer.Encode();
    }
}
#endif
