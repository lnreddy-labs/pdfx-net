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
    public byte[] CmsSignatureBytes { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// Local CMS/PKCS#7 detached signer using X509Certificate2 and SignedCms (net10.0).
/// Supports adbe.pkcs7.detached, ETSI.CAdES.detached (PAdES-B-B / PAdES-B-T with RFC 3161 timestamps),
/// and ETSI.RFC3161 /DocTimeStamp incremental updates (PAdES-B-LTA).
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

        Func<byte[], byte[]>? tsProvider = ResolveTimestampProvider(options, signingTime);
        if (tsProvider is not null && options.ReservedSignatureBytes == 8192)
            options.ReservedSignatureBytes = 16384;

        var pkg = PdfExternalSignature.PrepareForExternalSigning(doc, options);
        byte[] signedData = PdfExternalSignature.ExtractSignedBytes(pkg.PreparedPdfBytes, pkg.ByteRange);

        bool cades = string.Equals(pkg.SubFilter, "ETSI.CAdES.detached", StringComparison.OrdinalIgnoreCase);
        byte[] derCms = ComputeDetachedCmsSignature(signedData, certificate, signingTime, includeCadesSigningCertV2: cades, tsProvider);
        byte[] signedPdf = PdfExternalSignature.InjectDetachedCmsSignature(pkg, derCms);

        return new PdfSignResult
        {
            SignedPdfBytes = signedPdf,
            ByteRange = pkg.ByteRange,
            Sha256DigestHex = pkg.Sha256DigestHex,
            FieldName = pkg.FieldName,
            SubFilter = pkg.SubFilter,
            UsedIncrementalSave = pkg.UsedIncrementalSave,
            CmsSignatureLength = derCms.Length,
            CmsSignatureBytes = derCms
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

    /// <summary>
    /// Appends an ISO 32000-2 §12.8.5 <c>/Type /DocTimeStamp</c>, <c>/SubFilter /ETSI.RFC3161</c> incremental update
    /// using <paramref name="timestampTokenProvider"/> invoked over the finalized <c>/ByteRange</c> bytes (PAdES-B-LTA).
    /// </summary>
    public static PdfSignResult SignDocumentTimestamp(
        PdfDocument doc,
        Func<byte[], byte[]> timestampTokenProvider,
        PdfSignaturePrepareOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(timestampTokenProvider);

        var pkg = PdfExternalSignature.PrepareForDocumentTimestamp(doc, options);
        byte[] signedData = PdfExternalSignature.ExtractSignedBytes(pkg.PreparedPdfBytes, pkg.ByteRange);
        byte[] derToken = timestampTokenProvider(signedData);
        if (derToken is null || derToken.Length == 0)
            throw new InvalidOperationException("Timestamp token provider returned an empty token.");

        byte[] signedPdf = PdfExternalSignature.InjectDetachedCmsSignature(pkg, derToken);
        return new PdfSignResult
        {
            SignedPdfBytes = signedPdf,
            ByteRange = pkg.ByteRange,
            Sha256DigestHex = pkg.Sha256DigestHex,
            FieldName = pkg.FieldName,
            SubFilter = pkg.SubFilter,
            UsedIncrementalSave = pkg.UsedIncrementalSave,
            CmsSignatureLength = derToken.Length,
            CmsSignatureBytes = derToken
        };
    }

    /// <summary>
    /// Appends a locally signed <c>/Type /DocTimeStamp</c>, <c>/SubFilter /ETSI.RFC3161</c> incremental update
    /// using <paramref name="tsaCertificate"/> (PAdES-B-LTA).
    /// </summary>
    public static PdfSignResult SignDocumentTimestamp(
        PdfDocument doc,
        X509Certificate2 tsaCertificate,
        DateTimeOffset? genTime = null,
        string policyOid = "1.2.3.4.1",
        PdfSignaturePrepareOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(tsaCertificate);
        return SignDocumentTimestamp(
            doc,
            signedBytes => PdfTimestampAuthority.CreateLocalTimestampToken(signedBytes, tsaCertificate, genTime, policyOid),
            options);
    }

    public static PdfSignResult SignDocumentTimestampBytes(
        ReadOnlyMemory<byte> pdfBytes,
        Func<byte[], byte[]> timestampTokenProvider,
        PdfSignaturePrepareOptions? options = null)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        return SignDocumentTimestamp(doc, timestampTokenProvider, options);
    }

    public static PdfSignResult SignDocumentTimestampBytes(
        ReadOnlyMemory<byte> pdfBytes,
        X509Certificate2 tsaCertificate,
        DateTimeOffset? genTime = null,
        string policyOid = "1.2.3.4.1",
        PdfSignaturePrepareOptions? options = null)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        return SignDocumentTimestamp(doc, tsaCertificate, genTime, policyOid, options);
    }

    /// <summary>
    /// Embeds a pre-built DER RFC 3161 timestamp token into a <c>/Type /DocTimeStamp</c>, <c>/SubFilter /ETSI.RFC3161</c> update.
    /// For live ByteRange hashing, prefer <see cref="SignDocumentTimestamp(PdfDocument, Func{byte[], byte[]}, PdfSignaturePrepareOptions?)"/>.
    /// </summary>
    public static PdfSignResult AddDocumentTimestamp(
        PdfDocument doc,
        byte[] derTimestampToken,
        PdfSignaturePrepareOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(derTimestampToken);
        if (derTimestampToken.Length == 0)
            throw new ArgumentException("DER timestamp token cannot be empty.", nameof(derTimestampToken));
        return SignDocumentTimestamp(doc, _ => derTimestampToken, options);
    }

    /// <summary>
    /// Convenience alias for <see cref="SignDocumentTimestamp(PdfDocument, X509Certificate2, DateTimeOffset?, string, PdfSignaturePrepareOptions?)"/>.
    /// </summary>
    public static PdfSignResult AddDocumentTimestamp(
        PdfDocument doc,
        X509Certificate2 tsaCertificate,
        DateTimeOffset? genTime = null,
        string policyOid = "1.2.3.4.1",
        PdfSignaturePrepareOptions? options = null) =>
        SignDocumentTimestamp(doc, tsaCertificate, genTime, policyOid, options);

    public static byte[] ComputeDetachedCmsSignature(
        byte[] contentBytes,
        X509Certificate2 certificate,
        DateTimeOffset? signingTime = null,
        bool includeCadesSigningCertV2 = false) =>
        ComputeDetachedCmsSignature(contentBytes, certificate, signingTime, includeCadesSigningCertV2, timestampTokenProvider: null);

    public static byte[] ComputeDetachedCmsSignature(
        byte[] contentBytes,
        X509Certificate2 certificate,
        DateTimeOffset? signingTime,
        bool includeCadesSigningCertV2,
        Func<byte[], byte[]>? timestampTokenProvider)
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

        if (timestampTokenProvider is not null && signedCms.SignerInfos.Count > 0)
        {
            SignerInfo signerInfo = signedCms.SignerInfos[0];
            byte[] signatureValue = signerInfo.GetSignature();
            byte[] derToken = timestampTokenProvider(signatureValue);
            if (derToken is { Length: > 0 })
            {
                signerInfo.AddUnsignedAttribute(new AsnEncodedData(
                    new Oid(PdfTimestampAuthority.SignatureTimestampTokenOid),
                    derToken));
            }
        }

        return signedCms.Encode();
    }

    private static Func<byte[], byte[]>? ResolveTimestampProvider(PdfSignaturePrepareOptions options, DateTimeOffset signingTime)
    {
        if (options.TimestampTokenProvider is not null)
            return options.TimestampTokenProvider;
        if (options.TsaCertificate is not null)
            return sigValue => PdfTimestampAuthority.CreateLocalTimestampToken(
                sigValue,
                options.TsaCertificate,
                signingTime,
                options.TimestampPolicyOid);
        if (options.TimestampToken is { Length: > 0 } prebuilt)
            return _ => prebuilt;
        return null;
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
