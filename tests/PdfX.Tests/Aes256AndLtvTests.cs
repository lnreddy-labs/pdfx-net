using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using PdfX.Cli;
using PdfX.Core.Document;
using PdfX.Core.IO;
using PdfX.Core.Security;
using PdfX.Core.Syntax;
using PdfX.Layout.Fluent;
using Xunit;

namespace PdfX.Tests;

public sealed class Aes256AndLtvTests : IDisposable
{
    private readonly string _tempRoot;

    public Aes256AndLtvTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pdfx-v09-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup races
        }
    }

    private static byte[] CreateSamplePdf(string title = "Confidential V0.9 Document", string body = "Classified AES-256 Revision 6 Payload")
    {
        return DocumentBuilder.Create(d => d
            .Meta(title, "PdfX Security Test Suite")
            .Heading(title)
            .Paragraph(body))
            .GeneratePdfBytes();
    }

    private static X509Certificate2 CreateSelfSignedCert(string commonName, bool isTsa = false)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            $"CN={commonName}, O=PdfX Security Tests",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation,
            critical: true));

        if (isTsa)
        {
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.8") }, // id-kp-timeStamping
                critical: true));
        }

        var now = DateTimeOffset.UtcNow;
        using var ephemeral = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        byte[] pfx = ephemeral.Export(X509ContentType.Pfx, "test-pwd");
        return X509CertificateLoader.LoadPkcs12(pfx, "test-pwd", X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
    }

    // =========================================================================
    // 1. AES-256 ISO 32000-2 Revision 6 (V=5, R=6) & Revision 5 Compatibility
    // =========================================================================

    [Fact]
    public void Aes256R6_EncryptSaveReopenUnlock_UserAndOwnerPasswordsAndWrongPassword()
    {
        const string secretBody = "Classified AES-256 Revision 6 Payload";
        const string secretTitle = "Top Secret AES-256 Title";
        byte[] plainPdf = CreateSamplePdf(secretTitle, secretBody);

        byte[] encryptedBytes;
        using (var doc = PdfDocument.Open(plainPdf))
        {
            PdfSecurityHandler.EncryptDocumentAes256(
                doc,
                userPassword: "user-pass-256",
                ownerPassword: "owner-pass-256",
                permissions: -4,
                encryptMetadata: true);

            Assert.Equal("2.0", doc.Version);
            encryptedBytes = doc.ToArray(new PdfSaveOptions { Version = doc.Version });
        }

        // Verify %PDF-2.0 header and that plaintext body is NOT exposed in raw bytes
        Assert.StartsWith("%PDF-2.0", Encoding.ASCII.GetString(encryptedBytes, 0, 8));
        Assert.DoesNotContain(secretBody, Encoding.Latin1.GetString(encryptedBytes));

        // 1. Re-open and verify locked state, wrong password rejection, and user password unlock
        using (var locked = PdfDocument.Open(encryptedBytes))
        {
            var sec = PdfSecurityHandler.InspectSecurity(locked);
            Assert.True(sec.IsEncrypted);
            Assert.Equal("Standard", sec.Filter);
            Assert.Equal(5, sec.Version);
            Assert.Equal(6, sec.Revision);
            Assert.Equal(256, sec.KeyLengthBits);
            Assert.Equal("AES-256", sec.CipherName);
            Assert.True(sec.EncryptMetadata);
            Assert.Equal(-4, sec.Permissions.RawFlags);

            // Content stream is unreadable before unlock
            string lockedText = "";
            try { lockedText = locked.ExtractText(); } catch { /* compressed/encrypted stream may fail Flate decode */ }
            Assert.DoesNotContain(secretBody, lockedText);

            // Wrong password must fail
            Assert.False(PdfSecurityHandler.TryUnlock(locked, "wrong-password"));
            Assert.True(PdfSecurityHandler.InspectSecurity(locked).IsEncrypted);

            // User password unlocks cleanly
            Assert.True(PdfSecurityHandler.TryUnlock(locked, "user-pass-256"));
            Assert.False(PdfSecurityHandler.InspectSecurity(locked).IsEncrypted);
            Assert.Contains(secretBody, locked.ExtractText());
            Assert.Equal(secretTitle, locked.GetMetadata().Title);
        }

        // 2. Re-open a fresh copy and unlock with owner password
        using (var lockedOwner = PdfDocument.Open(encryptedBytes))
        {
            Assert.True(PdfSecurityHandler.TryUnlock(lockedOwner, "owner-pass-256"));
            Assert.False(PdfSecurityHandler.InspectSecurity(lockedOwner).IsEncrypted);
            Assert.Contains(secretBody, lockedOwner.ExtractText());
            Assert.Equal(secretTitle, lockedOwner.GetMetadata().Title);
        }
    }

    [Fact]
    public void Aes256R6_EncryptDocumentEnumOverload_WorksAndProducesUniqueCiphertexts()
    {
        byte[] plainPdf = CreateSamplePdf("Enum Overload Doc", "Random IV Verification Body");

        byte[] enc1;
        using (var doc1 = PdfDocument.Open(plainPdf))
        {
            PdfSecurityHandler.EncryptDocument(doc1, "same-pass", "same-owner", PdfEncryptionAlgorithm.Aes256);
            enc1 = doc1.ToArray(new PdfSaveOptions { Version = doc1.Version });
        }

        byte[] enc2;
        using (var doc2 = PdfDocument.Open(plainPdf))
        {
            PdfSecurityHandler.EncryptDocument(doc2, "same-pass", "same-owner", PdfEncryptionAlgorithm.Aes256);
            enc2 = doc2.ToArray(new PdfSaveOptions { Version = doc2.Version });
        }

        // Cryptographically random file keys, salts, and IVs must produce distinct encrypted PDFs
        Assert.False(enc1.AsSpan().SequenceEqual(enc2));

        using var check1 = PdfDocument.Open(enc1);
        using var check2 = PdfDocument.Open(enc2);
        Assert.True(PdfSecurityHandler.TryUnlock(check1, "same-pass"));
        Assert.True(PdfSecurityHandler.TryUnlock(check2, "same-pass"));
        Assert.Contains("Random IV Verification Body", check1.ExtractText());
        Assert.Contains("Random IV Verification Body", check2.ExtractText());
    }

    [Fact]
    public void Aes256R6_PermsVerification_RejectsTamperedPermissionsOrEncryptMetadata()
    {
        byte[] plainPdf = CreateSamplePdf("Perms Guard", "Permissions Integrity Body");
        byte[] encryptedBytes;
        using (var doc = PdfDocument.Open(plainPdf))
        {
            PdfSecurityHandler.EncryptDocumentAes256(doc, "u-pwd", "o-pwd", permissions: -3904, encryptMetadata: true);
            encryptedBytes = doc.ToArray(new PdfSaveOptions { Version = doc.Version });
        }

        // 1. Tamper /P in /Encrypt dictionary -> /Perms verification must reject
        using (var docTamperP = PdfDocument.Open(encryptedBytes))
        {
            var encDict = (PdfDictionary)docTamperP.Resolve(docTamperP.Trailer["Encrypt"])!;
            encDict.SetInt("P", -4); // Was -3904
            Assert.False(PdfSecurityHandler.TryUnlock(docTamperP, "u-pwd"));
            Assert.False(PdfSecurityHandler.TryUnlock(docTamperP, "o-pwd"));
        }

        // 2. Tamper /EncryptMetadata in /Encrypt dictionary -> /Perms verification must reject
        using (var docTamperMeta = PdfDocument.Open(encryptedBytes))
        {
            var encDict = (PdfDictionary)docTamperMeta.Resolve(docTamperMeta.Trailer["Encrypt"])!;
            encDict["EncryptMetadata"] = PdfBool.False;
            Assert.False(PdfSecurityHandler.TryUnlock(docTamperMeta, "u-pwd"));
        }

        // 3. Tamper /Perms ciphertext byte -> /Perms verification must reject
        using (var docTamperPerms = PdfDocument.Open(encryptedBytes))
        {
            var encDict = (PdfDictionary)docTamperPerms.Resolve(docTamperPerms.Trailer["Encrypt"])!;
            var permsStr = (PdfString)encDict["Perms"]!;
            permsStr.Bytes[0] ^= 0xFF;
            Assert.False(PdfSecurityHandler.TryUnlock(docTamperPerms, "u-pwd"));
        }
    }

    [Fact]
    public void Aes256R6_EncryptMetadataFalse_KeepsMetadataReadableWhileEncryptingContent()
    {
        const string xmpXml = "<?xpacket begin=\"\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?><x:xmpmeta><dc:title>Visible Unencrypted XMP</dc:title></x:xmpmeta><?xpacket end=\"w\"?>";
        const string secretBody = "Encrypted Body When Metadata Cleartext";

        byte[] encryptedBytes;
        using (var doc = PdfDocument.Open(CreateSamplePdf("Meta Test", secretBody)))
        {
            var metaStream = new PdfStream(new PdfDictionary(), Encoding.UTF8.GetBytes(xmpXml));
            metaStream.Dictionary.SetName("Type", "Metadata");
            metaStream.Dictionary.SetName("Subtype", "XML");
            metaStream.Dictionary.SetInt("Length", metaStream.RawBytes.Length);
            var metaRef = doc.AddObject(metaStream);
            doc.Catalog!["Metadata"] = metaRef;

            PdfSecurityHandler.EncryptDocumentAes256(doc, "meta-user", "meta-owner", permissions: -4, encryptMetadata: false);
            encryptedBytes = doc.ToArray(new PdfSaveOptions { Version = doc.Version });
        }

        // Raw PDF bytes contain XMP XML in cleartext, NOT the encrypted page body
        string rawLatin1 = Encoding.Latin1.GetString(encryptedBytes);
        Assert.Contains("Visible Unencrypted XMP", rawLatin1);
        Assert.DoesNotContain(secretBody, rawLatin1);

        using var locked = PdfDocument.Open(encryptedBytes);
        var sec = PdfSecurityHandler.InspectSecurity(locked);
        Assert.True(sec.IsEncrypted);
        Assert.Equal(6, sec.Revision);
        Assert.False(sec.EncryptMetadata);

        // /Metadata stream is readable BEFORE unlock
        var lockedMetaStream = (PdfStream)locked.Resolve(locked.Catalog!["Metadata"])!;
        string lockedXml = Encoding.UTF8.GetString(lockedMetaStream.GetDecodedBytes());
        Assert.Contains("Visible Unencrypted XMP", lockedXml);

        // Unlock decrypts content stream while preserving unencrypted /Metadata intact
        Assert.True(PdfSecurityHandler.TryUnlock(locked, "meta-user"));
        Assert.Contains(secretBody, locked.ExtractText());

        var unlockedMetaStream = (PdfStream)locked.Resolve(locked.Catalog!["Metadata"])!;
        string unlockedXml = Encoding.UTF8.GetString(unlockedMetaStream.GetDecodedBytes());
        Assert.Equal(xmpXml, unlockedXml);
    }

    [Fact]
    public void Aes256R5_BackwardsCompatibility_UnlocksWithUserAndOwnerPasswords()
    {
        const string secretBody = "Legacy Revision 5 AES-256 Body";
        byte[] plainPdf = CreateSamplePdf("R5 Specimen", secretBody);

        // Construct a synthetic ISO 32000-2 Revision 5 (V=5, R=5, simple SHA-256) encrypted PDF
        byte[] r5Bytes;
        using (var doc = PdfDocument.Open(plainPdf))
        {
            byte[] fileKey = new byte[32];
            byte[] uValSalt = new byte[8];
            byte[] uKeySalt = new byte[8];
            byte[] oValSalt = new byte[8];
            byte[] oKeySalt = new byte[8];
            RandomNumberGenerator.Fill(fileKey);
            RandomNumberGenerator.Fill(uValSalt);
            RandomNumberGenerator.Fill(uKeySalt);
            RandomNumberGenerator.Fill(oValSalt);
            RandomNumberGenerator.Fill(oKeySalt);

            byte[] uPwd = Encoding.UTF8.GetBytes("r5-user");
            byte[] oPwd = Encoding.UTF8.GetBytes("r5-owner");

            byte[] uHash = SHA256.HashData([.. uPwd, .. uValSalt]);
            byte[] uVal = [.. uHash, .. uValSalt, .. uKeySalt];
            byte[] uInter = SHA256.HashData([.. uPwd, .. uKeySalt]);
            byte[] ueVal = AesCbcNoPad(fileKey, uInter, new byte[16]);

            byte[] oHash = SHA256.HashData([.. oPwd, .. oValSalt, .. uVal]);
            byte[] oVal = [.. oHash, .. oValSalt, .. oKeySalt];
            byte[] oInter = SHA256.HashData([.. oPwd, .. oKeySalt, .. uVal]);
            byte[] oeVal = AesCbcNoPad(fileKey, oInter, new byte[16]);

            var stdCf = new PdfDictionary();
            stdCf.SetName("CFM", "AESV3");
            stdCf.SetName("AuthEvent", "DocOpen");
            stdCf.SetInt("Length", 32);
            var cf = new PdfDictionary();
            cf["StdCF"] = stdCf;

            var encDict = new PdfDictionary();
            encDict.SetName("Filter", "Standard");
            encDict.SetInt("V", 5);
            encDict.SetInt("R", 5);
            encDict.SetInt("Length", 256);
            encDict.SetInt("P", -4);
            encDict["O"] = new PdfString(oVal, isHex: true);
            encDict["OE"] = new PdfString(oeVal, isHex: true);
            encDict["U"] = new PdfString(uVal, isHex: true);
            encDict["UE"] = new PdfString(ueVal, isHex: true);
            encDict["CF"] = cf;
            encDict.SetName("StmF", "StdCF");
            encDict.SetName("StrF", "StdCF");

            var encRef = doc.AddObject(encDict);
            doc.Trailer["Encrypt"] = encRef;

            foreach (var (objNum, obj) in doc.Objects)
            {
                if (objNum == encRef.ObjectNumber) continue;
                EncryptGraphDirectAes256(obj, fileKey);
            }

            r5Bytes = doc.ToArray();
        }

        // Verify R5 unlock with user password
        using (var dUser = PdfDocument.Open(r5Bytes))
        {
            var sec = PdfSecurityHandler.InspectSecurity(dUser);
            Assert.True(sec.IsEncrypted);
            Assert.Equal(5, sec.Version);
            Assert.Equal(5, sec.Revision);
            Assert.Equal("AES-256", sec.CipherName);

            Assert.False(PdfSecurityHandler.TryUnlock(dUser, "wrong"));
            Assert.True(PdfSecurityHandler.TryUnlock(dUser, "r5-user"));
            Assert.Contains(secretBody, dUser.ExtractText());
        }

        // Verify R5 unlock with owner password
        using (var dOwner = PdfDocument.Open(r5Bytes))
        {
            Assert.True(PdfSecurityHandler.TryUnlock(dOwner, "r5-owner"));
            Assert.Contains(secretBody, dOwner.ExtractText());
        }
    }

    [Fact]
    public void Algorithm2BHash_IsDeterministicAndHandlesUtf8AndLongPasswords()
    {
        byte[] salt = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] u48 = new byte[48];
        for (int i = 0; i < 48; i++) u48[i] = (byte)(i + 10);

        byte[] pwd = Encoding.UTF8.GetBytes("pässwörd-🔐-2026");
        byte[] h1 = PdfSecurityHandler.ComputeAlgorithm2BHash(pwd, salt);
        byte[] h2 = PdfSecurityHandler.ComputeAlgorithm2BHash(pwd, salt);
        byte[] hWithU = PdfSecurityHandler.ComputeAlgorithm2BHash(pwd, salt, u48);

        Assert.Equal(32, h1.Length);
        Assert.Equal(h1, h2);
        Assert.NotEqual(h1, hWithU);

        // Passwords longer than 127 bytes must truncate to 127 bytes per ISO 32000-2
        byte[] longPwd150 = Encoding.ASCII.GetBytes(new string('A', 127) + new string('B', 23));
        byte[] truncPwd127 = Encoding.ASCII.GetBytes(new string('A', 127));
        Assert.Equal(
            PdfSecurityHandler.ComputeAlgorithm2BHash(truncPwd127, salt),
            PdfSecurityHandler.ComputeAlgorithm2BHash(longPwd150, salt));
    }

    // =========================================================================
    // 2. RFC 3161 Timestamp Authority (Request, Local Token, Verify, HTTP)
    // =========================================================================

    [Fact]
    public void Rfc3161_TimeStampReq_EncodesValidDerWithMessageImprintNonceAndCertReq()
    {
        byte[] payload = Encoding.UTF8.GetBytes("Data to timestamp per RFC 3161");
        byte[] expectedHash = SHA256.HashData(payload);
        var nonce = new BigInteger(987654321012345678L);

        byte[] reqDer = PdfTimestampAuthority.BuildTimestampRequest(
            payload,
            policyOid: "1.2.3.4.5.6",
            nonce: nonce,
            certReq: true);

        var reader = new AsnReader(reqDer, AsnEncodingRules.DER);
        var seq = reader.ReadSequence();

        Assert.Equal(1, (int)seq.ReadInteger()); // version v1

        var imprint = seq.ReadSequence();
        var alg = imprint.ReadSequence();
        Assert.Equal(PdfTimestampAuthority.Sha256Oid, alg.ReadObjectIdentifier());
        alg.ReadNull();
        Assert.Equal(expectedHash, imprint.ReadOctetString());

        Assert.Equal("1.2.3.4.5.6", seq.ReadObjectIdentifier());
        Assert.Equal(nonce, seq.ReadInteger());
        Assert.True(seq.ReadBoolean());
        Assert.False(seq.HasData);
    }

    [Fact]
    public void Rfc3161_LocalTimestampToken_GenerateVerifyAndDetectTampering()
    {
        using var tsaCert = CreateSelfSignedCert("PdfX Local Test TSA", isTsa: true);
        byte[] data = Encoding.UTF8.GetBytes("RFC 3161 signed payload");
        var genTime = new DateTimeOffset(2026, 6, 15, 10, 30, 45, TimeSpan.Zero);

        byte[] token = PdfTimestampAuthority.CreateLocalTimestampToken(
            data,
            tsaCert,
            genTime: genTime,
            policyOid: "1.2.3.4.99",
            nonce: new BigInteger(424242));

        // 1. Valid verification
        var res = PdfTimestampAuthority.VerifyTimestampToken(token, data);
        Assert.True(res.IsValid);
        Assert.True(res.DigestMatches);
        Assert.True(res.SignatureValid);
        Assert.Equal(genTime, res.GenTimeUtc);
        Assert.Equal("1.2.3.4.99", res.PolicyOid);
        Assert.False(string.IsNullOrWhiteSpace(res.SerialNumberHex));
        Assert.Contains("PdfX Local Test TSA", res.TsaSubject);
        Assert.Null(res.Error);

        // 2. Tampered expected data -> digest mismatch
        byte[] tamperedData = data.ToArray();
        tamperedData[0] ^= 0x01;
        var badDigest = PdfTimestampAuthority.VerifyTimestampToken(token, tamperedData);
        Assert.False(badDigest.IsValid);
        Assert.False(badDigest.DigestMatches);
        Assert.True(badDigest.SignatureValid);
        Assert.NotNull(badDigest.Error);

        // 3. TimeStampResp encode + parse round-trip
        byte[] respDer = PdfTimestampAuthority.EncodeTimestampResponse(0, token, "Granted");
        var parsedResp = PdfTimestampAuthority.ParseTimestampResponse(respDer);
        Assert.True(parsedResp.IsGranted);
        Assert.Equal(0, parsedResp.PkiStatus);
        Assert.Equal("Granted", parsedResp.StatusMessage);
        Assert.Equal(token, parsedResp.TimeStampTokenDer);

        // 4. Rejected TimeStampResp
        byte[] rejDer = PdfTimestampAuthority.EncodeTimestampResponse(2, ReadOnlySpan<byte>.Empty, "Bad algorithm");
        var parsedRej = PdfTimestampAuthority.ParseTimestampResponse(rejDer);
        Assert.False(parsedRej.IsGranted);
        Assert.Equal(2, parsedRej.PkiStatus);
        Assert.Equal("Bad algorithm", parsedRej.StatusMessage);
        Assert.Null(parsedRej.TimeStampTokenDer);
    }

    [Fact]
    public async Task Rfc3161_RequestTimestampAsync_WithInMemoryHttpHandler_RoundTrips()
    {
        using var tsaCert = CreateSelfSignedCert("PdfX Mock HTTP TSA", isTsa: true);
        byte[] data = Encoding.UTF8.GetBytes("HTTP RFC 3161 request payload");
        string? observedContentType = null;

        using var handler = new LocalTsaHttpHandler(tsaCert, ct => observedContentType = ct);
        using var httpClient = new HttpClient(handler);

        byte[] token = await PdfTimestampAuthority.RequestTimestampAsync(
            new Uri("http://tsa.invalid/rfc3161"),
            data,
            httpClient);

        Assert.Equal("application/timestamp-query", observedContentType);
        var verification = PdfTimestampAuthority.VerifyTimestampToken(token, data);
        Assert.True(verification.IsValid);
        Assert.True(verification.DigestMatches);
        Assert.True(verification.SignatureValid);
        Assert.Contains("PdfX Mock HTTP TSA", verification.TsaSubject);
    }

    // =========================================================================
    // 3. PAdES-B-B -> PAdES-B-T -> PAdES-B-LT (/DSS + /VRI) -> PAdES-B-LTA
    // =========================================================================

    [Fact]
    public void PadesProgression_Cms_BB_BT_BLT_BLTA_FullChainVerifies()
    {
        byte[] originalPdf = CreateSamplePdf("PAdES LTV Contract", "Full PAdES-B-B through PAdES-B-LTA progression.");
        using var signerCert = CreateSelfSignedCert("Alice PAdES Signer");
        using var tsaCert = CreateSelfSignedCert("PdfX Qualified TSA", isTsa: true);

        // Stage 0: Standard CMS (adbe.pkcs7.detached, no timestamp, no DSS) -> "CMS"
        var cmsRes = PdfLocalSigner.SignBytes(originalPdf, signerCert, new PdfSignaturePrepareOptions
        {
            FieldName = "CmsSig",
            SubFilter = "adbe.pkcs7.detached",
            Incremental = true
        });
        var cmsReport = PdfSignatureVerifier.Verify(cmsRes.SignedPdfBytes);
        Assert.True(cmsReport.AllValid);
        Assert.Equal("CMS", cmsReport.Signatures[0].PadesLevel);
        Assert.False(cmsReport.Signatures[0].HasTimestamp);
        Assert.False(cmsReport.Signatures[0].HasDss);

        // Stage 1: PAdES-B-B (ETSI.CAdES.detached, no timestamp, no DSS) -> "PAdES-B-B"
        var bbRes = PdfLocalSigner.SignBytes(originalPdf, signerCert, new PdfSignaturePrepareOptions
        {
            FieldName = "PadesSig",
            SubFilter = "ETSI.CAdES.detached",
            Incremental = true
        });
        var bbReport = PdfSignatureVerifier.Verify(bbRes.SignedPdfBytes);
        Assert.True(bbReport.AllValid);
        var bbSig = bbReport.Signatures[0];
        Assert.Equal("PAdES-B-B", bbSig.PadesLevel);
        Assert.False(bbSig.HasTimestamp);
        Assert.False(bbSig.TimestampValid);
        Assert.False(bbSig.HasDss);
        Assert.False(bbSig.HasVriForSignature);

        // Stage 2: PAdES-B-T (ETSI.CAdES.detached + embedded id-aa-signatureTimeStampToken) -> "PAdES-B-T"
        var signTime = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        var btRes = PdfLocalSigner.SignBytes(originalPdf, signerCert, new PdfSignaturePrepareOptions
        {
            FieldName = "PadesSig",
            SubFilter = "ETSI.CAdES.detached",
            SigningTime = signTime,
            TsaCertificate = tsaCert,
            Incremental = true
        });
        Assert.True(btRes.UsedIncrementalSave);
        Assert.NotEmpty(btRes.CmsSignatureBytes);

        var btReport = PdfSignatureVerifier.Verify(btRes.SignedPdfBytes);
        Assert.True(btReport.AllValid);
        var btSig = btReport.Signatures[0];
        Assert.True(btSig.IsValid);
        Assert.True(btSig.HasTimestamp);
        Assert.True(btSig.TimestampValid);
        Assert.Equal(signTime, btSig.TimestampUtc);
        Assert.False(btSig.HasDss);
        Assert.False(btSig.HasVriForSignature);
        Assert.Equal("PAdES-B-T", btSig.PadesLevel);

        // Stage 3: PAdES-B-LT (Incremental /DSS + /VRI, preserving prior signature byte-for-byte!) -> "PAdES-B-LT"
        byte[] syntheticOcsp = Encoding.ASCII.GetBytes("DER-OCSP-RESPONSE-BYTES-V1");
        byte[] syntheticCrl = Encoding.ASCII.GetBytes("DER-CRL-BYTES-V1");
        var ltvData = new PdfLtvValidationData
        {
            Certificates = [signerCert.RawData, tsaCert.RawData],
            OcspResponses = [syntheticOcsp],
            Crls = [syntheticCrl],
            UpdateTime = signTime.AddMinutes(1)
        };

        var ltSave = PdfLtvStore.AddLtvDataBytes(
            btRes.SignedPdfBytes,
            ltvData,
            signatureContentsForVri: btRes.CmsSignatureBytes,
            incremental: true);

        Assert.True(ltSave.UsedIncrementalSave);
        Assert.True(ltSave.Bytes.AsSpan(0, btRes.SignedPdfBytes.Length).SequenceEqual(btRes.SignedPdfBytes));

        using (var ltDoc = PdfDocument.Open(ltSave.Bytes))
        {
            var dssInfo = PdfLtvStore.InspectDss(ltDoc);
            Assert.True(dssInfo.HasDss);
            Assert.Equal(2, dssInfo.CertCount);
            Assert.Equal(1, dssInfo.OcspCount);
            Assert.Equal(1, dssInfo.CrlCount);
            string expectedVriKey = PdfLtvStore.ComputeVriKey(btRes.CmsSignatureBytes);
            Assert.Equal(40, expectedVriKey.Length);
            Assert.Contains(expectedVriKey, dssInfo.VriKeys);
        }

        var ltReport = PdfSignatureVerifier.Verify(ltSave.Bytes);
        Assert.Equal(1, ltReport.TotalSignatures);
        Assert.Equal(1, ltReport.ValidSignatures);
        Assert.True(ltReport.AllValid);
        Assert.NotNull(ltReport.Dss);
        Assert.True(ltReport.Dss!.HasDss);
        Assert.Equal(2, ltReport.Dss.CertCount);

        var ltSig = ltReport.Signatures[0];
        Assert.True(ltSig.IsValid);
        Assert.True(ltSig.IsDigestValid);
        Assert.True(ltSig.IsCryptographicallyValid);
        Assert.True(ltSig.HasTimestamp);
        Assert.True(ltSig.TimestampValid);
        Assert.True(ltSig.HasDss);
        Assert.True(ltSig.HasVriForSignature);
        Assert.Equal("PAdES-B-LT", ltSig.PadesLevel);

        // Stage 4: PAdES-B-LTA (Incremental /DocTimeStamp /SubFilter /ETSI.RFC3161) -> "PAdES-B-LTA"
        var archiveTsTime = signTime.AddMinutes(5);
        var ltaRes = PdfLocalSigner.SignDocumentTimestampBytes(
            ltSave.Bytes,
            tsaCert,
            genTime: archiveTsTime,
            options: new PdfSignaturePrepareOptions { FieldName = "ArchiveTimeStamp1", Incremental = true });

        Assert.True(ltaRes.UsedIncrementalSave);
        Assert.Equal("ETSI.RFC3161", ltaRes.SubFilter);
        Assert.Equal("ArchiveTimeStamp1", ltaRes.FieldName);
        Assert.True(ltaRes.SignedPdfBytes.AsSpan(0, ltSave.Bytes.Length).SequenceEqual(ltSave.Bytes));

        var ltaReport = PdfSignatureVerifier.Verify(ltaRes.SignedPdfBytes);
        Assert.Equal(2, ltaReport.TotalSignatures);
        Assert.Equal(2, ltaReport.ValidSignatures);
        Assert.True(ltaReport.AllValid);

        var primarySig = ltaReport.Signatures.Single(s => s.FieldName == "PadesSig");
        var docTsSig = ltaReport.Signatures.Single(s => s.FieldName == "ArchiveTimeStamp1");

        Assert.True(primarySig.IsValid);
        Assert.False(primarySig.IsDocumentTimestamp);
        Assert.True(primarySig.HasTimestamp);
        Assert.True(primarySig.TimestampValid);
        Assert.True(primarySig.HasDss);
        Assert.True(primarySig.HasVriForSignature);
        Assert.Equal("PAdES-B-LTA", primarySig.PadesLevel);

        Assert.True(docTsSig.IsValid);
        Assert.True(docTsSig.IsDocumentTimestamp);
        Assert.Equal("ETSI.RFC3161", docTsSig.SubFilter);
        Assert.True(docTsSig.CoversWholeDocument);
        Assert.False(docTsSig.ModifiedAfterSigning);
        Assert.True(docTsSig.HasTimestamp);
        Assert.True(docTsSig.TimestampValid);
        Assert.Equal(archiveTsTime, docTsSig.TimestampUtc);
        Assert.True(docTsSig.HasDss);
        Assert.Equal("PAdES-B-LTA", docTsSig.PadesLevel);
        Assert.Contains("PdfX Qualified TSA", docTsSig.SignerCertificate!.Subject);
    }

    [Fact]
    public void PadesLtv_DssMerge_DeduplicatesIdenticalCertsAndPreservesMultipleVriEntries()
    {
        byte[] originalPdf = CreateSamplePdf("DSS Merge Test", "Testing DSS deduplication.");
        using var cert1 = CreateSelfSignedCert("Signer One");
        using var cert2 = CreateSelfSignedCert("Signer Two");

        var sig1 = PdfLocalSigner.SignBytes(originalPdf, cert1, new PdfSignaturePrepareOptions
        {
            FieldName = "Sig1",
            SubFilter = "ETSI.CAdES.detached"
        });
        var sig2 = PdfLocalSigner.SignBytes(sig1.SignedPdfBytes, cert2, new PdfSignaturePrepareOptions
        {
            FieldName = "Sig2",
            SubFilter = "ETSI.CAdES.detached"
        });

        // First DSS append with cert1 + VRI for sig1
        var dss1 = PdfLtvStore.AddLtvDataBytes(
            sig2.SignedPdfBytes,
            new PdfLtvValidationData { Certificates = [cert1.RawData] },
            signatureContentsForVri: sig1.CmsSignatureBytes,
            incremental: true);

        // Second DSS append with cert1 (duplicate!) + cert2 + VRI for sig2
        var dss2 = PdfLtvStore.AddLtvDataBytes(
            dss1.Bytes,
            new PdfLtvValidationData { Certificates = [cert1.RawData, cert2.RawData] },
            signatureContentsForVri: sig2.CmsSignatureBytes,
            incremental: true);

        using var doc = PdfDocument.Open(dss2.Bytes);
        var info = PdfLtvStore.InspectDss(doc);
        Assert.True(info.HasDss);
        Assert.Equal(2, info.CertCount); // cert1 deduplicated, cert2 added
        Assert.Equal(2, info.VriKeys.Count);
        Assert.Contains(PdfLtvStore.ComputeVriKey(sig1.CmsSignatureBytes), info.VriKeys);
        Assert.Contains(PdfLtvStore.ComputeVriKey(sig2.CmsSignatureBytes), info.VriKeys);

        // Both original signatures still verify cleanly
        var report = PdfSignatureVerifier.Verify(dss2.Bytes);
        Assert.True(report.AllValid);
        Assert.All(report.Signatures, s => Assert.True(s.HasVriForSignature));
    }

    [Fact]
    public void CliToolDispatcher_Aes256EncryptUnlockAndPadesLtaVerificationOutput()
    {
        byte[] plainPdf = CreateSamplePdf("CLI V0.9 Security", "CLI AES-256 and PAdES-LTA verification");
        File.WriteAllBytes(Path.Combine(_tempRoot, "plain.pdf"), plainPdf);

        var guard = new SandboxPathGuard(_tempRoot);
        var dispatcher = new ToolDispatcher(guard);

        // 1. pdf_encrypt with algorithm=aes256
        var encJson = JsonNode.Parse(dispatcher.Execute("pdf_encrypt", new JsonObject
        {
            ["input"] = "plain.pdf",
            ["output"] = "aes256.pdf",
            ["userPassword"] = "cli-user-256",
            ["ownerPassword"] = "cli-owner-256",
            ["algorithm"] = "aes256"
        }))!.AsObject();

        Assert.Equal("ok", encJson["status"]!.GetValue<string>());
        Assert.Equal("AES-256", encJson["cipher"]!.GetValue<string>());
        Assert.Equal(6, encJson["revision"]!.GetValue<int>());

        // 2. pdf_inspect shows V=5, R=6, AES-256
        var inspectJson = JsonNode.Parse(dispatcher.Execute("pdf_inspect", new JsonObject
        {
            ["input"] = "aes256.pdf"
        }))!.AsObject();
        Assert.Equal("2.0", inspectJson["version"]!.GetValue<string>());
        Assert.True(inspectJson["security"]!["isEncrypted"]!.GetValue<bool>());
        Assert.Equal("AES-256", inspectJson["security"]!["cipherName"]!.GetValue<string>());
        Assert.Equal(6, inspectJson["security"]!["revision"]!.GetValue<int>());

        // 3. pdf_unlock with owner password succeeds
        var unlockJson = JsonNode.Parse(dispatcher.Execute("pdf_unlock", new JsonObject
        {
            ["input"] = "aes256.pdf",
            ["output"] = "unlocked.pdf",
            ["password"] = "cli-owner-256"
        }))!.AsObject();
        Assert.True(unlockJson["unlocked"]!.GetValue<bool>());

        using (var unlockedDoc = PdfDocument.Open(File.ReadAllBytes(Path.Combine(_tempRoot, "unlocked.pdf"))))
            Assert.Contains("CLI AES-256 and PAdES-LTA verification", unlockedDoc.ExtractText());

        // 4. pdf_verify_signatures emits PAdES-B-LTA, timestamp, and DSS fields
        using var signerCert = CreateSelfSignedCert("CLI PAdES Signer");
        using var tsaCert = CreateSelfSignedCert("CLI TSA", isTsa: true);

        var bt = PdfLocalSigner.SignBytes(plainPdf, signerCert, new PdfSignaturePrepareOptions
        {
            FieldName = "CliLtaSig",
            SubFilter = "ETSI.CAdES.detached",
            TsaCertificate = tsaCert
        });
        var blt = PdfLtvStore.AddLtvDataBytes(
            bt.SignedPdfBytes,
            new PdfLtvValidationData { Certificates = [signerCert.RawData, tsaCert.RawData] },
            signatureContentsForVri: bt.CmsSignatureBytes);
        var blta = PdfLocalSigner.SignDocumentTimestampBytes(blt.Bytes, tsaCert);

        File.WriteAllBytes(Path.Combine(_tempRoot, "lta.pdf"), blta.SignedPdfBytes);
        var verifyJson = JsonNode.Parse(dispatcher.Execute("pdf_verify_signatures", new JsonObject
        {
            ["input"] = "lta.pdf"
        }))!.AsObject();

        Assert.True(verifyJson["allValid"]!.GetValue<bool>());
        Assert.Equal(2, verifyJson["validSignatures"]!.GetValue<int>());
        Assert.True(verifyJson["dss"]!["hasDss"]!.GetValue<bool>());
        Assert.Equal(2, verifyJson["dss"]!["certCount"]!.GetValue<int>());

        var sig0 = verifyJson["signatures"]![0]!.AsObject();
        Assert.Equal("PAdES-B-LTA", sig0["padesLevel"]!.GetValue<string>());
        Assert.True(sig0["hasTimestamp"]!.GetValue<bool>());
        Assert.True(sig0["timestampValid"]!.GetValue<bool>());
        Assert.True(sig0["hasDss"]!.GetValue<bool>());
        Assert.True(sig0["hasVriForSignature"]!.GetValue<bool>());
    }

    [Fact]
    public void PadesTimestampProviderCallback_AndTamperedDocTimeStamp_BehaveCorrectly()
    {
        byte[] originalPdf = CreateSamplePdf("Callback TSA & Tamper Check", "Verifying delegate TSA provider and DocTimeStamp tamper detection.");
        using var signerCert = CreateSelfSignedCert("Delegate Signer");
        using var tsaCert = CreateSelfSignedCert("Delegate TSA", isTsa: true);

        bool providerCalled = false;
        var bt = PdfLocalSigner.SignBytes(originalPdf, signerCert, new PdfSignaturePrepareOptions
        {
            FieldName = "CallbackSig",
            SubFilter = "ETSI.CAdES.detached",
            TimestampTokenProvider = sigValue =>
            {
                providerCalled = true;
                Assert.NotEmpty(sigValue);
                return PdfTimestampAuthority.CreateLocalTimestampToken(sigValue, tsaCert);
            }
        });

        Assert.True(providerCalled);
        var btReport = PdfSignatureVerifier.Verify(bt.SignedPdfBytes);
        Assert.True(btReport.AllValid);
        Assert.Equal("PAdES-B-T", btReport.Signatures[0].PadesLevel);
        Assert.True(btReport.Signatures[0].TimestampValid);

        // Append DocTimeStamp and tamper inside its ByteRange
        var tsRes = PdfLocalSigner.SignDocumentTimestampBytes(bt.SignedPdfBytes, tsaCert);
        byte[] tampered = tsRes.SignedPdfBytes.ToArray();
        tampered[40] ^= 0x01;

        var tamperedReport = PdfSignatureVerifier.Verify(tampered);
        Assert.False(tamperedReport.AllValid);
        var docTs = tamperedReport.Signatures.Single(s => s.IsDocumentTimestamp);
        Assert.False(docTs.IsValid);
        Assert.False(docTs.IsDigestValid);
        Assert.False(docTs.TimestampValid);
        Assert.Equal("None", docTs.PadesLevel);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static byte[] AesCbcNoPad(byte[] plaintext, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(plaintext, 0, plaintext.Length);
    }

    private static void EncryptGraphDirectAes256(PdfObject obj, byte[] fileKey)
    {
        switch (obj)
        {
            case PdfString s:
                s.Bytes = AesCbcPkcs7(s.Bytes, fileKey);
                s.IsHex = true;
                break;
            case PdfStream stm:
                stm.RawBytes = AesCbcPkcs7(stm.RawBytes, fileKey);
                stm.Dictionary.SetInt("Length", stm.RawBytes.Length);
                EncryptGraphDirectAes256(stm.Dictionary, fileKey);
                break;
            case PdfArray arr:
                foreach (var item in arr.Items) EncryptGraphDirectAes256(item, fileKey);
                break;
            case PdfDictionary dict:
                foreach (var kv in dict.Entries) EncryptGraphDirectAes256(kv.Value, fileKey);
                break;
        }
    }

    private static byte[] AesCbcPkcs7(byte[] data, byte[] key)
    {
        byte[] iv = new byte[16];
        RandomNumberGenerator.Fill(iv);
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var enc = aes.CreateEncryptor();
        byte[] cipher = enc.TransformFinalBlock(data, 0, data.Length);
        return [.. iv, .. cipher];
    }

    private sealed class LocalTsaHttpHandler(X509Certificate2 tsaCert, Action<string?> onContentType) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onContentType(request.Content?.Headers.ContentType?.MediaType);
            byte[] reqBytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);

            // Parse TimeStampReq to extract MessageImprint hash and optional nonce
            var reader = new AsnReader(reqBytes, AsnEncodingRules.DER);
            var seq = reader.ReadSequence();
            _ = seq.ReadInteger(); // version
            var imprint = seq.ReadSequence();
            _ = imprint.ReadSequence(); // hashAlgorithm
            byte[] hashedMessage = imprint.ReadOctetString();

            BigInteger? nonce = null;
            if (seq.HasData && seq.PeekTag() == Asn1Tag.ObjectIdentifier)
                _ = seq.ReadObjectIdentifier();
            if (seq.HasData && seq.PeekTag() == Asn1Tag.Integer)
                nonce = seq.ReadInteger();

            // Create TSTInfo directly from requested hash and sign with tsaCert
            byte[] serialBytes = new byte[8];
            RandomNumberGenerator.Fill(serialBytes);
            serialBytes[0] &= 0x7F;
            if (serialBytes[0] == 0) serialBytes[0] = 1;
            var serial = new BigInteger(serialBytes, isUnsigned: true, isBigEndian: true);

            byte[] tstInfoDer = PdfTimestampAuthority.EncodeTstInfo(hashedMessage, serial, DateTimeOffset.UtcNow, "1.2.3.4.1", PdfTimestampAuthority.Sha256Oid, nonce);
            var cms = new System.Security.Cryptography.Pkcs.SignedCms(
                new System.Security.Cryptography.Pkcs.ContentInfo(new Oid(PdfTimestampAuthority.TstInfoContentTypeOid), tstInfoDer),
                detached: false);
            var signer = new System.Security.Cryptography.Pkcs.CmsSigner(System.Security.Cryptography.Pkcs.SubjectIdentifierType.IssuerAndSerialNumber, tsaCert)
            {
                DigestAlgorithm = new Oid(PdfTimestampAuthority.Sha256Oid),
                IncludeOption = X509IncludeOption.WholeChain
            };
            cms.ComputeSignature(signer, silent: true);

            byte[] respDer = PdfTimestampAuthority.EncodeTimestampResponse(0, cms.Encode());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(respDer)
            };
        }
    }
}
