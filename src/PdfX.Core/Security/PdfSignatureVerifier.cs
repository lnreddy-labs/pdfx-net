using System.Security.Cryptography;
using PdfX.Core.Document;
using PdfX.Core.Syntax;
#if PDFX_HAS_PKCS
using System.Formats.Asn1;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
#endif

namespace PdfX.Core.Security;

public sealed class SignerCertificateInfo
{
    public string Subject { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string Thumbprint { get; set; } = "";
    public DateTimeOffset NotBefore { get; set; }
    public DateTimeOffset NotAfter { get; set; }
    public bool IsCurrentlyValid { get; set; }
    public bool IsSelfSigned { get; set; }
    public bool ChainTrusted { get; set; }
    public List<string> ChainStatus { get; set; } = [];
}

public sealed class PdfSignatureVerificationEntry
{
    public string FieldName { get; set; } = "";
    public string? SignerName { get; set; }
    public string? Reason { get; set; }
    public string? Location { get; set; }
    public string? Filter { get; set; }
    public string? SubFilter { get; set; }
    public string? DeclaredSigningDate { get; set; }
    public DateTimeOffset? CmsSigningTime { get; set; }
    public long[] ByteRange { get; set; } = [];
    public bool IsSigned { get; set; }
    public bool IsByteRangeValid { get; set; }
    public bool CoversWholeDocument { get; set; }
    public bool ModifiedAfterSigning { get; set; }
    public string? DigestAlgorithm { get; set; }
    public string? ComputedDigestHex { get; set; }
    public string? EmbeddedDigestHex { get; set; }
    public bool IsDigestValid { get; set; }
    public bool IsCryptographicallyValid { get; set; }
    public bool IsValid { get; set; }
    public string Status { get; set; } = "";
    public List<string> Diagnostics { get; set; } = [];
    public SignerCertificateInfo? SignerCertificate { get; set; }
    public bool IsDocumentTimestamp { get; set; }
    public bool HasTimestamp { get; set; }
    public bool TimestampValid { get; set; }
    public DateTimeOffset? TimestampUtc { get; set; }
    public bool HasDss { get; set; }
    public bool HasVriForSignature { get; set; }
    public string PadesLevel { get; set; } = "None";
}

public sealed class PdfSignatureVerificationReport
{
    public int TotalSignatures { get; set; }
    public int ValidSignatures { get; set; }
    public bool AllValid { get; set; }
    public bool CmsVerificationSupported { get; set; }
    public PdfDssInfo? Dss { get; set; }
    public List<PdfSignatureVerificationEntry> Signatures { get; set; } = [];
}

/// <summary>
/// Verifies PDF digital signatures: enumerates all signature fields, validates /ByteRange sanity and
/// incremental modification status, recomputes digests against CMS messageDigest, verifies CMS cryptographic
/// signatures, and inspects signer certificate details and offline chain status.
/// </summary>
public static class PdfSignatureVerifier
{
#if PDFX_HAS_PKCS
    private const string MessageDigestOid = "1.2.840.113549.1.9.4";
    private const string SigningTimeOid = "1.2.840.113549.1.9.5";
#endif

    public static PdfSignatureVerificationReport Verify(byte[] pdfBytes)
    {
        ArgumentNullException.ThrowIfNull(pdfBytes);
        return Verify(pdfBytes.AsSpan());
    }

    public static PdfSignatureVerificationReport Verify(ReadOnlySpan<byte> pdfBytes)
    {
        byte[] buffer = pdfBytes.ToArray();
        using var doc = PdfDocument.Open(buffer);

        PdfDssInfo dssInfo = PdfLtvStore.InspectDss(doc);
        var candidates = EnumerateSignatureCandidates(doc);
        var entries = new List<PdfSignatureVerificationEntry>(candidates.Count);
        var hasCadesAttr = new List<bool>(candidates.Count);

        foreach (var candidate in candidates)
        {
            var (entry, isCades) = VerifyCandidate(buffer, doc, candidate, dssInfo);
            entries.Add(entry);
            hasCadesAttr.Add(isCades);
        }

        ClassifyPadesLevels(entries, hasCadesAttr, dssInfo);

        int validCount = entries.Count(e => e.IsValid);
        return new PdfSignatureVerificationReport
        {
            TotalSignatures = entries.Count,
            ValidSignatures = validCount,
            AllValid = entries.Count > 0 && validCount == entries.Count,
#if PDFX_HAS_PKCS
            CmsVerificationSupported = true,
#else
            CmsVerificationSupported = false,
#endif
            Dss = dssInfo,
            Signatures = entries
        };
    }

    private sealed record SignatureCandidate(string FieldName, PdfDictionary? SigDict, int SigDictObjNum);

    private static List<SignatureCandidate> EnumerateSignatureCandidates(PdfDocument doc)
    {
        var results = new List<SignatureCandidate>();
        var seenSigObjNums = new HashSet<int>();
        var seenSigDicts = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);

        var acro = doc.Resolve(doc.Catalog?["AcroForm"]) as PdfDictionary;
        if (acro is not null && doc.Resolve(acro["Fields"]) is PdfArray fields)
        {
            foreach (var item in fields.Items)
                CollectSignatureFields(doc, item, "", null, results, seenSigObjNums, seenSigDicts);
        }

        // Also catch any standalone /Type /Sig dictionaries not linked via /AcroForm /Fields
        foreach (var kv in doc.Objects.OrderBy(k => k.Key))
        {
            if (kv.Value is not PdfDictionary dict) continue;
            if (!PdfExternalSignature.IsSignatureDictionary(dict)) continue;
            if (seenSigObjNums.Contains(kv.Key) || seenSigDicts.Contains(dict)) continue;

            seenSigObjNums.Add(kv.Key);
            seenSigDicts.Add(dict);
            results.Add(new SignatureCandidate($"SignatureObj{kv.Key}", dict, kv.Key));
        }

        return results;
    }

    private static void CollectSignatureFields(
        PdfDocument doc,
        PdfObject fieldObj,
        string prefix,
        string? inheritedFt,
        List<SignatureCandidate> acc,
        HashSet<int> seenSigObjNums,
        HashSet<PdfDictionary> seenSigDicts)
    {
        if (doc.Resolve(fieldObj) is not PdfDictionary dict) return;

        string part = dict.GetString("T") ?? "";
        string fullName = string.IsNullOrEmpty(prefix) ? part : string.IsNullOrEmpty(part) ? prefix : $"{prefix}.{part}";
        string? ft = dict.GetName("FT") ?? inheritedFt;

        if (doc.Resolve(dict["Kids"]) is PdfArray kids && kids.Count > 0 && dict["V"] is null)
        {
            foreach (var kid in kids.Items)
                CollectSignatureFields(doc, kid, fullName, ft, acc, seenSigObjNums, seenSigDicts);
            return;
        }

        if (!string.Equals(ft, "Sig", StringComparison.Ordinal))
            return;

        var vObj = dict["V"];
        int vObjNum = vObj is PdfIndirectRef ir ? ir.ObjectNumber : 0;
        var sigDict = doc.Resolve(vObj) as PdfDictionary;
        if (sigDict is not null)
        {
            if (vObjNum > 0) seenSigObjNums.Add(vObjNum);
            seenSigDicts.Add(sigDict);
        }

        acc.Add(new SignatureCandidate(
            string.IsNullOrEmpty(fullName) ? $"Signature{acc.Count + 1}" : fullName,
            sigDict,
            vObjNum));
    }

    private static (PdfSignatureVerificationEntry Entry, bool IsCades) VerifyCandidate(
        byte[] pdfBytes,
        PdfDocument doc,
        SignatureCandidate candidate,
        PdfDssInfo dssInfo)
    {
        var entry = new PdfSignatureVerificationEntry
        {
            FieldName = candidate.FieldName,
            HasDss = dssInfo.HasDss
        };

        var sigDict = candidate.SigDict;
        if (sigDict is null)
        {
            entry.IsSigned = false;
            entry.Status = "Unsigned";
            entry.Diagnostics.Add("Signature field has no /V signature dictionary.");
            return (entry, false);
        }

        entry.IsSigned = true;
        entry.Filter = sigDict.GetName("Filter");
        entry.SubFilter = sigDict.GetName("SubFilter");
        entry.SignerName = sigDict.GetString("Name");
        entry.Reason = sigDict.GetString("Reason");
        entry.Location = sigDict.GetString("Location");
        entry.DeclaredSigningDate = sigDict.GetString("M");

        bool isDocTimestamp = string.Equals(sigDict.GetName("Type"), "DocTimeStamp", StringComparison.Ordinal)
                              || string.Equals(entry.SubFilter, "ETSI.RFC3161", StringComparison.OrdinalIgnoreCase);
        entry.IsDocumentTimestamp = isDocTimestamp;

        // 1. Validate /ByteRange
        if (!PdfExternalSignature.TryReadByteRange(doc.Resolve(sigDict["ByteRange"]) as PdfArray, out long[] br))
        {
            entry.IsByteRangeValid = false;
            entry.Status = "Invalid: missing or malformed /ByteRange";
            entry.Diagnostics.Add("Signature dictionary does not contain a valid 4-integer /ByteRange array.");
            return (entry, false);
        }

        entry.ByteRange = br;
        long b0 = br[0], b1 = br[1], b2 = br[2], b3 = br[3];

        if (b0 != 0)
            entry.Diagnostics.Add($"ByteRange must start at 0, got {b0}.");
        if (b1 <= 0)
            entry.Diagnostics.Add($"ByteRange first length must be positive, got {b1}.");
        if (b2 <= b1)
            entry.Diagnostics.Add($"ByteRange second offset ({b2}) must be greater than first end ({b1}).");
        if (b3 < 0)
            entry.Diagnostics.Add($"ByteRange second length must be non-negative, got {b3}.");
        if (b2 + b3 > pdfBytes.Length)
            entry.Diagnostics.Add($"ByteRange end ({b2 + b3}) exceeds PDF length ({pdfBytes.Length}).");

        var contentsStr = doc.Resolve(sigDict["Contents"]) as PdfString;
        if (contentsStr is null || contentsStr.Bytes.Length == 0)
            entry.Diagnostics.Add("Signature dictionary has missing or empty /Contents.");

        // Verify /Contents hole delimiters and exact byte correspondence
        bool holeMatches = false;
        if (entry.Diagnostics.Count == 0 && contentsStr is not null)
        {
            int holeStart = (int)b1;
            int holeEnd = (int)b2;
            byte openDelim = pdfBytes[holeStart];
            byte closeDelim = pdfBytes[holeEnd - 1];

            if (openDelim == (byte)'<' && closeDelim == (byte)'>')
            {
                byte[] decodedHole = PdfLexer.DecodeHexString(pdfBytes.AsSpan(holeStart + 1, holeEnd - holeStart - 2));
                if (decodedHole.AsSpan().SequenceEqual(contentsStr.Bytes))
                    holeMatches = true;
                else
                    entry.Diagnostics.Add("ByteRange gap bytes do not match /Contents hex value.");
            }
            else if (openDelim == (byte)'(' && closeDelim == (byte)')')
            {
                holeMatches = true;
            }
            else
            {
                entry.Diagnostics.Add("ByteRange gap does not delimit a PDF hex (<...>) or literal ((...)) /Contents string.");
            }
        }

        entry.IsByteRangeValid = entry.Diagnostics.Count == 0 && holeMatches;
        if (!entry.IsByteRangeValid)
        {
            entry.Status = "Invalid: ByteRange sanity check failed";
            return (entry, false);
        }

        // 2. Check for trailing incremental updates ("modified after signing")
        long signedEnd = b2 + b3;
        bool hasTrailingNonWhitespace = false;
        for (int i = (int)signedEnd; i < pdfBytes.Length; i++)
        {
            byte b = pdfBytes[i];
            if (b != (byte)' ' && b != (byte)'\r' && b != (byte)'\n' && b != (byte)'\t')
            {
                hasTrailingNonWhitespace = true;
                break;
            }
        }

        entry.CoversWholeDocument = !hasTrailingNonWhitespace;
        entry.ModifiedAfterSigning = hasTrailingNonWhitespace;
        if (hasTrailingNonWhitespace)
            entry.Diagnostics.Add($"Document was modified after signing ({pdfBytes.Length - signedEnd} bytes appended after ByteRange).");

        // 3. Extract signed bytes and DER CMS payload
        byte[] signedBytes = PdfExternalSignature.ExtractSignedBytes(pdfBytes, br);
        byte[] derCms = TrimDerPadding(contentsStr!.Bytes);

        if (dssInfo.HasDss && derCms.Length > 0 && !IsAllZero(derCms))
        {
            string vriKey = PdfLtvStore.ComputeVriKey(derCms);
            entry.HasVriForSignature = dssInfo.VriKeys.Contains(vriKey, StringComparer.OrdinalIgnoreCase);
        }

        bool isCades = string.Equals(entry.SubFilter, "ETSI.CAdES.detached", StringComparison.OrdinalIgnoreCase);

#if PDFX_HAS_PKCS
        if (isDocTimestamp)
        {
            VerifyDocumentTimestamp(entry, signedBytes, derCms);
        }
        else
        {
            if (VerifyCmsSignature(entry, signedBytes, derCms))
                isCades = true;
        }
#else
        byte[] sha256 = SHA256.HashData(signedBytes);
        entry.DigestAlgorithm = "SHA256";
        entry.ComputedDigestHex = Convert.ToHexString(sha256).ToLowerInvariant();
        entry.IsDigestValid = false;
        entry.IsCryptographicallyValid = false;
        entry.IsValid = false;
        entry.HasTimestamp = isDocTimestamp;
        entry.Status = entry.ModifiedAfterSigning
            ? "ByteRange valid (modified after signing; CMS verification unavailable on netwasm)"
            : "ByteRange valid (CMS verification unavailable on netwasm)";
        entry.Diagnostics.Add("CMS cryptographic verification requires net10.0 runtime (System.Security.Cryptography.Pkcs).");
#endif

        return (entry, isCades);
    }

    private static void ClassifyPadesLevels(
        List<PdfSignatureVerificationEntry> entries,
        List<bool> hasCadesAttr,
        PdfDssInfo dssInfo)
    {
        bool dssHasData = dssInfo.HasDss && (dssInfo.CertCount > 0 || dssInfo.OcspCount > 0 || dssInfo.CrlCount > 0 || dssInfo.VriKeys.Count > 0);

        var validDocTsEnds = new List<long>();
        foreach (var e in entries)
        {
            if (e.IsDocumentTimestamp && e.IsValid && e.TimestampValid && e.ByteRange.Length == 4)
                validDocTsEnds.Add(e.ByteRange[2] + e.ByteRange[3]);
        }

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!entry.IsValid)
            {
                entry.PadesLevel = "None";
                continue;
            }

            if (entry.IsDocumentTimestamp)
            {
                entry.PadesLevel = dssHasData ? "PAdES-B-LTA" : "PAdES-B-T";
                continue;
            }

            long myEnd = entry.ByteRange.Length == 4 ? entry.ByteRange[2] + entry.ByteRange[3] : -1;
            bool coveredByValidDocTs = myEnd > 0 && validDocTsEnds.Any(tsEnd => tsEnd > myEnd);
            bool hasValidEmbeddedTs = entry.HasTimestamp && entry.TimestampValid;
            bool hasLtvStore = dssHasData || entry.HasVriForSignature;

            if (hasLtvStore && coveredByValidDocTs)
                entry.PadesLevel = "PAdES-B-LTA";
            else if (hasLtvStore && hasValidEmbeddedTs)
                entry.PadesLevel = "PAdES-B-LT";
            else if (hasValidEmbeddedTs || coveredByValidDocTs)
                entry.PadesLevel = "PAdES-B-T";
            else if (hasCadesAttr[i])
                entry.PadesLevel = "PAdES-B-B";
            else
                entry.PadesLevel = "CMS";
        }
    }

#if PDFX_HAS_PKCS
    private static void VerifyDocumentTimestamp(PdfSignatureVerificationEntry entry, byte[] signedBytes, byte[] derToken)
    {
        entry.HasTimestamp = true;
        if (derToken.Length == 0 || IsAllZero(derToken))
        {
            entry.Status = "Invalid: /Contents contains an empty timestamp placeholder";
            entry.Diagnostics.Add("Document timestamp /Contents is zero-filled and has not been embedded.");
            return;
        }

        var tsRes = PdfTimestampAuthority.VerifyTimestampToken(derToken, signedBytes);
        entry.TimestampValid = tsRes.IsValid;
        entry.TimestampUtc = tsRes.GenTimeUtc;
        entry.CmsSigningTime = tsRes.GenTimeUtc;
        entry.DigestAlgorithm = tsRes.HashAlgorithmName;
        entry.ComputedDigestHex = tsRes.ComputedDigestHex;
        entry.EmbeddedDigestHex = tsRes.EmbeddedDigestHex;
        entry.IsDigestValid = tsRes.DigestMatches;
        entry.IsCryptographicallyValid = tsRes.SignatureValid;

        // Extract TSA signer certificate details offline
        try
        {
            var cms = new SignedCms();
            cms.Decode(derToken);
            if (cms.SignerInfos.Count > 0 && cms.SignerInfos[0].Certificate is X509Certificate2 tsaCert)
                entry.SignerCertificate = InspectCertificateOffline(tsaCert, cms.Certificates);
        }
        catch
        {
            // Error already captured in tsRes.Error
        }

        if (!tsRes.IsValid && !string.IsNullOrEmpty(tsRes.Error))
            entry.Diagnostics.Add(tsRes.Error);

        entry.IsValid = entry.IsByteRangeValid && entry.IsDigestValid && entry.IsCryptographicallyValid;

        if (entry.IsValid)
        {
            entry.Status = entry.ModifiedAfterSigning
                ? "Valid (modified after signing)"
                : "Valid";
        }
        else if (!entry.IsDigestValid)
        {
            entry.Status = "Invalid: digest mismatch";
        }
        else if (!entry.IsCryptographicallyValid)
        {
            entry.Status = "Invalid: timestamp signature verification failed";
        }
        else
        {
            entry.Status = "Invalid";
        }
    }

    private static bool VerifyCmsSignature(PdfSignatureVerificationEntry entry, byte[] signedBytes, byte[] derCms)
    {
        if (derCms.Length == 0 || IsAllZero(derCms))
        {
            entry.Status = "Invalid: /Contents contains an empty signature placeholder";
            entry.Diagnostics.Add("Signature /Contents is zero-filled and has not been embedded.");
            return false;
        }

        SignedCms signedCms;
        try
        {
            var contentInfo = new ContentInfo(signedBytes);
            signedCms = new SignedCms(contentInfo, detached: true);
            signedCms.Decode(derCms);
        }
        catch (Exception ex)
        {
            entry.Status = "Invalid: malformed CMS/PKCS#7 payload";
            entry.Diagnostics.Add($"Failed to decode CMS SignedData: {ex.Message}");
            return false;
        }

        if (signedCms.SignerInfos.Count == 0)
        {
            entry.Status = "Invalid: CMS contains no SignerInfo";
            entry.Diagnostics.Add("CMS SignedData contains zero SignerInfo entries.");
            return false;
        }

        SignerInfo signerInfo = signedCms.SignerInfos[0];
        string? digestOid = signerInfo.DigestAlgorithm?.Value;
        (string algName, byte[]? computedDigest) = ComputeDigestForOid(signedBytes, digestOid);
        entry.DigestAlgorithm = algName;

        if (computedDigest is null)
        {
            entry.Status = $"Invalid: unsupported digest algorithm '{digestOid}'";
            entry.Diagnostics.Add($"Unsupported CMS digest OID '{digestOid}'.");
            return false;
        }

        entry.ComputedDigestHex = Convert.ToHexString(computedDigest).ToLowerInvariant();

        // Extract CMS signed attributes: messageDigest, signingTime, signingCertificateV2
        byte[]? embeddedDigest = null;
        bool hasSigningCertV2 = false;
        foreach (CryptographicAttributeObject attr in signerInfo.SignedAttributes)
        {
            if (attr.Oid?.Value == MessageDigestOid && attr.Values.Count > 0)
            {
                try
                {
                    var reader = new AsnReader(attr.Values[0].RawData, AsnEncodingRules.BER);
                    embeddedDigest = reader.ReadOctetString();
                }
                catch (Exception ex)
                {
                    entry.Diagnostics.Add($"Failed to parse CMS messageDigest attribute: {ex.Message}");
                }
            }
            else if (attr.Oid?.Value == SigningTimeOid && attr.Values.Count > 0)
            {
                try
                {
                    var st = new Pkcs9SigningTime(attr.Values[0].RawData);
                    entry.CmsSigningTime = new DateTimeOffset(st.SigningTime.ToUniversalTime(), TimeSpan.Zero);
                }
                catch
                {
                    // Non-fatal: signing time attribute is optional
                }
            }
            else if (attr.Oid?.Value == PdfTimestampAuthority.SigningCertificateV2Oid)
            {
                hasSigningCertV2 = true;
            }
        }

        if (embeddedDigest is not null)
        {
            entry.EmbeddedDigestHex = Convert.ToHexString(embeddedDigest).ToLowerInvariant();
            entry.IsDigestValid = computedDigest.Length == embeddedDigest.Length
                                  && CryptographicOperations.FixedTimeEquals(computedDigest, embeddedDigest);
            if (!entry.IsDigestValid)
                entry.Diagnostics.Add("Recomputed ByteRange digest does not match CMS messageDigest attribute (document tampered).");
        }
        else
        {
            entry.Diagnostics.Add("CMS SignerInfo does not contain a signed messageDigest attribute.");
        }

        // Verify CMS cryptographic signature (without online trust store checks)
        try
        {
            signerInfo.CheckSignature(verifySignatureOnly: true);
            entry.IsCryptographicallyValid = true;
            if (embeddedDigest is null)
                entry.IsDigestValid = true; // Direct signature without signedAttributes verified over content
        }
        catch (CryptographicException ex)
        {
            entry.IsCryptographicallyValid = false;
            entry.Diagnostics.Add($"CMS signature verification failed: {ex.Message}");
        }

        // Detect and verify embedded RFC 3161 signature timestamp token (id-aa-signatureTimeStampToken)
        foreach (CryptographicAttributeObject attr in signerInfo.UnsignedAttributes)
        {
            if (attr.Oid?.Value == PdfTimestampAuthority.SignatureTimestampTokenOid && attr.Values.Count > 0)
            {
                entry.HasTimestamp = true;
                byte[] sigValue = signerInfo.GetSignature();
                var tsRes = PdfTimestampAuthority.VerifyTimestampToken(attr.Values[0].RawData, sigValue);
                entry.TimestampValid = tsRes.IsValid;
                entry.TimestampUtc = tsRes.GenTimeUtc;
                if (!tsRes.IsValid)
                    entry.Diagnostics.Add($"Embedded signature timestamp invalid: {tsRes.Error}");
                break;
            }
        }

        // Extract signer certificate & offline chain status (strictly no network)
        if (signerInfo.Certificate is X509Certificate2 cert)
        {
            entry.SignerCertificate = InspectCertificateOffline(cert, signedCms.Certificates);
        }
        else
        {
            entry.Diagnostics.Add("Signer certificate not embedded in CMS payload.");
        }

        entry.IsValid = entry.IsByteRangeValid && entry.IsDigestValid && entry.IsCryptographicallyValid;

        if (entry.IsValid)
        {
            entry.Status = entry.ModifiedAfterSigning
                ? "Valid (modified after signing)"
                : "Valid";
        }
        else if (!entry.IsDigestValid)
        {
            entry.Status = "Invalid: digest mismatch";
        }
        else if (!entry.IsCryptographicallyValid)
        {
            entry.Status = "Invalid: CMS signature verification failed";
        }
        else
        {
            entry.Status = "Invalid";
        }

        return hasSigningCertV2;
    }

    private static SignerCertificateInfo InspectCertificateOffline(X509Certificate2 cert, X509Certificate2Collection extraCerts)
    {
        var now = DateTimeOffset.UtcNow;
        var notBefore = new DateTimeOffset(cert.NotBefore.ToUniversalTime(), TimeSpan.Zero);
        var notAfter = new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        bool isSelfSigned = cert.SubjectName.RawData.AsSpan().SequenceEqual(cert.IssuerName.RawData);

        var chainStatuses = new List<string>();
        bool chainTrusted = false;

        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.Zero;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;

            foreach (var extra in extraCerts)
                chain.ChainPolicy.ExtraStore.Add(extra);

            chainTrusted = chain.Build(cert);
            foreach (var st in chain.ChainStatus)
            {
                if (st.Status != X509ChainStatusFlags.NoError)
                {
                    string info = st.StatusInformation?.Trim() ?? "";
                    chainStatuses.Add(string.IsNullOrEmpty(info) ? st.Status.ToString() : $"{st.Status}: {info}");
                }
            }
        }
        catch (Exception ex)
        {
            chainStatuses.Add($"ChainBuildError: {ex.Message}");
        }

        return new SignerCertificateInfo
        {
            Subject = cert.Subject,
            Issuer = cert.Issuer,
            SerialNumber = cert.SerialNumber,
            Thumbprint = cert.Thumbprint,
            NotBefore = notBefore,
            NotAfter = notAfter,
            IsCurrentlyValid = now >= notBefore && now <= notAfter,
            IsSelfSigned = isSelfSigned,
            ChainTrusted = chainTrusted,
            ChainStatus = chainStatuses
        };
    }

    private static (string Name, byte[]? Digest) ComputeDigestForOid(byte[] data, string? oid) => oid switch
    {
        "2.16.840.1.101.3.4.2.1" => ("SHA256", SHA256.HashData(data)),
        "2.16.840.1.101.3.4.2.2" => ("SHA384", SHA384.HashData(data)),
        "2.16.840.1.101.3.4.2.3" => ("SHA512", SHA512.HashData(data)),
        "1.3.14.3.2.26" => ("SHA1", SHA1.HashData(data)),
        _ => (oid ?? "Unknown", null)
    };
#endif

    private static byte[] TrimDerPadding(byte[] raw)
    {
        if (raw.Length >= 2 && raw[0] == 0x30)
        {
            byte lenByte = raw[1];
            if (lenByte < 0x80)
            {
                int total = 2 + lenByte;
                if (total <= raw.Length)
                    return raw[..total];
            }
            else if (lenByte != 0x80)
            {
                int numLenBytes = lenByte & 0x7F;
                if (numLenBytes >= 1 && numLenBytes <= 4 && 2 + numLenBytes <= raw.Length)
                {
                    long len = 0;
                    for (int i = 0; i < numLenBytes; i++)
                        len = (len << 8) | raw[2 + i];
                    long total = 2L + numLenBytes + len;
                    if (total > 0 && total <= raw.Length)
                        return raw[..(int)total];
                }
            }
        }

        int end = raw.Length;
        while (end > 0 && raw[end - 1] == 0)
            end--;
        return end == raw.Length ? raw : raw[..end];
    }

    private static bool IsAllZero(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
            if (span[i] != 0) return false;
        return true;
    }
}
