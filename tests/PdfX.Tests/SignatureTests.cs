using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using PdfX.Cli;
using PdfX.Core.Document;
using PdfX.Core.IO;
using PdfX.Core.Security;
using PdfX.Layout.Fluent;
using Xunit;

namespace PdfX.Tests;

public sealed class SignatureTests : IDisposable
{
    private readonly string _tempRoot;

    public SignatureTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pdfx-sig-{Guid.NewGuid():N}");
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

    private static byte[] CreateSamplePdf(string heading = "Digital Signature Specimen", string body = "Signed content payload.")
    {
        return DocumentBuilder.Create(d => d
            .Meta(heading, "PdfX Signature Tests")
            .Heading(heading)
            .Paragraph(body))
            .GeneratePdfBytes();
    }

    private static X509Certificate2 CreateSelfSignedRsa2048Cert(string commonName)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            $"CN={commonName}, O=PdfX Test Org",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation,
            critical: true));

        var now = DateTimeOffset.UtcNow;
        using var ephemeral = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        byte[] pfx = ephemeral.Export(X509ContentType.Pfx, "test-pwd");
        return X509CertificateLoader.LoadPkcs12(pfx, "test-pwd", X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
    }

    private static X509Certificate2 CreateSelfSignedEcdsaP256Cert(string commonName)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(
            $"CN={commonName}, O=PdfX Test Org",
            ecdsa,
            HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation,
            critical: true));

        var now = DateTimeOffset.UtcNow;
        using var ephemeral = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        byte[] pfx = ephemeral.Export(X509ContentType.Pfx, "test-pwd");
        return X509CertificateLoader.LoadPkcs12(pfx, "test-pwd", X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
    }

    [Fact]
    public void SignAndVerify_Rsa2048_AdbePkcs7Detached_Valid()
    {
        byte[] originalPdf = CreateSamplePdf();
        using var cert = CreateSelfSignedRsa2048Cert("Alice RSA-2048");

        var signResult = PdfLocalSigner.SignBytes(originalPdf, cert, new PdfSignaturePrepareOptions
        {
            SignerName = "Alice RSA-2048",
            Reason = "Contract Approval",
            Location = "Zurich",
            FieldName = "PrimarySignature",
            SubFilter = "adbe.pkcs7.detached",
            Incremental = true
        });

        Assert.True(signResult.UsedIncrementalSave);
        Assert.Equal("PrimarySignature", signResult.FieldName);
        Assert.True(signResult.SignedPdfBytes.AsSpan(0, originalPdf.Length).SequenceEqual(originalPdf));

        var report = PdfSignatureVerifier.Verify(signResult.SignedPdfBytes);
        Assert.True(report.CmsVerificationSupported);
        Assert.Equal(1, report.TotalSignatures);
        Assert.Equal(1, report.ValidSignatures);
        Assert.True(report.AllValid);

        var sig = report.Signatures[0];
        Assert.Equal("PrimarySignature", sig.FieldName);
        Assert.Equal("Alice RSA-2048", sig.SignerName);
        Assert.Equal("Contract Approval", sig.Reason);
        Assert.Equal("Zurich", sig.Location);
        Assert.Equal("Adobe.PPKLite", sig.Filter);
        Assert.Equal("adbe.pkcs7.detached", sig.SubFilter);
        Assert.True(sig.IsSigned);
        Assert.True(sig.IsByteRangeValid);
        Assert.True(sig.CoversWholeDocument);
        Assert.False(sig.ModifiedAfterSigning);
        Assert.Equal("SHA256", sig.DigestAlgorithm);
        Assert.True(sig.IsDigestValid);
        Assert.Equal(sig.ComputedDigestHex, sig.EmbeddedDigestHex);
        Assert.Equal(signResult.Sha256DigestHex, sig.ComputedDigestHex);
        Assert.True(sig.IsCryptographicallyValid);
        Assert.True(sig.IsValid);
        Assert.Equal("Valid", sig.Status);
        Assert.NotNull(sig.CmsSigningTime);

        Assert.NotNull(sig.SignerCertificate);
        Assert.Contains("Alice RSA-2048", sig.SignerCertificate!.Subject);
        Assert.Contains("Alice RSA-2048", sig.SignerCertificate.Issuer);
        Assert.True(sig.SignerCertificate.IsCurrentlyValid);
        Assert.True(sig.SignerCertificate.IsSelfSigned);
        Assert.False(sig.SignerCertificate.ChainTrusted); // Self-signed cert not in OS root store
        Assert.NotEmpty(sig.SignerCertificate.ChainStatus);
    }

    [Fact]
    public void SignAndVerify_EcdsaP256_CadesDetached_Valid()
    {
        byte[] originalPdf = CreateSamplePdf("ECDSA P-256 CAdES Specimen");
        using var cert = CreateSelfSignedEcdsaP256Cert("Bob ECDSA-P256");

        var signResult = PdfLocalSigner.SignBytes(originalPdf, cert, new PdfSignaturePrepareOptions
        {
            SignerName = "Bob ECDSA-P256",
            Reason = "CAdES Approval",
            FieldName = "EcdsaSig",
            SubFilter = "ETSI.CAdES.detached",
            Incremental = true
        });

        Assert.True(signResult.UsedIncrementalSave);
        Assert.Equal("ETSI.CAdES.detached", signResult.SubFilter);

        var report = PdfSignatureVerifier.Verify(signResult.SignedPdfBytes);
        Assert.Equal(1, report.TotalSignatures);
        Assert.Equal(1, report.ValidSignatures);
        Assert.True(report.AllValid);

        var sig = report.Signatures[0];
        Assert.Equal("EcdsaSig", sig.FieldName);
        Assert.Equal("ETSI.CAdES.detached", sig.SubFilter);
        Assert.True(sig.IsByteRangeValid);
        Assert.True(sig.CoversWholeDocument);
        Assert.False(sig.ModifiedAfterSigning);
        Assert.True(sig.IsDigestValid);
        Assert.True(sig.IsCryptographicallyValid);
        Assert.True(sig.IsValid);
        Assert.Contains("Bob ECDSA-P256", sig.SignerCertificate!.Subject);
    }

    [Fact]
    public void Verify_TamperInsideByteRange_ReturnsInvalid()
    {
        byte[] originalPdf = CreateSamplePdf("Tamper Test Document", "Original untampered body text.");
        using var cert = CreateSelfSignedRsa2048Cert("Tamper Guard Signer");

        var signResult = PdfLocalSigner.SignBytes(originalPdf, cert);
        byte[] tampered = signResult.SignedPdfBytes.ToArray();

        // Flip a byte inside the signed original content (well inside ByteRange[0..1], after header)
        int tamperOffset = 32;
        tampered[tamperOffset] ^= 0x01;

        var report = PdfSignatureVerifier.Verify(tampered);
        Assert.Equal(1, report.TotalSignatures);
        Assert.Equal(0, report.ValidSignatures);
        Assert.False(report.AllValid);

        var sig = report.Signatures[0];
        Assert.True(sig.IsByteRangeValid);
        Assert.False(sig.IsDigestValid);
        Assert.False(sig.IsCryptographicallyValid);
        Assert.False(sig.IsValid);
        Assert.NotEqual(sig.ComputedDigestHex, sig.EmbeddedDigestHex);
        Assert.Contains("Invalid", sig.Status);
    }

    [Fact]
    public void Verify_IncrementalUpdateAfterSigning_ReportsModifiedAfterSigning()
    {
        byte[] originalPdf = CreateSamplePdf("Post-Sign Modification Test");
        using var cert = CreateSelfSignedRsa2048Cert("Initial Signer");

        var signResult = PdfLocalSigner.SignBytes(originalPdf, cert, new PdfSignaturePrepareOptions
        {
            FieldName = "InitialSig",
            Incremental = true
        });

        // Apply an incremental stamp update after signing
        byte[] modifiedAfterSign;
        using (var signedDoc = PdfDocument.Open(signResult.SignedPdfBytes))
        {
            PdfPageOperations.ApplyStamp(signedDoc, new StampOptions
            {
                WatermarkText = "POST-SIGN STAMP"
            });
            var save = signedDoc.SaveDetailed(new PdfSaveOptions { Incremental = true });
            Assert.True(save.UsedIncrementalSave);
            modifiedAfterSign = save.Bytes;
        }

        Assert.True(modifiedAfterSign.Length > signResult.SignedPdfBytes.Length);
        Assert.True(modifiedAfterSign.AsSpan(0, signResult.SignedPdfBytes.Length).SequenceEqual(signResult.SignedPdfBytes));

        var report = PdfSignatureVerifier.Verify(modifiedAfterSign);
        Assert.Equal(1, report.TotalSignatures);

        var sig = report.Signatures[0];
        Assert.True(sig.IsByteRangeValid);
        Assert.True(sig.IsDigestValid);
        Assert.True(sig.IsCryptographicallyValid);
        Assert.False(sig.CoversWholeDocument);
        Assert.True(sig.ModifiedAfterSigning);
        Assert.Contains("modified after signing", sig.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TwoSequentialSignatures_RsaThenEcdsa_BothVerify()
    {
        byte[] originalPdf = CreateSamplePdf("Multi-Party Agreement", "Requires two sequential signatures.");
        using var cert1 = CreateSelfSignedRsa2048Cert("First Signer RSA");
        using var cert2 = CreateSelfSignedEcdsaP256Cert("Second Signer ECDSA");

        // 1st signature (incremental over original PDF)
        var firstSign = PdfLocalSigner.SignBytes(originalPdf, cert1, new PdfSignaturePrepareOptions
        {
            SignerName = "First Signer RSA",
            Reason = "Party A Approval",
            FieldName = "SignaturePartyA",
            Incremental = true
        });
        Assert.True(firstSign.UsedIncrementalSave);

        // 2nd signature (incremental over 1st signed PDF)
        var secondSign = PdfLocalSigner.SignBytes(firstSign.SignedPdfBytes, cert2, new PdfSignaturePrepareOptions
        {
            SignerName = "Second Signer ECDSA",
            Reason = "Party B Countersign",
            FieldName = "SignaturePartyB",
            Incremental = true
        });
        Assert.True(secondSign.UsedIncrementalSave);

        // Prior signed PDF bytes must remain byte-for-byte untouched
        Assert.True(secondSign.SignedPdfBytes.AsSpan(0, firstSign.SignedPdfBytes.Length).SequenceEqual(firstSign.SignedPdfBytes));

        var report = PdfSignatureVerifier.Verify(secondSign.SignedPdfBytes);
        Assert.Equal(2, report.TotalSignatures);
        Assert.Equal(2, report.ValidSignatures);
        Assert.True(report.AllValid);

        var sig1 = report.Signatures.Single(s => s.FieldName == "SignaturePartyA");
        var sig2 = report.Signatures.Single(s => s.FieldName == "SignaturePartyB");

        Assert.True(sig1.IsValid);
        Assert.True(sig1.IsDigestValid);
        Assert.True(sig1.IsCryptographicallyValid);
        Assert.False(sig1.CoversWholeDocument);
        Assert.True(sig1.ModifiedAfterSigning);
        Assert.Contains("First Signer RSA", sig1.SignerCertificate!.Subject);

        Assert.True(sig2.IsValid);
        Assert.True(sig2.IsDigestValid);
        Assert.True(sig2.IsCryptographicallyValid);
        Assert.True(sig2.CoversWholeDocument);
        Assert.False(sig2.ModifiedAfterSigning);
        Assert.Contains("Second Signer ECDSA", sig2.SignerCertificate!.Subject);
    }

    [Fact]
    public void EmbedDetachedCmsSignature_ValidEmbedAndRejectsOversizedSignature()
    {
        byte[] originalPdf = CreateSamplePdf("External Embed Test");
        using var cert = CreateSelfSignedRsa2048Cert("External HSM Signer");

        // 1. Valid prepare -> external sign -> embed from raw prepared PDF bytes
        using var doc = PdfDocument.Open(originalPdf);
        var pkg = PdfExternalSignature.PrepareForExternalSigning(doc, new PdfSignaturePrepareOptions
        {
            SignerName = "External HSM Signer",
            FieldName = "ExternalSig",
            Incremental = true,
            ReservedSignatureBytes = 4096
        });

        byte[] signedData = PdfExternalSignature.ExtractSignedBytes(pkg.PreparedPdfBytes, pkg.ByteRange);
        byte[] derCms = PdfLocalSigner.ComputeDetachedCmsSignature(signedData, cert);

        byte[] embeddedPdf = PdfExternalSignature.EmbedDetachedCmsSignature(pkg.PreparedPdfBytes, derCms);
        Assert.Equal(pkg.PreparedPdfBytes.Length, embeddedPdf.Length);

        // Verify ByteRange bytes were not shifted or altered
        Assert.True(embeddedPdf.AsSpan(0, (int)pkg.ByteRange[1]).SequenceEqual(pkg.PreparedPdfBytes.AsSpan(0, (int)pkg.ByteRange[1])));
        Assert.True(embeddedPdf.AsSpan((int)pkg.ByteRange[2]).SequenceEqual(pkg.PreparedPdfBytes.AsSpan((int)pkg.ByteRange[2])));

        var report = PdfSignatureVerifier.Verify(embeddedPdf);
        Assert.True(report.AllValid);
        Assert.Equal(1, report.ValidSignatures);

        // 2. Reject oversized signature (both EmbedDetachedCmsSignature and InjectDetachedCmsSignature)
        using var smallDoc = PdfDocument.Open(originalPdf);
        var smallPkg = PdfExternalSignature.PrepareForExternalSigning(smallDoc, new PdfSignaturePrepareOptions
        {
            SignerName = "Small Buffer Signer",
            ReservedSignatureBytes = 64
        });

        byte[] oversizedCms = new byte[128];
        RandomNumberGenerator.Fill(oversizedCms);

        Assert.Throws<ArgumentException>(() =>
            PdfExternalSignature.EmbedDetachedCmsSignature(smallPkg.PreparedPdfBytes, oversizedCms));
        Assert.Throws<ArgumentException>(() =>
            PdfExternalSignature.InjectDetachedCmsSignature(smallPkg, oversizedCms));
    }

    [Fact]
    public void CliAndMcp_SignEmbedLocalSignVerifyAndSandboxGuard()
    {
        byte[] originalPdf = CreateSamplePdf("CLI MCP Signature Pipeline");
        File.WriteAllBytes(Path.Combine(_tempRoot, "doc.pdf"), originalPdf);

        using var cert = CreateSelfSignedRsa2048Cert("CLI PFX Signer");
        const string pfxPassword = "pdfx-cli-secret-pwd";
        const string envVarName = "PDFX_TEST_PFX_PWD";
        File.WriteAllBytes(Path.Combine(_tempRoot, "signer.pfx"), cert.Export(X509ContentType.Pfx, pfxPassword));

        var guard = new SandboxPathGuard(_tempRoot);
        var dispatcher = new ToolDispatcher(guard);

        Environment.SetEnvironmentVariable(envVarName, pfxPassword);
        try
        {
            // 1. pdf_sign (local PFX + passwordEnv + field)
            var signRes = JsonNode.Parse(dispatcher.Execute("pdf_sign", new JsonObject
            {
                ["input"] = "doc.pdf",
                ["pfx"] = "signer.pfx",
                ["passwordEnv"] = envVarName,
                ["field"] = "CliSig1",
                ["output"] = "signed-cli.pdf"
            }))!.AsObject();
            Assert.Equal("ok", signRes["status"]!.GetValue<string>());
            Assert.Equal("CliSig1", signRes["fieldName"]!.GetValue<string>());
            Assert.True(signRes["usedIncrementalSave"]!.GetValue<bool>());

            // 2. pdf_verify_signatures
            var verifyRes = JsonNode.Parse(dispatcher.Execute("pdf_verify_signatures", new JsonObject
            {
                ["input"] = "signed-cli.pdf"
            }))!.AsObject();
            Assert.True(verifyRes["allValid"]!.GetValue<bool>());
            Assert.Equal(1, verifyRes["validSignatures"]!.GetValue<int>());
            Assert.Equal("CliSig1", verifyRes["signatures"]![0]!["fieldName"]!.GetValue<string>());

            // 3. pdf_sign_prep -> external CMS -> pdf_sign_embed -> pdf_verify_signatures
            var prepRes = JsonNode.Parse(dispatcher.Execute("pdf_sign_prep", new JsonObject
            {
                ["input"] = "doc.pdf",
                ["output"] = "prepared.pdf",
                ["signer"] = "External CLI Signer",
                ["field"] = "ExtCliSig"
            }))!.AsObject();
            Assert.Equal("ok", prepRes["status"]!.GetValue<string>());

            byte[] prepBytes = File.ReadAllBytes(Path.Combine(_tempRoot, "prepared.pdf"));
            var brArr = prepRes["byteRange"]!.AsArray().Select(n => n!.GetValue<long>()).ToArray();
            byte[] signedData = PdfExternalSignature.ExtractSignedBytes(prepBytes, brArr);
            byte[] derSig = PdfLocalSigner.ComputeDetachedCmsSignature(signedData, cert);
            File.WriteAllBytes(Path.Combine(_tempRoot, "detached.p7s"), derSig);

            var embedRes = JsonNode.Parse(dispatcher.Execute("pdf_sign_embed", new JsonObject
            {
                ["input"] = "prepared.pdf",
                ["signature"] = "detached.p7s",
                ["output"] = "embedded.pdf"
            }))!.AsObject();
            Assert.Equal("ok", embedRes["status"]!.GetValue<string>());
            Assert.Equal(prepBytes.Length, embedRes["bytes"]!.GetValue<int>());

            var verifyEmbedRes = JsonNode.Parse(dispatcher.Execute("pdf_verify_signatures", new JsonObject
            {
                ["input"] = "embedded.pdf"
            }))!.AsObject();
            Assert.True(verifyEmbedRes["allValid"]!.GetValue<bool>());

            // 4. SandboxPathGuard blocks path traversal
            Assert.Throws<UnauthorizedAccessException>(() =>
                dispatcher.Execute("pdf_verify_signatures", new JsonObject { ["input"] = "../outside.pdf" }));
            Assert.Throws<UnauthorizedAccessException>(() =>
                dispatcher.Execute("pdf_sign_embed", new JsonObject { ["input"] = "prepared.pdf", ["signature"] = "../outside.p7s", ["output"] = "out.pdf" }));

            // 5. MCP tool_search discovers all new signature tools
            string mcpInput = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"tool_search","arguments":{"query":"sign"}}}""";
            var origIn = Console.In;
            var origOut = Console.Out;
            try
            {
                using var reader = new StringReader(mcpInput);
                using var writer = new StringWriter();
                Console.SetIn(reader);
                Console.SetOut(writer);

                var server = new McpStdioServer(dispatcher, compact: true);
                Assert.Equal(0, server.Run());

                var resp = JsonNode.Parse(writer.ToString().Trim())!.AsObject();
                var matches = JsonNode.Parse(resp["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsArray();
                var names = matches.Select(m => m!["name"]!.GetValue<string>()).ToHashSet();
                Assert.Contains("pdf_sign_prep", names);
                Assert.Contains("pdf_sign_embed", names);
                Assert.Contains("pdf_sign", names);
                Assert.Contains("pdf_verify_signatures", names);
            }
            finally
            {
                Console.SetIn(origIn);
                Console.SetOut(origOut);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVarName, null);
        }
    }
}
