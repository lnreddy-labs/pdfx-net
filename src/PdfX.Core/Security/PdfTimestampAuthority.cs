using System.Formats.Asn1;
using System.Net.Http.Headers;
using System.Numerics;
using System.Security.Cryptography;
#if PDFX_HAS_PKCS
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
#endif

namespace PdfX.Core.Security;

public sealed class PdfTstInfo
{
    public int Version { get; init; }
    public string PolicyOid { get; init; } = "";
    public string HashAlgorithmOid { get; init; } = "";
    public string HashAlgorithmName { get; init; } = "";
    public byte[] HashedMessage { get; init; } = Array.Empty<byte>();
    public string SerialNumberHex { get; init; } = "";
    public DateTimeOffset GenTimeUtc { get; init; }
    public BigInteger? Nonce { get; init; }
}

public sealed class PdfTimestampResponseInfo
{
    public int PkiStatus { get; init; }
    public string? StatusMessage { get; init; }
    public byte[]? TimeStampTokenDer { get; init; }
    public bool IsGranted => PkiStatus is 0 or 1;
}

public sealed class PdfTimestampVerificationResult
{
    public bool IsValid { get; init; }
    public bool DigestMatches { get; init; }
    public bool SignatureValid { get; init; }
    public DateTimeOffset? GenTimeUtc { get; init; }
    public string? PolicyOid { get; init; }
    public string? SerialNumberHex { get; init; }
    public string? TsaSubject { get; init; }
    public string? HashAlgorithmName { get; init; }
    public string? ComputedDigestHex { get; init; }
    public string? EmbeddedDigestHex { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// RFC 3161 Time-Stamp Protocol (TSP) DER request/response encoder, TSTInfo parser,
/// local offline TSA token generator, verifier, and HTTP TSA client.
/// </summary>
public static class PdfTimestampAuthority
{
    public const string Sha256Oid = "2.16.840.1.101.3.4.2.1";
    public const string Sha384Oid = "2.16.840.1.101.3.4.2.2";
    public const string Sha512Oid = "2.16.840.1.101.3.4.2.3";
    public const string Sha1Oid = "1.3.14.3.2.26";

    /// <summary>RFC 3161 id-ct-TSTInfo OID.</summary>
    public const string TstInfoContentTypeOid = "1.2.840.113549.1.9.16.1.4";

    /// <summary>RFC 3161 / CAdES id-aa-signatureTimeStampToken OID (unsigned attribute).</summary>
    public const string SignatureTimestampTokenOid = "1.2.840.113549.1.9.16.2.14";

    /// <summary>RFC 5035 / RFC 5816 id-aa-signingCertificateV2 OID.</summary>
    public const string SigningCertificateV2Oid = "1.2.840.113549.1.9.16.2.47";

    /// <summary>
    /// Builds a DER-encoded RFC 3161 <c>TimeStampReq</c> with SHA-256 <c>MessageImprint</c> over <paramref name="dataToTimestamp"/>.
    /// </summary>
    public static byte[] BuildTimestampRequest(
        ReadOnlySpan<byte> dataToTimestamp,
        string? policyOid = null,
        BigInteger? nonce = null,
        bool certReq = true)
    {
        byte[] hash = SHA256.HashData(dataToTimestamp);
        return BuildTimestampRequestFromHash(hash, policyOid, nonce, certReq);
    }

    /// <summary>
    /// Builds a DER-encoded RFC 3161 <c>TimeStampReq</c> from a pre-computed SHA-256 digest.
    /// </summary>
    public static byte[] BuildTimestampRequestFromHash(
        ReadOnlySpan<byte> sha256Hash,
        string? policyOid = null,
        BigInteger? nonce = null,
        bool certReq = true)
    {
        if (sha256Hash.Length != 32)
            throw new ArgumentException("SHA-256 hash must be exactly 32 bytes.", nameof(sha256Hash));

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            // version INTEGER { v1(1) }
            writer.WriteInteger(1);

            // messageImprint MessageImprint
            using (writer.PushSequence())
            {
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier(Sha256Oid);
                    writer.WriteNull();
                }
                writer.WriteOctetString(sha256Hash);
            }

            // reqPolicy TSAPolicyId OPTIONAL
            if (!string.IsNullOrWhiteSpace(policyOid))
                writer.WriteObjectIdentifier(policyOid);

            // nonce INTEGER OPTIONAL
            if (nonce.HasValue)
                writer.WriteInteger(nonce.Value);

            // certReq BOOLEAN DEFAULT FALSE (omit in DER when false)
            if (certReq)
                writer.WriteBoolean(true);
        }

        return writer.Encode();
    }

    /// <summary>
    /// Encodes a DER RFC 3161 <c>TSTInfo</c> structure.
    /// </summary>
    public static byte[] EncodeTstInfo(
        ReadOnlySpan<byte> hashedMessage,
        BigInteger serialNumber,
        DateTimeOffset genTimeUtc,
        string policyOid = "1.2.3.4.1",
        string hashAlgorithmOid = Sha256Oid,
        BigInteger? nonce = null)
    {
        if (hashedMessage.IsEmpty)
            throw new ArgumentException("Hashed message cannot be empty.", nameof(hashedMessage));
        if (string.IsNullOrWhiteSpace(policyOid))
            throw new ArgumentException("Policy OID cannot be empty.", nameof(policyOid));

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            // version INTEGER { v1(1) }
            writer.WriteInteger(1);

            // policy TSAPolicyId
            writer.WriteObjectIdentifier(policyOid);

            // messageImprint MessageImprint
            using (writer.PushSequence())
            {
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier(hashAlgorithmOid);
                    writer.WriteNull();
                }
                writer.WriteOctetString(hashedMessage);
            }

            // serialNumber INTEGER
            writer.WriteInteger(serialNumber);

            // genTime GeneralizedTime
            writer.WriteGeneralizedTime(genTimeUtc.ToUniversalTime(), omitFractionalSeconds: true);

            // nonce INTEGER OPTIONAL
            if (nonce.HasValue)
                writer.WriteInteger(nonce.Value);
        }

        return writer.Encode();
    }

    /// <summary>
    /// Parses a DER-encoded RFC 3161 <c>TSTInfo</c> payload.
    /// </summary>
    public static PdfTstInfo ParseTstInfo(ReadOnlyMemory<byte> derTstInfo)
    {
        var reader = new AsnReader(derTstInfo, AsnEncodingRules.BER);
        var seq = reader.ReadSequence();

        int version = (int)seq.ReadInteger();
        string policyOid = seq.ReadObjectIdentifier();

        // MessageImprint ::= SEQUENCE { hashAlgorithm AlgorithmIdentifier, hashedMessage OCTET STRING }
        var imprintSeq = seq.ReadSequence();
        var algSeq = imprintSeq.ReadSequence();
        string hashAlgOid = algSeq.ReadObjectIdentifier();
        if (algSeq.HasData)
            _ = algSeq.ReadEncodedValue(); // Optional parameters (e.g. NULL)
        byte[] hashedMessage = imprintSeq.ReadOctetString();

        BigInteger serial = seq.ReadInteger();
        byte[] serialBytes = serial.ToByteArray(isUnsigned: serial.Sign >= 0, isBigEndian: true);
        string serialHex = Convert.ToHexString(serialBytes);

        DateTimeOffset genTime = seq.ReadGeneralizedTime().ToUniversalTime();

        BigInteger? nonce = null;
        if (seq.HasData && seq.PeekTag() == Asn1Tag.Sequence)
            _ = seq.ReadEncodedValue(); // accuracy OPTIONAL
        if (seq.HasData && seq.PeekTag() == Asn1Tag.Boolean)
            _ = seq.ReadBoolean(); // ordering DEFAULT FALSE
        if (seq.HasData && seq.PeekTag() == Asn1Tag.Integer)
            nonce = seq.ReadInteger(); // nonce OPTIONAL

        return new PdfTstInfo
        {
            Version = version,
            PolicyOid = policyOid,
            HashAlgorithmOid = hashAlgOid,
            HashAlgorithmName = GetHashAlgorithmName(hashAlgOid),
            HashedMessage = hashedMessage,
            SerialNumberHex = serialHex,
            GenTimeUtc = genTime,
            Nonce = nonce
        };
    }

    /// <summary>
    /// Encodes an RFC 3161 <c>TimeStampResp</c> DER structure (useful for tests and local TSA responders).
    /// </summary>
    public static byte[] EncodeTimestampResponse(int pkiStatus, ReadOnlySpan<byte> timeStampTokenDer, string? statusMessage = null)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            // PKIStatusInfo
            using (writer.PushSequence())
            {
                writer.WriteInteger(pkiStatus);
                if (!string.IsNullOrEmpty(statusMessage))
                {
                    using (writer.PushSequence())
                        writer.WriteCharacterString(UniversalTagNumber.UTF8String, statusMessage);
                }
            }

            if (!timeStampTokenDer.IsEmpty)
                writer.WriteEncodedValue(timeStampTokenDer);
        }

        return writer.Encode();
    }

    /// <summary>
    /// Parses an RFC 3161 <c>TimeStampResp</c> DER payload and extracts its PKI status and <c>TimeStampToken</c>.
    /// </summary>
    public static PdfTimestampResponseInfo ParseTimestampResponse(ReadOnlyMemory<byte> derResponse)
    {
        var reader = new AsnReader(derResponse, AsnEncodingRules.BER);
        var outer = reader.ReadSequence();

        var statusSeq = outer.ReadSequence();
        int pkiStatus = (int)statusSeq.ReadInteger();
        string? statusMsg = null;

        if (statusSeq.HasData && statusSeq.PeekTag() == Asn1Tag.Sequence)
        {
            var freeText = statusSeq.ReadSequence();
            var parts = new List<string>();
            while (freeText.HasData)
            {
                var tag = freeText.PeekTag();
                if (tag == new Asn1Tag(UniversalTagNumber.UTF8String))
                    parts.Add(freeText.ReadCharacterString(UniversalTagNumber.UTF8String));
                else
                    _ = freeText.ReadEncodedValue();
            }
            if (parts.Count > 0)
                statusMsg = string.Join("; ", parts);
        }

        byte[]? tokenDer = outer.HasData ? outer.ReadEncodedValue().ToArray() : null;
        return new PdfTimestampResponseInfo
        {
            PkiStatus = pkiStatus,
            StatusMessage = statusMsg,
            TimeStampTokenDer = tokenDer
        };
    }

    internal static string GetHashAlgorithmName(string? oid) => oid switch
    {
        Sha256Oid => "SHA256",
        Sha384Oid => "SHA384",
        Sha512Oid => "SHA512",
        Sha1Oid => "SHA1",
        _ => oid ?? "Unknown"
    };

    internal static (string Name, byte[]? Digest) ComputeDigestForOid(ReadOnlySpan<byte> data, string? oid) => oid switch
    {
        Sha256Oid => ("SHA256", SHA256.HashData(data)),
        Sha384Oid => ("SHA384", SHA384.HashData(data)),
        Sha512Oid => ("SHA512", SHA512.HashData(data)),
        Sha1Oid => ("SHA1", SHA1.HashData(data)),
        _ => (oid ?? "Unknown", null)
    };

#if PDFX_HAS_PKCS
    /// <summary>
    /// Creates a locally signed RFC 3161 <c>TimeStampToken</c> (<c>ContentInfo</c> wrapping <c>id-ct-TSTInfo</c>)
    /// using <see cref="SignedCms"/> and <paramref name="tsaCert"/>. Enables offline/private TSA and zero-network testing.
    /// </summary>
    public static byte[] CreateLocalTimestampToken(
        byte[] dataToTimestamp,
        X509Certificate2 tsaCert,
        DateTimeOffset? genTime = null,
        string policyOid = "1.2.3.4.1",
        BigInteger? nonce = null)
    {
        ArgumentNullException.ThrowIfNull(dataToTimestamp);
        ArgumentNullException.ThrowIfNull(tsaCert);
        if (!tsaCert.HasPrivateKey)
            throw new ArgumentException("TSA certificate must contain a private key.", nameof(tsaCert));

        DateTimeOffset utcTime = (genTime ?? DateTimeOffset.UtcNow).ToUniversalTime();
        byte[] hash = SHA256.HashData(dataToTimestamp);

        byte[] serialBytes = new byte[16];
        RandomNumberGenerator.Fill(serialBytes);
        serialBytes[0] &= 0x7F;
        if (serialBytes[0] == 0) serialBytes[0] = 0x01;
        var serial = new BigInteger(serialBytes, isUnsigned: true, isBigEndian: true);

        byte[] tstInfoDer = EncodeTstInfo(hash, serial, utcTime, policyOid, Sha256Oid, nonce);

        var contentInfo = new ContentInfo(new Oid(TstInfoContentTypeOid), tstInfoDer);
        var signedCms = new SignedCms(contentInfo, detached: false);

        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, tsaCert)
        {
            DigestAlgorithm = new Oid(Sha256Oid),
            IncludeOption = X509IncludeOption.WholeChain
        };
        signer.SignedAttributes.Add(new Pkcs9SigningTime(utcTime.UtcDateTime));

        byte[] certHash = SHA256.HashData(tsaCert.RawData);
        byte[] signingCertV2Der = EncodeSigningCertificateV2(certHash);
        signer.SignedAttributes.Add(new CryptographicAttributeObject(
            new Oid(SigningCertificateV2Oid),
            new AsnEncodedDataCollection(new AsnEncodedData(SigningCertificateV2Oid, signingCertV2Der))));

        signedCms.ComputeSignature(signer, silent: true);
        return signedCms.Encode();
    }

    /// <summary>
    /// Verifies a DER-encoded RFC 3161 <c>TimeStampToken</c> against <paramref name="expectedData"/>:
    /// validates the CMS <c>SignedData</c> signature, checks <c>id-ct-TSTInfo</c>, and verifies the <c>MessageImprint</c> digest.
    /// </summary>
    public static PdfTimestampVerificationResult VerifyTimestampToken(byte[] derToken, byte[] expectedData)
    {
        ArgumentNullException.ThrowIfNull(derToken);
        ArgumentNullException.ThrowIfNull(expectedData);

        if (derToken.Length == 0)
            return new PdfTimestampVerificationResult { IsValid = false, Error = "Timestamp token is empty." };

        SignedCms cms;
        try
        {
            cms = new SignedCms();
            cms.Decode(derToken);
        }
        catch (Exception ex)
        {
            return new PdfTimestampVerificationResult
            {
                IsValid = false,
                Error = $"Failed to decode RFC 3161 TimeStampToken CMS: {ex.Message}"
            };
        }

        if (!string.Equals(cms.ContentInfo.ContentType?.Value, TstInfoContentTypeOid, StringComparison.Ordinal))
        {
            return new PdfTimestampVerificationResult
            {
                IsValid = false,
                Error = $"Unexpected TimeStampToken content type OID '{cms.ContentInfo.ContentType?.Value}' (expected '{TstInfoContentTypeOid}')."
            };
        }

        PdfTstInfo tstInfo;
        try
        {
            tstInfo = ParseTstInfo(cms.ContentInfo.Content);
        }
        catch (Exception ex)
        {
            return new PdfTimestampVerificationResult
            {
                IsValid = false,
                Error = $"Failed to parse TSTInfo: {ex.Message}"
            };
        }

        (string algName, byte[]? computedDigest) = ComputeDigestForOid(expectedData, tstInfo.HashAlgorithmOid);
        string embeddedHex = Convert.ToHexString(tstInfo.HashedMessage).ToLowerInvariant();
        string? computedHex = computedDigest is null ? null : Convert.ToHexString(computedDigest).ToLowerInvariant();

        bool digestMatches = computedDigest is not null
                             && computedDigest.Length == tstInfo.HashedMessage.Length
                             && CryptographicOperations.FixedTimeEquals(computedDigest, tstInfo.HashedMessage);

        bool signatureValid = false;
        string? tsaSubject = null;
        string? error = null;

        if (cms.SignerInfos.Count == 0)
        {
            error = "TimeStampToken CMS contains no SignerInfo.";
        }
        else
        {
            SignerInfo signerInfo = cms.SignerInfos[0];
            tsaSubject = signerInfo.Certificate?.Subject;
            try
            {
                signerInfo.CheckSignature(verifySignatureOnly: true);
                signatureValid = true;
            }
            catch (CryptographicException ex)
            {
                signatureValid = false;
                error = $"Timestamp CMS signature verification failed: {ex.Message}";
            }
        }

        if (computedDigest is null)
            error = $"Unsupported TSTInfo digest algorithm OID '{tstInfo.HashAlgorithmOid}'.";
        else if (!digestMatches && error is null)
            error = "TSTInfo messageImprint digest does not match expected data.";

        return new PdfTimestampVerificationResult
        {
            IsValid = digestMatches && signatureValid,
            DigestMatches = digestMatches,
            SignatureValid = signatureValid,
            GenTimeUtc = tstInfo.GenTimeUtc,
            PolicyOid = tstInfo.PolicyOid,
            SerialNumberHex = tstInfo.SerialNumberHex,
            TsaSubject = tsaSubject,
            HashAlgorithmName = algName,
            ComputedDigestHex = computedHex,
            EmbeddedDigestHex = embeddedHex,
            Error = error
        };
    }

    /// <summary>
    /// Sends an RFC 3161 <c>application/timestamp-query</c> HTTP POST request to <paramref name="tsaUrl"/>
    /// and extracts the DER-encoded <c>TimeStampToken</c> from the <c>TimeStampResp</c>.
    /// </summary>
    public static async Task<byte[]> RequestTimestampAsync(
        Uri tsaUrl,
        byte[] dataToTimestamp,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tsaUrl);
        ArgumentNullException.ThrowIfNull(dataToTimestamp);

        byte[] nonceBytes = new byte[8];
        RandomNumberGenerator.Fill(nonceBytes);
        nonceBytes[0] &= 0x7F;
        var nonce = new BigInteger(nonceBytes, isUnsigned: true, isBigEndian: true);

        byte[] reqDer = BuildTimestampRequest(dataToTimestamp, policyOid: null, nonce: nonce, certReq: true);

        bool disposeClient = httpClient is null;
        HttpClient client = httpClient ?? new HttpClient();
        try
        {
            using var content = new ByteArrayContent(reqDer);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/timestamp-query");

            using var response = await client.PostAsync(tsaUrl, content, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            byte[] respDer = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var parsed = ParseTimestampResponse(respDer);
            if (!parsed.IsGranted)
                throw new InvalidOperationException($"TSA rejected timestamp request (PKIStatus={parsed.PkiStatus}{(parsed.StatusMessage is null ? "" : $": {parsed.StatusMessage}")}).");

            if (parsed.TimeStampTokenDer is null || parsed.TimeStampTokenDer.Length == 0)
                throw new InvalidOperationException("TSA response did not contain a TimeStampToken.");

            var cms = new SignedCms();
            cms.Decode(parsed.TimeStampTokenDer);
            if (string.Equals(cms.ContentInfo.ContentType?.Value, TstInfoContentTypeOid, StringComparison.Ordinal))
            {
                var tstInfo = ParseTstInfo(cms.ContentInfo.Content);
                if (tstInfo.Nonce.HasValue && tstInfo.Nonce.Value != nonce)
                    throw new CryptographicException("TSA response nonce does not match the request nonce.");
            }

            return parsed.TimeStampTokenDer;
        }
        finally
        {
            if (disposeClient)
                client.Dispose();
        }
    }

    private static byte[] EncodeSigningCertificateV2(byte[] certSha256Hash)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        using (writer.PushSequence())
        using (writer.PushSequence())
        {
            writer.WriteOctetString(certSha256Hash);
        }
        return writer.Encode();
    }
#endif
}
