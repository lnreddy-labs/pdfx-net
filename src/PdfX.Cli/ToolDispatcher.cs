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
        new("pdf_fill_forms", "Fill AcroForm fields from key-value pairs and optionally flatten into static page text.", false,
            """{"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"},"values":{"type":"object"},"flatten":{"type":"boolean"}},"required":["input","output","values"]}"""),
        new("pdf_render_layout", "Compile a PdfX DocumentSpec JSON file into a multi-page PDF with auto-paginating tables.", false,
            """{"type":"object","properties":{"specFile":{"type":"string"},"output":{"type":"string"}},"required":["specFile","output"]}"""),
        new("pdf_sign_prep", "Prepare Adobe.PPKLite /ByteRange signature placeholder and compute exact SHA-256 digest for external signing.", false,
            """{"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"},"signer":{"type":"string"},"reason":{"type":"string"}},"required":["input","output","signer"]}"""),
        new("pdf_encrypt", "Encrypt a PDF using Standard AES-128 or RC4-128 security handler.", false,
            """{"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"},"userPassword":{"type":"string"},"ownerPassword":{"type":"string"},"useAes128":{"type":"boolean"}},"required":["input","output","userPassword"]}"""),
        new("pdf_unlock", "Decrypt a password-protected PDF (RC4-40/128, AES-128, AES-256) to an unlocked copy.", false,
            """{"type":"object","properties":{"input":{"type":"string"},"output":{"type":"string"},"password":{"type":"string"}},"required":["input","output"]}""")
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
            "pdf_fill_forms" => RunFillForms(args),
            "pdf_render_layout" => RunRenderLayout(args),
            "pdf_sign_prep" => RunSignPrep(args),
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

        using var doc = PdfDocument.Open(File.ReadAllBytes(input));
        var pkg = PdfExternalSignature.PrepareForExternalSigning(doc, signer, reason);
        WriteAtomic(output, pkg.PreparedPdfBytes);
        return $"{{\"status\":\"ok\",\"sha256DigestHex\":\"{pkg.Sha256DigestHex}\",\"byteRange\":[{string.Join(",", pkg.ByteRange)}]}}";
    }

    private string RunEncrypt(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        string userPwd = GetStr(args, "userPassword");
        string ownerPwd = args["ownerPassword"]?.GetValue<string>() ?? userPwd;
        bool useAes = args["useAes128"]?.GetValue<bool>() ?? true;

        using var doc = PdfDocument.Open(File.ReadAllBytes(input));
        PdfSecurityHandler.EncryptDocument(doc, userPwd, ownerPwd, useAes);
        WriteAtomic(output, doc.ToArray());
        return $"{{\"status\":\"ok\",\"cipher\":\"{(useAes ? "AES-128" : "RC4-128")}\"}}";
    }

    private string RunUnlock(JsonObject args)
    {
        string input = _guard.ResolveSafePath(GetStr(args, "input"));
        string output = _guard.ResolveSafePath(GetStr(args, "output"));
        string pwd = args["password"]?.GetValue<string>() ?? "";

        using var doc = PdfDocument.Open(File.ReadAllBytes(input));
        bool ok = PdfSecurityHandler.TryUnlock(doc, pwd);
        if (!ok) throw new UnauthorizedAccessException("Incorrect PDF password or unsupported encryption.");
        WriteAtomic(output, doc.ToArray());
        return "{\"status\":\"ok\",\"unlocked\":true}";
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
