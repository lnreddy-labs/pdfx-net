using System.Text;
using System.Text.Json.Nodes;
using PdfX.Cli;
using PdfX.Core.Document;
using PdfX.Core.Forms;
using Xunit;

namespace PdfX.Tests;

public sealed class CliAndMcpEndToEndTests : IDisposable
{
    private readonly string _tempRoot;

    public CliAndMcpEndToEndTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pdfx-e2e-{Guid.NewGuid():N}");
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
            // Ignore cleanup lock races in temp directory
        }
    }

    [Fact]
    public void ToolDispatcher_EndToEndPipeline_AllTenToolsSucceed()
    {
        var guard = new SandboxPathGuard(_tempRoot);
        var dispatcher = new ToolDispatcher(guard);

        // 1. pdf_render_layout
        string specJson = """
        {
          "title": "CLI E2E Pipeline Specimen",
          "author": "Automated Suite",
          "blocks": [
            { "type": "heading", "text": "Pipeline Verification" },
            { "type": "paragraph", "text": "Taxpayer SSN: 123-45-6789" },
            { "type": "paragraph", "text": "Public Line: Active" }
          ]
        }
        """;
        File.WriteAllText(Path.Combine(_tempRoot, "spec.json"), specJson, Encoding.UTF8);

        var renderRes = JsonNode.Parse(dispatcher.Execute("pdf_render_layout", new JsonObject
        {
            ["specFile"] = "spec.json",
            ["output"] = "generated.pdf"
        }))!.AsObject();
        Assert.Equal("ok", renderRes["status"]!.GetValue<string>());
        Assert.Equal(1, renderRes["pages"]!.GetValue<int>());

        // 2. pdf_inspect
        var inspectRes = JsonNode.Parse(dispatcher.Execute("pdf_inspect", new JsonObject
        {
            ["input"] = "generated.pdf"
        }))!.AsObject();
        Assert.Equal("1.7", inspectRes["version"]!.GetValue<string>());
        Assert.True(inspectRes["canIncrementalSave"]!.GetValue<bool>());

        // 3. pdf_stamp (byte-preserving incremental save)
        var stampRes = JsonNode.Parse(dispatcher.Execute("pdf_stamp", new JsonObject
        {
            ["input"] = "generated.pdf",
            ["output"] = "stamped.pdf",
            ["watermark"] = "VERIFIED",
            ["batesPrefix"] = "E2E-",
            ["incremental"] = true
        }))!.AsObject();
        Assert.True(stampRes["usedIncrementalSave"]!.GetValue<bool>());
        Assert.True(stampRes["appendedBytes"]!.GetValue<int>() > 0);

        byte[] origBytes = File.ReadAllBytes(Path.Combine(_tempRoot, "generated.pdf"));
        byte[] stampedBytes = File.ReadAllBytes(Path.Combine(_tempRoot, "stamped.pdf"));
        Assert.True(stampedBytes.AsSpan(0, origBytes.Length).SequenceEqual(origBytes));

        // 4. pdf_redact + 5. pdf_audit_redactions
        var redactRes = JsonNode.Parse(dispatcher.Execute("pdf_redact", new JsonObject
        {
            ["input"] = "generated.pdf",
            ["output"] = "redacted.pdf",
            ["patterns"] = new JsonArray((JsonNode?)JsonValue.Create(@"\b\d{3}-\d{2}-\d{4}\b")),
            ["scrubMetadata"] = true
        }))!.AsObject();
        Assert.Equal(1, redactRes["textRunsRemoved"]!.GetValue<int>());

        var auditRes = JsonNode.Parse(dispatcher.Execute("pdf_audit_redactions", new JsonObject
        {
            ["input"] = "redacted.pdf"
        }))!.AsObject();
        Assert.False(auditRes["hasVulnerabilities"]!.GetValue<bool>());

        // 6. pdf_merge
        var mergeRes = JsonNode.Parse(dispatcher.Execute("pdf_merge", new JsonObject
        {
            ["inputs"] = new JsonArray((JsonNode?)JsonValue.Create("generated.pdf"), (JsonNode?)JsonValue.Create("stamped.pdf")),
            ["output"] = "merged.pdf"
        }))!.AsObject();
        Assert.Equal(2, mergeRes["pages"]!.GetValue<int>());

        // 7. pdf_encrypt + 8. pdf_unlock
        var encRes = JsonNode.Parse(dispatcher.Execute("pdf_encrypt", new JsonObject
        {
            ["input"] = "merged.pdf",
            ["output"] = "encrypted.pdf",
            ["userPassword"] = "pass123",
            ["ownerPassword"] = "owner123",
            ["useAes128"] = true
        }))!.AsObject();
        Assert.Equal("AES-128", encRes["cipher"]!.GetValue<string>());

        var unlockRes = JsonNode.Parse(dispatcher.Execute("pdf_unlock", new JsonObject
        {
            ["input"] = "encrypted.pdf",
            ["output"] = "unlocked.pdf",
            ["password"] = "pass123"
        }))!.AsObject();
        Assert.True(unlockRes["unlocked"]!.GetValue<bool>());

        // 9. pdf_fill_forms
        using (var formDoc = PdfDocument.Create())
        {
            formDoc.AddBlankPage();
            PdfAcroForm.AddTextField(formDoc, 0, "FullName", 72, 700, 220, 22, "");
            File.WriteAllBytes(Path.Combine(_tempRoot, "form.pdf"), formDoc.ToArray());
        }

        var formRes = JsonNode.Parse(dispatcher.Execute("pdf_fill_forms", new JsonObject
        {
            ["input"] = "form.pdf",
            ["output"] = "form-filled.pdf",
            ["values"] = new JsonObject { ["FullName"] = "Jane Validator" },
            ["flatten"] = true
        }))!.AsObject();
        Assert.Equal(1, formRes["fieldsUpdated"]!.GetValue<int>());
        Assert.True(formRes["flattened"]!.GetValue<bool>());

        // 10. pdf_sign_prep
        var signRes = JsonNode.Parse(dispatcher.Execute("pdf_sign_prep", new JsonObject
        {
            ["input"] = "unlocked.pdf",
            ["output"] = "sign-ready.pdf",
            ["signer"] = "QA Signer"
        }))!.AsObject();
        Assert.Equal(64, signRes["sha256DigestHex"]!.GetValue<string>().Length);
        Assert.Equal(4, signRes["byteRange"]!.AsArray().Count);
    }

    [Fact]
    public void McpStdioServer_CompactMode_HandlesInitializeListSearchAndToolCall()
    {
        // Prepare a fake-redacted leak PDF inside the sandbox
        using (var doc = PdfDocument.Create())
        {
            doc.AddBlankPage();
            string leaky = "q 0 0 0 rg BT /F1 12 Tf 72 700 Td (Leaked SSN: 987-65-4321) Tj ET Q\nq 0 0 0 rg 70 696 190 18 re f Q";
            doc.SetPageContentBytes(0, Encoding.Latin1.GetBytes(leaky), compress: false);
            File.WriteAllBytes(Path.Combine(_tempRoot, "leak.pdf"), doc.ToArray());
        }

        string inputLines = string.Join("\n",
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
            """{"jsonrpc":"2.0","id":2,"method":"notifications/initialized","params":{}}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{}}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"pdf_audit_redactions","arguments":{"input":"leak.pdf"}}}""",
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"tool_search","arguments":{"query":"stamp"}}}""",
            """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"tool_call","arguments":{"name":"pdf_stamp","arguments":{"input":"leak.pdf","output":"leak-stamped.pdf","watermark":"AUDITED","incremental":true}}}}"""
        ]);

        var origIn = Console.In;
        var origOut = Console.Out;
        try
        {
            using var reader = new StringReader(inputLines);
            using var writer = new StringWriter();
            Console.SetIn(reader);
            Console.SetOut(writer);

            var server = new McpStdioServer(new ToolDispatcher(new SandboxPathGuard(_tempRoot)), compact: true);
            int code = server.Run();
            Assert.Equal(0, code);

            var responses = writer.ToString()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => JsonNode.Parse(line)!.AsObject())
                .ToList();

            // notifications/initialized produces no response -> 5 responses total
            Assert.Equal(5, responses.Count);

            // initialize reports current assembly version dynamically
            Assert.Equal("0.9.0-preview.1", responses[0]["result"]!["serverInfo"]!["version"]!.GetValue<string>());

            // tools/list in compact mode returns 3 core tools + tool_search + tool_call = 5
            var listTools = responses[1]["result"]!["tools"]!.AsArray();
            Assert.Equal(5, listTools.Count);

            // pdf_audit_redactions detected the fake-redaction leak
            var auditPayload = JsonNode.Parse(responses[2]["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
            Assert.True(auditPayload["hasVulnerabilities"]!.GetValue<bool>());

            // tool_search found pdf_stamp
            var searchMatches = JsonNode.Parse(responses[3]["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsArray();
            Assert.Contains(searchMatches, m => m!["name"]!.GetValue<string>() == "pdf_stamp");

            // tool_call stamped incrementally
            var stampPayload = JsonNode.Parse(responses[4]["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
            Assert.True(stampPayload["usedIncrementalSave"]!.GetValue<bool>());
            Assert.True(File.Exists(Path.Combine(_tempRoot, "leak-stamped.pdf")));
        }
        finally
        {
            Console.SetIn(origIn);
            Console.SetOut(origOut);
        }
    }

    [Fact]
    public void Cli_VersionHelpComposeAndDeprecatedRenderAlias_WorkAsExpected()
    {
        string specJson = """
        {
          "title": "CLI Compose Specimen",
          "blocks": [
            { "type": "heading", "text": "Compose Check" },
            { "type": "paragraph", "text": "Hello from compose." }
          ]
        }
        """;
        File.WriteAllText(Path.Combine(_tempRoot, "spec.json"), specJson, Encoding.UTF8);

        var origOut = Console.Out;
        var origErr = Console.Error;
        try
        {
            // --version
            using (var swOut = new StringWriter())
            using (var swErr = new StringWriter())
            {
                Console.SetOut(swOut);
                Console.SetError(swErr);
                int code = Program.Main(["--version"]);
                Assert.Equal(0, code);
                Assert.Equal("0.9.0-preview.1", swOut.ToString().Trim());
            }

            // --help lists compose and signing verbs, hides deprecated render alias
            using (var swOut = new StringWriter())
            using (var swErr = new StringWriter())
            {
                Console.SetOut(swOut);
                Console.SetError(swErr);
                int code = Program.Main(["--help"]);
                Assert.Equal(0, code);
                string help = swOut.ToString();
                Assert.Contains("0.9.0-preview.1", help);
                Assert.Contains("pdfx compose ", help);
                Assert.Contains("pdfx sign ", help);
                Assert.Contains("pdfx sign-embed ", help);
                Assert.Contains("pdfx verify-signatures ", help);
                Assert.Contains("pdfx --version", help);
                Assert.DoesNotContain("pdfx render ", help);
            }

            // compose verb
            using (var swOut = new StringWriter())
            using (var swErr = new StringWriter())
            {
                Console.SetOut(swOut);
                Console.SetError(swErr);
                int code = Program.Main(["compose", "spec.json", "composed.pdf", "--root", _tempRoot]);
                Assert.Equal(0, code);
                Assert.Equal(string.Empty, swErr.ToString());
                Assert.True(File.Exists(Path.Combine(_tempRoot, "composed.pdf")));
            }

            // deprecated render alias emits stderr warning and still succeeds
            using (var swOut = new StringWriter())
            using (var swErr = new StringWriter())
            {
                Console.SetOut(swOut);
                Console.SetError(swErr);
                int code = Program.Main(["render", "spec.json", "rendered.pdf", "--root", _tempRoot]);
                Assert.Equal(0, code);
                Assert.Contains("deprecated", swErr.ToString(), StringComparison.OrdinalIgnoreCase);
                Assert.Contains("compose", swErr.ToString(), StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(Path.Combine(_tempRoot, "rendered.pdf")));
            }
        }
        finally
        {
            Console.SetOut(origOut);
            Console.SetError(origErr);
        }
    }
}
