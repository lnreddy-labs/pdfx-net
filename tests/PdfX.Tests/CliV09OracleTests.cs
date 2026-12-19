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

// Multiple CLI/MCP test classes redirect process-global Console.In/Out/Error around Program.Main and McpStdioServer.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace PdfX.Tests;

public sealed class CliV09OracleTests : IDisposable
{
    private readonly string _tempRoot;

    public CliV09OracleTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pdfx-v09-cli-{Guid.NewGuid():N}");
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
            // Ignore temp cleanup lock races
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args)
    {
        var origOut = Console.Out;
        var origErr = Console.Error;
        try
        {
            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            Console.SetOut(swOut);
            Console.SetError(swErr);
            int code = Program.Main(args);
            return (code, swOut.ToString(), swErr.ToString());
        }
        finally
        {
            Console.SetOut(origOut);
            Console.SetError(origErr);
        }
    }

    private static byte[] CreateRichMultiPagePdf(int pageCount = 12)
    {
        using var doc = PdfDocument.Create();
        doc.SetMetadata(new PdfMetadata
        {
            Title = "PdfX V0.9 Optimize Oracle Specimen",
            Author = "PdfX CLI Suite"
        });

        for (int i = 0; i < pageCount; i++)
        {
            doc.AddBlankPage();
            string ops = $"BT /F1 12 Tf 72 720 Td (Oracle Optimize Page {i + 1} of {pageCount}) Tj ET\n";
            doc.SetPageContentBytes(i, Encoding.Latin1.GetBytes(ops));
        }

        // Add an unreachable orphan object so garbage collection + /ObjStm compaction are both exercised
        var orphan = new PdfDictionary();
        orphan.SetString("OrphanMarker", "UNREACHABLE-OBJECT-TO-GC");
        doc.AddObject(orphan);

        return doc.ToArray(new PdfSaveOptions
        {
            UseObjectStreams = false,
            UseXRefStream = false,
            GarbageCollectUnusedObjects = false
        });
    }

    private static byte[] CreateSamplePdf(string title, string body)
    {
        return DocumentBuilder.Create(d => d
            .Meta(title, "PdfX CLI V0.9 Tests")
            .Heading(title)
            .Paragraph(body))
            .GeneratePdfBytes();
    }

    private static byte[] CreateSelfSignedPfx(string commonName, string password)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            $"CN={commonName}, O=PdfX CLI Tests",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation,
            critical: true));

        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        return cert.Export(X509ContentType.Pfx, password);
    }

    [Fact]
    public void ToolDispatcher_PdfOptimize_CompactsWithObjStmAndEnforcesSandbox()
    {
        var def = Assert.Single(ToolDispatcher.Catalog, t => t.Name == "pdf_optimize");
        Assert.False(def.CoreCompact);

        byte[] inputPdf = CreateRichMultiPagePdf(pageCount: 12);
        File.WriteAllBytes(Path.Combine(_tempRoot, "rich.pdf"), inputPdf);

        var guard = new SandboxPathGuard(_tempRoot);
        var dispatcher = new ToolDispatcher(guard);

        // 1. Default pdf_optimize (UseObjectStreams=true, UseXRefStream=true, GarbageCollect=true)
        var res = JsonNode.Parse(dispatcher.Execute("pdf_optimize", new JsonObject
        {
            ["input"] = "rich.pdf",
            ["output"] = "rich-opt.pdf"
        }))!.AsObject();

        Assert.Equal("ok", res["status"]!.GetValue<string>());
        Assert.Equal(inputPdf.Length, res["inputBytes"]!.GetValue<long>());
        long outBytes = res["outputBytes"]!.GetValue<long>();
        long savedBytes = res["savedBytes"]!.GetValue<long>();
        double savingsPct = res["savingsPercent"]!.GetValue<double>();
        Assert.True(outBytes < inputPdf.Length, $"Expected optimized PDF ({outBytes}) < input ({inputPdf.Length}).");
        Assert.Equal(inputPdf.Length - outBytes, savedBytes);
        Assert.True(savingsPct > 0);
        Assert.True(res["useObjectStreams"]!.GetValue<bool>());
        Assert.True(res["useXRefStream"]!.GetValue<bool>());
        Assert.Equal(12, res["pageCount"]!.GetValue<int>());

        byte[] optRaw = File.ReadAllBytes(Path.Combine(_tempRoot, "rich-opt.pdf"));
        string rawLatin1 = Encoding.Latin1.GetString(optRaw);
        Assert.Contains("/Type /XRef", rawLatin1);
        Assert.Contains("/Type /ObjStm", rawLatin1);
        Assert.DoesNotContain("UNREACHABLE-OBJECT-TO-GC", rawLatin1);

        using (var reopened = PdfDocument.Open(optRaw))
        {
            Assert.False(reopened.WasRepaired, string.Join("; ", reopened.RepairWarnings));
            Assert.Equal(12, reopened.PageCount);
            Assert.Contains("Oracle Optimize Page 1 of 12", reopened.ExtractPageText(0));
            Assert.Contains("Oracle Optimize Page 12 of 12", reopened.ExtractPageText(11));
        }

        // 2. XRef-stream only (useObjectStreams=false, useXRefStream=true)
        var xrefOnlyRes = JsonNode.Parse(dispatcher.Execute("pdf_optimize", new JsonObject
        {
            ["input"] = "rich.pdf",
            ["output"] = "rich-xref.pdf",
            ["useObjectStreams"] = false,
            ["useXRefStream"] = true
        }))!.AsObject();
        Assert.False(xrefOnlyRes["useObjectStreams"]!.GetValue<bool>());
        Assert.True(xrefOnlyRes["useXRefStream"]!.GetValue<bool>());

        string xrefLatin1 = Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(_tempRoot, "rich-xref.pdf")));
        Assert.Contains("/Type /XRef", xrefLatin1);
        Assert.DoesNotContain("/Type /ObjStm", xrefLatin1);

        // 3. Invalid maxObjectsPerObjectStream rejected
        Assert.Throws<ArgumentException>(() => dispatcher.Execute("pdf_optimize", new JsonObject
        {
            ["input"] = "rich.pdf",
            ["output"] = "bad.pdf",
            ["maxObjectsPerObjectStream"] = 0
        }));

        // 4. SandboxPathGuard blocks path traversal on both input and output
        Assert.Throws<UnauthorizedAccessException>(() => dispatcher.Execute("pdf_optimize", new JsonObject
        {
            ["input"] = "../outside.pdf",
            ["output"] = "rich-opt.pdf"
        }));
        Assert.Throws<UnauthorizedAccessException>(() => dispatcher.Execute("pdf_optimize", new JsonObject
        {
            ["input"] = "rich.pdf",
            ["output"] = "../outside.pdf"
        }));
    }

    [Fact]
    public void Cli_OptimizeVerb_CompactsRoundTripsAndRejectsSandboxTraversal()
    {
        byte[] inputPdf = CreateRichMultiPagePdf(pageCount: 10);
        File.WriteAllBytes(Path.Combine(_tempRoot, "source.pdf"), inputPdf);

        // 1. pdfx optimize --objstm --max-objstm 6
        var opt = RunCli("optimize", "source.pdf", "objstm.pdf", "--objstm", "--max-objstm", "6", "--root", _tempRoot);
        Assert.Equal(0, opt.ExitCode);
        Assert.Equal(string.Empty, opt.StdErr);

        var json = JsonNode.Parse(opt.StdOut)!.AsObject();
        Assert.Equal("ok", json["status"]!.GetValue<string>());
        Assert.True(json["useObjectStreams"]!.GetValue<bool>());
        Assert.True(json["useXRefStream"]!.GetValue<bool>());
        Assert.Equal(10, json["pageCount"]!.GetValue<int>());
        Assert.True(json["outputBytes"]!.GetValue<long>() < json["inputBytes"]!.GetValue<long>());

        byte[] optBytes = File.ReadAllBytes(Path.Combine(_tempRoot, "objstm.pdf"));
        string raw = Encoding.Latin1.GetString(optBytes);
        Assert.Contains("/Type /XRef", raw);
        Assert.Contains("/Type /ObjStm", raw);

        var parsed = new PdfParser(optBytes).ParseAll();
        Assert.False(parsed.WasRepaired, string.Join("; ", parsed.RepairWarnings));
        int objStmCount = parsed.Objects.Values.Count(o => o is PdfStream s && s.Dictionary.GetName("Type") == "ObjStm");
        Assert.True(objStmCount >= 2, $"Expected multiple /ObjStm chunks with --max-objstm 6, got {objStmCount}.");

        using (var reopened = PdfDocument.Open(optBytes))
        {
            Assert.False(reopened.WasRepaired);
            Assert.Equal(10, reopened.PageCount);
            Assert.Contains("Oracle Optimize Page 1 of 10", reopened.ExtractPageText(0));
            Assert.Contains("Oracle Optimize Page 10 of 10", reopened.ExtractPageText(9));
        }

        // 2. pdfx optimize --xref-stream (without --objstm)
        var xrefOnly = RunCli("optimize", "source.pdf", "xref-only.pdf", "--xref-stream", "--root", _tempRoot);
        Assert.Equal(0, xrefOnly.ExitCode);
        var xrefJson = JsonNode.Parse(xrefOnly.StdOut)!.AsObject();
        Assert.False(xrefJson["useObjectStreams"]!.GetValue<bool>());
        Assert.True(xrefJson["useXRefStream"]!.GetValue<bool>());

        string xrefRaw = Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(_tempRoot, "xref-only.pdf")));
        Assert.Contains("/Type /XRef", xrefRaw);
        Assert.DoesNotContain("/Type /ObjStm", xrefRaw);

        // 3. Sandbox traversal via CLI must fail with exit code 1 and not write outside --root
        string escapedPath = Path.GetFullPath(Path.Combine(_tempRoot, "..", $"escaped-{Guid.NewGuid():N}.pdf"));
        string escapedRel = Path.GetRelativePath(_tempRoot, escapedPath);
        var escapeRun = RunCli("optimize", "source.pdf", escapedRel, "--objstm", "--root", _tempRoot);
        Assert.Equal(1, escapeRun.ExitCode);
        Assert.Contains("Access denied", escapeRun.StdErr, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(escapedPath));
    }

    [Fact]
    public void Cli_EncryptAndUnlock_Aes256EnvVars_RoundTripUserAndOwnerPasswords()
    {
        const string secretPayload = "AES-256 CLI Env Var Secret Payload 2026";
        byte[] plainPdf = CreateSamplePdf("AES-256 CLI Specimen", secretPayload);
        File.WriteAllBytes(Path.Combine(_tempRoot, "plain.pdf"), plainPdf);

        string userEnv = $"PDFX_USER_PASS_{Guid.NewGuid():N}";
        string ownerEnv = $"PDFX_OWNER_PASS_{Guid.NewGuid():N}";
        string wrongEnv = $"PDFX_WRONG_PASS_{Guid.NewGuid():N}";
        string unsetEnv = $"PDFX_UNSET_PASS_{Guid.NewGuid():N}";

        Environment.SetEnvironmentVariable(userEnv, "user-r6-cli-secret");
        Environment.SetEnvironmentVariable(ownerEnv, "owner-r6-cli-secret");
        Environment.SetEnvironmentVariable(wrongEnv, "definitely-wrong");
        Environment.SetEnvironmentVariable(unsetEnv, null);

        try
        {
            // 1. Encrypt with AES-256 via environment variables
            var enc = RunCli(
                "encrypt", "plain.pdf", "encrypted-r6.pdf",
                "--algorithm", "aes256",
                "--user-pass-env", userEnv,
                "--owner-pass-env", ownerEnv,
                "--root", _tempRoot);
            Assert.Equal(0, enc.ExitCode);
            Assert.Equal(string.Empty, enc.StdErr);

            var encJson = JsonNode.Parse(enc.StdOut)!.AsObject();
            Assert.Equal("ok", encJson["status"]!.GetValue<string>());
            Assert.Equal("AES-256", encJson["cipher"]!.GetValue<string>());
            Assert.Equal(6, encJson["revision"]!.GetValue<int>());
            Assert.True(encJson["encryptMetadata"]!.GetValue<bool>());

            byte[] encBytes = File.ReadAllBytes(Path.Combine(_tempRoot, "encrypted-r6.pdf"));
            Assert.StartsWith("%PDF-2.0", Encoding.ASCII.GetString(encBytes, 0, 8));
            Assert.DoesNotContain(secretPayload, Encoding.Latin1.GetString(encBytes));

            using (var locked = PdfDocument.Open(encBytes))
            {
                var sec = PdfSecurityHandler.InspectSecurity(locked);
                Assert.True(sec.IsEncrypted);
                Assert.Equal(5, sec.Version);
                Assert.Equal(6, sec.Revision);
                Assert.Equal("AES-256", sec.CipherName);
                Assert.True(sec.EncryptMetadata);
            }

            // 2. Unlock via --password-env using USER password
            var unlockUser = RunCli(
                "unlock", "encrypted-r6.pdf", "unlocked-user.pdf",
                "--password-env", userEnv,
                "--root", _tempRoot);
            Assert.Equal(0, unlockUser.ExitCode);
            Assert.True(JsonNode.Parse(unlockUser.StdOut)!["unlocked"]!.GetValue<bool>());

            using (var userDoc = PdfDocument.Open(File.ReadAllBytes(Path.Combine(_tempRoot, "unlocked-user.pdf"))))
            {
                Assert.False(PdfSecurityHandler.InspectSecurity(userDoc).IsEncrypted);
                Assert.Contains(secretPayload, userDoc.ExtractText());
            }

            // 3. Unlock via --password-env using OWNER password
            var unlockOwner = RunCli(
                "unlock", "encrypted-r6.pdf", "unlocked-owner.pdf",
                "--password-env", ownerEnv,
                "--root", _tempRoot);
            Assert.Equal(0, unlockOwner.ExitCode);
            Assert.True(JsonNode.Parse(unlockOwner.StdOut)!["unlocked"]!.GetValue<bool>());

            using (var ownerDoc = PdfDocument.Open(File.ReadAllBytes(Path.Combine(_tempRoot, "unlocked-owner.pdf"))))
            {
                Assert.False(PdfSecurityHandler.InspectSecurity(ownerDoc).IsEncrypted);
                Assert.Contains(secretPayload, ownerDoc.ExtractText());
            }

            // 4. Wrong password via --password-env fails cleanly
            var unlockWrong = RunCli(
                "unlock", "encrypted-r6.pdf", "unlocked-wrong.pdf",
                "--password-env", wrongEnv,
                "--root", _tempRoot);
            Assert.Equal(1, unlockWrong.ExitCode);
            Assert.False(File.Exists(Path.Combine(_tempRoot, "unlocked-wrong.pdf")));

            // 5. Unset env var fails cleanly instead of encrypting with empty password
            var unsetRun = RunCli(
                "encrypt", "plain.pdf", "should-not-exist.pdf",
                "--algorithm", "aes256",
                "--user-pass-env", unsetEnv,
                "--root", _tempRoot);
            Assert.Equal(1, unsetRun.ExitCode);
            Assert.False(File.Exists(Path.Combine(_tempRoot, "should-not-exist.pdf")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(userEnv, null);
            Environment.SetEnvironmentVariable(ownerEnv, null);
            Environment.SetEnvironmentVariable(wrongEnv, null);
            Environment.SetEnvironmentVariable(unsetEnv, null);
        }
    }

    [Fact]
    public void Cli_Encrypt_NoEncryptMetadataFlag_PreservesReadableXmpWhileEncryptingContent()
    {
        const string xmpXml = "<?xpacket begin=\"\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?><x:xmpmeta><dc:title>CLI Cleartext XMP Marker</dc:title></x:xmpmeta><?xpacket end=\"w\"?>";
        const string secretBody = "Encrypted Body Under Cleartext XMP";

        using (var doc = PdfDocument.Open(CreateSamplePdf("XMP Cleartext CLI Test", secretBody)))
        {
            var metaStream = new PdfStream(new PdfDictionary(), Encoding.UTF8.GetBytes(xmpXml));
            metaStream.Dictionary.SetName("Type", "Metadata");
            metaStream.Dictionary.SetName("Subtype", "XML");
            metaStream.Dictionary.SetInt("Length", metaStream.RawBytes.Length);
            doc.Catalog!["Metadata"] = doc.AddObject(metaStream);
            File.WriteAllBytes(Path.Combine(_tempRoot, "with-xmp.pdf"), doc.ToArray());
        }

        var enc = RunCli(
            "encrypt", "with-xmp.pdf", "enc-no-meta.pdf",
            "--algorithm", "aes256",
            "--user-pass", "direct-user-pass",
            "--owner-pass", "direct-owner-pass",
            "--no-encrypt-metadata",
            "--root", _tempRoot);
        Assert.Equal(0, enc.ExitCode);
        Assert.Equal(string.Empty, enc.StdErr);

        var encJson = JsonNode.Parse(enc.StdOut)!.AsObject();
        Assert.Equal("AES-256", encJson["cipher"]!.GetValue<string>());
        Assert.Equal(6, encJson["revision"]!.GetValue<int>());
        Assert.False(encJson["encryptMetadata"]!.GetValue<bool>());

        byte[] encBytes = File.ReadAllBytes(Path.Combine(_tempRoot, "enc-no-meta.pdf"));
        string rawLatin1 = Encoding.Latin1.GetString(encBytes);
        Assert.Contains("CLI Cleartext XMP Marker", rawLatin1);
        Assert.DoesNotContain(secretBody, rawLatin1);

        using (var locked = PdfDocument.Open(encBytes))
        {
            var sec = PdfSecurityHandler.InspectSecurity(locked);
            Assert.True(sec.IsEncrypted);
            Assert.Equal(6, sec.Revision);
            Assert.False(sec.EncryptMetadata);

            var lockedMeta = (PdfStream)locked.Resolve(locked.Catalog!["Metadata"])!;
            Assert.Contains("CLI Cleartext XMP Marker", Encoding.UTF8.GetString(lockedMeta.GetDecodedBytes()));
        }

        // Unlock with direct --password flag recovers content stream
        var unlock = RunCli(
            "unlock", "enc-no-meta.pdf", "unlocked-no-meta.pdf",
            "--password", "direct-user-pass",
            "--root", _tempRoot);
        Assert.Equal(0, unlock.ExitCode);

        using var unlocked = PdfDocument.Open(File.ReadAllBytes(Path.Combine(_tempRoot, "unlocked-no-meta.pdf")));
        Assert.Contains(secretBody, unlocked.ExtractText());
    }

    [Fact]
    public void Cli_HelpDocumentsV09Flags_AndSignCadesVerifiesPadesBB()
    {
        var help = RunCli("--help");
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("pdfx optimize ", help.StdOut);
        Assert.Contains("--objstm", help.StdOut);
        Assert.Contains("--xref-stream", help.StdOut);
        Assert.Contains("--user-pass-env", help.StdOut);
        Assert.Contains("--owner-pass-env", help.StdOut);
        Assert.Contains("--no-encrypt-metadata", help.StdOut);
        Assert.Contains("--password-env", help.StdOut);

        byte[] plainPdf = CreateSamplePdf("CAdES CLI Oracle", "Signed via CLI with ETSI.CAdES.detached.");
        File.WriteAllBytes(Path.Combine(_tempRoot, "sign-in.pdf"), plainPdf);

        string pfxEnv = $"PDFX_PFX_PASS_{Guid.NewGuid():N}";
        const string pfxPass = "cades-cli-pass";
        File.WriteAllBytes(Path.Combine(_tempRoot, "test.pfx"), CreateSelfSignedPfx("CLI CAdES Signer", pfxPass));
        Environment.SetEnvironmentVariable(pfxEnv, pfxPass);

        try
        {
            var sign = RunCli(
                "sign", "sign-in.pdf", "signed-cades.pdf",
                "--pfx", "test.pfx",
                "--password-env", pfxEnv,
                "--sub-filter", "ETSI.CAdES.detached",
                "--root", _tempRoot);
            Assert.Equal(0, sign.ExitCode);
            var signJson = JsonNode.Parse(sign.StdOut)!.AsObject();
            Assert.Equal("ETSI.CAdES.detached", signJson["subFilter"]!.GetValue<string>());

            var verify = RunCli("verify-signatures", "signed-cades.pdf", "--root", _tempRoot);
            Assert.Equal(0, verify.ExitCode);
            var verifyJson = JsonNode.Parse(verify.StdOut)!.AsObject();
            Assert.True(verifyJson["allValid"]!.GetValue<bool>());
            Assert.Equal("PAdES-B-B", verifyJson["signatures"]![0]!["padesLevel"]!.GetValue<string>());
        }
        finally
        {
            Environment.SetEnvironmentVariable(pfxEnv, null);
        }
    }

    [Fact]
    public void CiWorkflow_ContainsAllV09QpdfOracleChecks()
    {
        string workflowPath = LocateRepoFile(".github", "workflows", "ci-publish.yml");
        string yaml = File.ReadAllText(workflowPath, Encoding.UTF8);

        // Basic YAML sanity: no leading tab indentation and expected job/step anchors
        foreach (string line in yaml.Split('\n'))
            Assert.False(line.StartsWith('\t'), $"Workflow YAML must not use tabs for indentation: {line}");

        Assert.Contains("build-and-verify:", yaml);
        Assert.Contains("Build CLI & Run qpdf --check Smoke Verification", yaml);

        // Existing smoke checks preserved
        Assert.Contains("compose spec.json generated.pdf --root artifacts/qpdf-smoke", yaml);
        Assert.Contains("stamp generated.pdf incremental.pdf --watermark VERIFIED --root artifacts/qpdf-smoke", yaml);
        Assert.Contains("redact generated.pdf redacted.pdf", yaml);
        Assert.Contains("audit-redactions redacted.pdf --root artifacts/qpdf-smoke", yaml);
        Assert.Contains("qpdf --check artifacts/qpdf-smoke/generated.pdf", yaml);
        Assert.Contains("qpdf --check artifacts/qpdf-smoke/incremental.pdf", yaml);
        Assert.Contains("qpdf --check artifacts/qpdf-smoke/redacted.pdf", yaml);

        // 1. Compressed /ObjStm + /Type /XRef oracle
        Assert.Contains("optimize generated.pdf objstm.pdf --objstm --root artifacts/qpdf-smoke", yaml);
        Assert.Contains("qpdf --check artifacts/qpdf-smoke/objstm.pdf", yaml);
        Assert.Contains("/Type /XRef", yaml);
        Assert.Contains("/ObjStm", yaml);

        // 2. AES-256 Revision 6 oracle (both user and owner password checks + unlock)
        Assert.Contains("PDFX_TEST_USER_PASS:", yaml);
        Assert.Contains("PDFX_TEST_OWNER_PASS:", yaml);
        Assert.Contains("encrypt generated.pdf encrypted-aes256.pdf --algorithm aes256 --user-pass-env PDFX_TEST_USER_PASS --owner-pass-env PDFX_TEST_OWNER_PASS --root artifacts/qpdf-smoke", yaml);
        Assert.Contains("qpdf --password=\"${PDFX_TEST_USER_PASS}\" --check artifacts/qpdf-smoke/encrypted-aes256.pdf", yaml);
        Assert.Contains("qpdf --password=\"${PDFX_TEST_OWNER_PASS}\" --check artifacts/qpdf-smoke/encrypted-aes256.pdf", yaml);
        Assert.Contains("unlock encrypted-aes256.pdf unlocked-aes256.pdf --password-env PDFX_TEST_USER_PASS --root artifacts/qpdf-smoke", yaml);
        Assert.Contains("qpdf --check artifacts/qpdf-smoke/unlocked-aes256.pdf", yaml);

        // 3. Digital Signature (CAdES / PAdES-B-B) oracle
        Assert.Contains("PDFX_TEST_PFX_PASS:", yaml);
        Assert.Contains("openssl req -x509", yaml);
        Assert.Contains("openssl pkcs12 -export", yaml);
        Assert.Contains("sign generated.pdf signed.pdf", yaml);
        Assert.Contains("--password-env PDFX_TEST_PFX_PASS", yaml);
        Assert.Contains("verify-signatures signed.pdf --root artifacts/qpdf-smoke", yaml);
        Assert.Contains("qpdf --check artifacts/qpdf-smoke/signed.pdf", yaml);
    }

    private static string LocateRepoFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine([dir.FullName, .. relativeParts]);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate '{Path.Combine(relativeParts)}' from '{AppContext.BaseDirectory}'.");
    }
}
