using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.Forms;
using PdfX.Core.IO;
using PdfX.Core.Redaction;
using PdfX.Core.Security;
using PdfX.Layout.Engine;

namespace PdfX.Cli;

public sealed record ToolDefinition(string Name, string Description, bool CoreCompact, string InputSchemaJson);

public sealed class ToolDispatcher
{
    private readonly SandboxPathGuard _guard;

    public ToolDispatcher(SandboxPathGuard guard) => _guard = guard;

    public static IReadOnlyList<ToolDefinition> Catalog { get; } =
    [
        new("pdf_inspect", "Inspect PDF version, pages, security/permissions, font embedding, bookmarks, layers, attachments, and AcroForm fields.", true,
            """{"type":"object","properties":{"input":{"type":"string"}},"required":["input"]}"""),
        new("pdf_audit_redactions", "Scan a PDF for fake redactions (opaque dark rectangles covering surviving text bytes).", true,
            """{"type":"object","properties":{"input":{"type":"string"}},"required":["input"]}"""),
        new("pdf_redact", "Permanently excise text matching regex patterns from PDF content streams and optionally scrub metadata.", true,
            """{"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"},"patterns":{"type":"array","items":{"type":"string"}},"scrubMetadata":{"type":"boolean"}},"required":["input","output","patterns"]}"""),
        new("pdf_merge", "Losslessly merge multiple PDFs while preserving nested bookmarks, links, AcroForm fields, OCG layers, and attachments.", false,
            """{"type":"object","properties":{"inputs":{"type":"array","items":{"type":"string"}},"output":{"type":"string"}},"required":["inputs","output"]}"""),
        new("pdf_stamp", "Apply watermark, header/footer, or Bates stamp with optional byte-preserving incremental save.", false,
            """{"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"},"watermark":{"type":"string"},"batesPrefix":{"type":"string"},"incremental":{"type":"boolean"}},"required":["input","output"]}"""),
        new("pdf_optimize", "Optimize and compact a PDF using PDF 1.5+ compressed object streams (/ObjStm), cross-reference streams (/Type /XRef), and unreachable object garbage collection.", false,
            """{"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"},"useObjectStreams":{"type":"boolean"},"useXRefStream":{"type":"boolean"},"maxObjectsPerObjectStream":{"type":"integer","minimum":1},"garbageCollect":{"type":"boolean"}},"required":["input","output"]}"""),
        new("pdf_fill_forms", "Fill AcroForm fields from key-value pairs and optionally flatten into static page text.", false,
            """{"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"},"values":{"type":"object"},"flatten":{"type":"boolean"}},"required":["input","output","values"]}"""),
        new("pdf_render_layout", "Compile a PdfX DocumentSpec JSON file into a multi-page PDF with auto-paginating tables.", false,
            """{"type":"object","properties":{"specFile":{"type":"string"},"output":{"type":"string"}},"required":["specFile","output"]}"""),
        new("pdf_sign_prep", "Prepare Adobe.PPKLite /ByteRange signature placeholder and compute exact SHA-256 digest for external signing.", false,
            """{"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"},"signer":{"type":"string"},"reason":{"type":"string"},"field":{"type":"string"},"subFilter":{"type":"string"},"incremental":{"type":"boolean"}},"required":["input","output","signer"]}"""),
        new("pdf_sign_embed", "Embed a DER-encoded CMS/PKCS#7 detached signature into a prepared PDF /Contents placeholder without shifting bytes.", false,
            """{"type":"object","properties":{"input":{"type":"string"},"signature":{"type":"string"},"output":{"type":"string"}},"required":["input","signature","output"]}"""),
        new("pdf_sign", "Sign a PDF locally using a PKCS#12 (.pfx/.p12) certificate as an incremental update (adbe.pkcs7.detached or ETSI.CAdES.detached).", false,
            """{"type":"object","properties":{"input":{"type":"string"},"pfx":{"type":"string"},"passwordEnv":{"type":"string"},"field":{"type":"string"},"output":{"type":"string"},"signer":{"type":"string"},"reason":{"type":"string"},"location":{"type":"string"},"subFilter":{"type":"string"},"incremental":{"type":"boolean"}},"required":["input","pfx","output"]}"""),
        new("pdf_verify_signatures", "Verify all PDF digital signatures including RFC 3161 timestamps, /DocTimeStamp, /DSS LTV store, PAdES level (B-B/B-T/B-LT/B-LTA), cert details, and post-signing modifications.", false,
            """{"type":"object","properties":{"input":{"type":"string"}},"required":["input"]}"""),
        new("pdf_encrypt", "Encrypt a PDF using Standard AES-256 (ISO 32000-2 R=6), AES-128 (R=4), or RC4-128 (R=3) security handler.", false,
            """{"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"},"userPassword":{"type":"string"},"ownerPassword":{"type":"string"},"userPasswordEnv":{"type":"string"},"ownerPasswordEnv":{"type":"string"},"algorithm":{"type":"string","enum":["aes256","aes128","rc4"]},"encryptMetadata":{"type":"boolean"},"useAes128":{"type":"boolean"}},"required":["input","output"]}"""),
        new("pdf_unlock", "Decrypt a password-protected PDF (RC4-40/128, AES-128, AES-256) to an unlocked copy.", false,
            """{"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"},"password":{"type":"string"},"passwordEnv":{"type":"string"}},"required":["input","output"]}""")
    ];

    public string Execute(string toolName, JsonObject args)
    {
        return toolName switch
        {
            "pdf_inspect" => RunInspect(args),
            "pdf_audit_redactions" => RunAuditRedactions(args),
            "pdf_redact" => RunRedact(args),
            "pdf_merge" => RunMerge(args),
            "pdf_stamp" => RunStamp(args),
            "pdf_optimize" => RunOptimize(args),
            "pdf_fill_forms" => RunFillForms(args),
            "pdf_render_layout" => RunRenderLayout(args),
            "pdf_sign_prep" => RunSignPrep(args),
            "pdf_sign_embed" => RunSignEmbed(args),
            "pdf_sign" => RunSign(args),
            "pdf_verify_signatures" => RunVerifySignatures(args),
            "pdf_encrypt" => RunEncrypt(args),
            "pdf_unlock" => RunUnlock(args),
            _ => throw new ArgumentException($"Unknown tool '{toolName}'.")
        };
    }

    private string RunInspect(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        byte[] bytes = File.ReadAllBytes(input);
        using var doc = PdfDocument.Open(bytes);
        var res = new CliInspectResult
        {
            File = Path.GetFileName(input),
            Version = doc.Version,
            PageCount = doc.PageCount,
            ObjectCount = doc.Objects.Count,
            ByteLength = bytes.Length,
            CanIncrementalSave = doc.CanIncrementalSave,
            Metadata = doc.GetMetadata(),
            Security = PdfSecurityHandler.InspectSecurity(doc),
            Fonts = PdfFontAuditor.AuditFonts(doc),
            Bookmarks = doc.ListBookmarkTitles(),
            Layers = doc.ListLayerNames(),
            Attachments = doc.ListAttachmentNames(),
            FormFields = PdfAcroForm.ListFields(doc)
        };
        return JsonSerializer.Serialize(res, CliJsonContext.Default.CliInspectResult);
    }

    private string RunAuditRedactions(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        using var doc = PdfDocument.Open(File.ReadAllBytes(input));
        var report = PdfRedactor.AuditFakeRedactions(doc);
        return JsonSerializer.Serialize(report, CliJsonContext.Default.FakeRedactionAuditReport);
    }

    private string RunRedact(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        var patterns = GetStrList(args, "patterns");
        bool scrub = args["scrubMetadata"]?.GetValue<bool>() ?? true;

        using var doc = PdfDocument.Open(File.ReadAllBytes(input));
        var report = PdfRedactor.Redact(doc, new RedactionOptions { Patterns = patterns, ScrubMetadata = scrub });
        WriteAtomic(output, doc.ToArray());
        return JsonSerializer.Serialize(report, CliJsonContext.Default.RedactionReport);
    }

    private string RunMerge(JsonObject args)
    {
        var inputPaths = GetStrList(args, "inputs").Select(_guard.ResolveSafePath).ToList();
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        var docs = inputPaths.Select(p => PdfDocument.Open(File.ReadAllBytes(p))).ToList();
        try
        {
            using var merged = PdfPageOperations.Merge(docs, new MergeOptions
            {
                DocumentNames = inputPaths.Select(p => Path.GetFileNameWithoutExtension(p)).ToList()
            });
            byte[] outBytes = merged.ToArray();
            WriteAtomic(output, outBytes);
            return $"{{\"status\":\"ok\",\"mergedFiles\":{docs.Count},\"pages\":{merged.PageCount},\"bytes\":{outBytes.Length}}}";
        }
        finally
        {
            foreach (var d in docs) d.Dispose();
        }
    }

    private string RunStamp(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        bool incremental = args["incremental"]?.GetValue<bool>() ?? true;

        using var doc = PdfDocument.Open(File.ReadAllBytes(input));
        PdfPageOperations.ApplyStamp(doc, new StampOptions
        {
            WatermarkText = args["watermark"]?.GetValue<string>(),
            BatesPrefix = args["batesPrefix"]?.GetValue<string>(),
            HeaderText = args["header"]?.GetValue<string>()
        });

        var save = doc.SaveDetailed(new PdfSaveOptions { Incremental = incremental });
        WriteAtomic(output, save.Bytes);
        return $"{{\"status\":\"ok\",\"usedIncrementalSave\":{save.UsedIncrementalSave.ToString().ToLowerInvariant()},\"preservedOriginalBytes\":{save.PreservedOriginalBytes},\"appendedBytes\":{save.AppendedBytes}}}";
    }

    private string RunOptimize(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        bool useObjectStreams = args["useObjectStreams"]?.GetValue<bool>() ?? true;
        bool useXRefStream = (args["useXRefStream"]?.GetValue<bool>() ?? true) || useObjectStreams;
        int maxObjectsPerObjectStream = args["maxObjectsPerObjectStream"]?.GetValue<int>() ?? 100;
        if (maxObjectsPerObjectStream < 1)
            throw new ArgumentException("Argument 'maxObjectsPerObjectStream' must be >= 1.");
        bool garbageCollect = args["garbageCollect"]?.GetValue<bool>() ?? true;

        byte[] inputBytes = File.ReadAllBytes(input);
        using var doc = PdfDocument.Open(inputBytes);
        byte[] outputBytes = doc.ToArray(new PdfSaveOptions
        {
            Version = string.IsNullOrWhiteSpace(doc.Version) ? "1.7" : doc.Version,
            UseObjectStreams = useObjectStreams,
            UseXRefStream = useXRefStream,
            MaxObjectsPerObjectStream = maxObjectsPerObjectStream,
            GarbageCollectUnusedObjects = garbageCollect
        });
        WriteAtomic(output, outputBytes);

        long inLen = inputBytes.Length;
        long outLen = outputBytes.Length;
        long saved = inLen - outLen;
        double savingsPct = inLen > 0 ? Math.Round((double)saved / inLen * 100.0, 2) : 0.0;
        return FormattableString.Invariant(
            $"{{\"status\":\"ok\",\"inputBytes\":{inLen},\"outputBytes\":{outLen},\"savedBytes\":{saved},\"savingsPercent\":{savingsPct:0.##},\"useObjectStreams\":{useObjectStreams.ToString().ToLowerInvariant()},\"useXRefStream\":{useXRefStream.ToString().ToLowerInvariant()},\"pageCount\":{doc.PageCount}}}");
    }

    private string RunFillForms(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        bool flatten = args["flatten"]?.GetValue<bool>() ?? false;
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (args["values"] is JsonObject vals)
        {
            foreach (var kv in vals)
                dict[kv.Key] = kv.Value?.ToString() ?? "";
        }

        using var doc = PdfDocument.Open(File.ReadAllBytes(input));
        int count = PdfAcroForm.FillFields(doc, dict, flatten);
        WriteAtomic(output, doc.ToArray());
        return $"{{\"status\":\"ok\",\"fieldsUpdated\":{count},\"flattened\":{flatten.ToString().ToLowerInvariant()}}}";
    }

    private string RunRenderLayout(JsonObject args)
    {
        string specPath = _guard.ResolveSafePath(GetStr(args, "specFile"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        using var doc = LayoutEngine.RenderJson(File.ReadAllText(specPath));
        byte[] bytes = doc.ToArray();
        WriteAtomic(output, bytes);
        return $"{{\"status\":\"ok\",\"pages\":{doc.PageCount},\"bytes\":{bytes.Length}}}";
    }

    private string RunSignPrep(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        string signer = GetStr(args, "signer");
        string reason = args["reason"]?.GetValue<string>() ?? "Signed via PdfX.Cli";
        string? field = args["field"]?.GetValue<string>();
        string subFilter = args["subFilter"]?.GetValue<string>() ?? "adbe.pkcs7.detached";
        bool incremental = args["incremental"]?.GetValue<bool>() ?? true;

        using var doc = PdfDocument.Open(File.ReadAllBytes(input));
        var pkg = PdfExternalSignature.PrepareForExternalSigning(doc, new PdfSignaturePrepareOptions
        {
            SignerName = signer,
            Reason = reason,
            FieldName = field,
            SubFilter = subFilter,
            Incremental = incremental
        });
        WriteAtomic(output, pkg.PreparedPdfBytes);
        return $"{{\"status\":\"ok\",\"fieldName\":{JsonSerializer.Serialize(pkg.FieldName, CliJsonContext.Default.String)},\"usedIncrementalSave\":{pkg.UsedIncrementalSave.ToString().ToLowerInvariant()},\"sha256DigestHex\":\"{pkg.Sha256DigestHex}\",\"byteRange\":[{string.Join(",", pkg.ByteRange)}]}}";
    }

    private string RunSignEmbed(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        string signaturePath = _guard.ResolveSafePath(GetStr(args, "signature"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));

        byte[] preparedBytes = File.ReadAllBytes(input);
        byte[] derSignature = ReadCmsSignatureBytes(signaturePath);
        byte[] signedBytes = PdfExternalSignature.EmbedDetachedCmsSignature(preparedBytes, derSignature);
        WriteAtomic(output, signedBytes);
        return $"{{\"status\":\"ok\",\"bytes\":{signedBytes.Length},\"embeddedSignatureBytes\":{derSignature.Length}}}";
    }

    private string RunSign(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        string pfxPath = _guard.ResolveSafePath(GetStr(args, "pfx"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        string? passwordEnv = args["passwordEnv"]?.GetValue<string>();
        string? field = args["field"]?.GetValue<string>();
        string? signer = args["signer"]?.GetValue<string>();
        string reason = args["reason"]?.GetValue<string>() ?? "Digitally signed via PdfX";
        string location = args["location"]?.GetValue<string>() ?? "Local Signer";
        string subFilter = args["subFilter"]?.GetValue<string>() ?? "adbe.pkcs7.detached";
        bool incremental = args["incremental"]?.GetValue<bool>() ?? true;

        string? password = string.IsNullOrWhiteSpace(passwordEnv)
            ? null
            : Environment.GetEnvironmentVariable(passwordEnv);

        using var cert = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password, X509KeyStorageFlags.EphemeralKeySet);
        using var doc = PdfDocument.Open(File.ReadAllBytes(input));

        var result = PdfLocalSigner.SignDocument(doc, cert, new PdfSignaturePrepareOptions
        {
            SignerName = signer ?? "",
            Reason = reason,
            Location = location,
            FieldName = field,
            SubFilter = subFilter,
            Incremental = incremental
        });

        WriteAtomic(output, result.SignedPdfBytes);
        return $"{{\"status\":\"ok\",\"fieldName\":{JsonSerializer.Serialize(result.FieldName, CliJsonContext.Default.String)},\"subFilter\":{JsonSerializer.Serialize(result.SubFilter, CliJsonContext.Default.String)},\"usedIncrementalSave\":{result.UsedIncrementalSave.ToString().ToLowerInvariant()},\"sha256DigestHex\":\"{result.Sha256DigestHex}\",\"byteRange\":[{string.Join(",", result.ByteRange)}],\"cmsSignatureLength\":{result.CmsSignatureLength},\"bytes\":{result.SignedPdfBytes.Length}}}";
    }

    private string RunVerifySignatures(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        byte[] bytes = File.ReadAllBytes(input);
        var report = PdfSignatureVerifier.Verify(bytes);
        return JsonSerializer.Serialize(report, CliJsonContext.Default.PdfSignatureVerificationReport);
    }

    private static byte[] ReadCmsSignatureBytes(string signaturePath)
    {
        byte[] raw = File.ReadAllBytes(signaturePath);
        if (raw.Length >= 11 && raw.AsSpan(0, 11).SequenceEqual("-----BEGIN "u8))
        {
            string pem = Encoding.ASCII.GetString(raw);
            var sb = new StringBuilder();
            foreach (string line in pem.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("-----", StringComparison.Ordinal))
                    continue;
                sb.Append(trimmed);
            }
            return Convert.FromBase64String(sb.ToString());
        }
        return raw;
    }

    private string RunEncrypt(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        string userPwd = ResolveSecret(args, "userPassword", "userPasswordEnv")
            ?? throw new ArgumentException("Missing required argument 'userPassword' or 'userPasswordEnv'.");
        string ownerPwd = ResolveSecret(args, "ownerPassword", "ownerPasswordEnv") ?? userPwd;
        bool encryptMetadata = args["encryptMetadata"]?.GetValue<bool>() ?? true;

        PdfEncryptionAlgorithm algo;
        string? algoStr = args["algorithm"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(algoStr))
        {
            algo = algoStr.Trim().ToLowerInvariant() switch
            {
                "aes256" or "aes-256" or "aes_256" => PdfEncryptionAlgorithm.Aes256,
                "aes128" or "aes-128" or "aes_128" => PdfEncryptionAlgorithm.Aes128,
                "rc4" or "rc4-128" or "rc4_128" => PdfEncryptionAlgorithm.Rc4_128,
                _ => throw new ArgumentException($"Unsupported encryption algorithm '{algoStr}'. Expected 'aes256', 'aes128', or 'rc4'.")
            };
        }
        else
        {
            bool useAes = args["useAes128"]?.GetValue<bool>() ?? true;
            algo = useAes ? PdfEncryptionAlgorithm.Aes128 : PdfEncryptionAlgorithm.Rc4_128;
        }

        using var doc = PdfDocument.Open(File.ReadAllBytes(input));
        PdfSecurityHandler.EncryptDocument(doc, userPwd, ownerPwd, algo, encryptMetadata: encryptMetadata);
        WriteAtomic(output, doc.ToArray(new PdfSaveOptions { Version = doc.Version }));

        string cipherName = algo switch
        {
            PdfEncryptionAlgorithm.Aes256 => "AES-256",
            PdfEncryptionAlgorithm.Aes128 => "AES-128",
            _ => "RC4-128"
        };
        int revision = algo switch
        {
            PdfEncryptionAlgorithm.Aes256 => 6,
            PdfEncryptionAlgorithm.Aes128 => 4,
            _ => 3
        };
        return $"{{\"status\":\"ok\",\"cipher\":\"{cipherName}\",\"revision\":{revision},\"encryptMetadata\":{encryptMetadata.ToString().ToLowerInvariant()}}}";
    }

    private string RunUnlock(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        string pwd = ResolveSecret(args, "password", "passwordEnv") ?? "";

        using var doc = PdfDocument.Open(File.ReadAllBytes(input));
        bool ok = PdfSecurityHandler.TryUnlock(doc, pwd);
        if (!ok) throw new UnauthorizedAccessException("Incorrect PDF password or unsupported encryption.");
        WriteAtomic(output, doc.ToArray());
        return "{\"status\":\"ok\",\"unlocked\":true}";
    }

    private static string? ResolveSecret(JsonObject obj, string directKey, string envKey)
    {
        string? envVar = obj[envKey]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(envVar))
        {
            return Environment.GetEnvironmentVariable(envVar)
                ?? throw new ArgumentException($"Environment variable '{envVar}' (specified via '{envKey}') is not set.");
        }
        return obj[directKey]?.GetValue<string>();
    }

    private static void WriteAtomic(string destinationPath, byte[] bytes)
    {
        string dir = Path.GetDirectoryName(destinationPath) ?? ".";
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, destinationPath, overwrite: true);
    }

    private static string GetStr(JsonObject obj, string key) =>
        obj[key]?.GetValue<string>() ?? throw new ArgumentException($"Missing required argument '{key}'.");

    private static List<string> GetStrList(JsonObject obj, string key)
    {
        var list = new List<string>();
        if (obj[key] is JsonArray arr)
        {
            foreach (var item in arr)
                if (item is not null) list.Add(item.GetValue<string>());
        }
        return list;
    }
}
