using System.Text.Json;
using System.Text.Json.Nodes;

namespace PdfX.Cli;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return 0;
        }

        string? rootDir = GetFlagValue(args, "--root");
        bool compact = args.Contains("--compact");
        var guard = new SandboxPathGuard(rootDir);
        var dispatcher = new ToolDispatcher(guard);

        try
        {
            if (args.Contains("--mcp"))
            {
                var server = new McpStdioServer(dispatcher, compact);
                return server.Run();
            }

            string? scriptFile = GetFlagValue(args, "--script");
            if (!string.IsNullOrWhiteSpace(scriptFile))
            {
                string safeScript = guard.ResolveSafePath(scriptFile);
                var batch = JsonSerializer.Deserialize(File.ReadAllText(safeScript), CliJsonContext.Default.ScriptBatchFile)
                    ?? throw new InvalidDataException("Invalid batch script JSON.");
                var results = new JsonArray();
                foreach (var step in batch.Steps)
                {
                    string outJson = dispatcher.Execute(step.Tool, step.Args ?? new JsonObject());
                    results.Add(JsonNode.Parse(outJson));
                }
                Console.WriteLine(results.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            string cmd = args[0].ToLowerInvariant();
            switch (cmd)
            {
                case "schema":
                {
                    var arr = new JsonArray();
                    foreach (var t in ToolDispatcher.Catalog)
                    {
                        arr.Add((JsonNode)new JsonObject
                        {
                            ["name"] = t.Name,
                            ["description"] = t.Description,
                            ["compactCore"] = t.CoreCompact,
                            ["inputSchema"] = JsonNode.Parse(t.InputSchemaJson)
                        });
                    }
                    Console.WriteLine(arr.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                    return 0;
                }
                case "inspect":
                    Console.WriteLine(dispatcher.Execute("pdf_inspect", new JsonObject { ["input"] = RequireArg(args, 1) }));
                    return 0;
                case "audit-redactions":
                    Console.WriteLine(dispatcher.Execute("pdf_audit_redactions", new JsonObject { ["input"] = RequireArg(args, 1) }));
                    return 0;
                case "redact":
                {
                    var pats = new JsonArray();
                    for (int i = 3; i < args.Length; i++)
                        if (!args[i].StartsWith("--")) pats.Add((JsonNode?)JsonValue.Create(args[i]));
                    Console.WriteLine(dispatcher.Execute("pdf_redact", new JsonObject
                    {
                        ["input"] = RequireArg(args, 1),
                        ["output"] = RequireArg(args, 2),
                        ["patterns"] = pats
                    }));
                    return 0;
                }
                case "render":
                    Console.WriteLine(dispatcher.Execute("pdf_render_layout", new JsonObject
                    {
                        ["specFile"] = RequireArg(args, 1),
                        ["output"] = RequireArg(args, 2)
                    }));
                    return 0;
                case "stamp":
                    Console.WriteLine(dispatcher.Execute("pdf_stamp", new JsonObject
                    {
                        ["input"] = RequireArg(args, 1),
                        ["output"] = RequireArg(args, 2),
                        ["watermark"] = GetFlagValue(args, "--watermark") ?? "CONFIDENTIAL",
                        ["batesPrefix"] = GetFlagValue(args, "--bates"),
                        ["incremental"] = !args.Contains("--full-rewrite")
                    }));
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown command '{cmd}'. Run `pdfx --help`.");
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static string RequireArg(string[] args, int index) =>
        index < args.Length ? args[index] : throw new ArgumentException($"Missing positional argument #{index}.");

    private static string? GetFlagValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == flag) return args[i + 1];
        return null;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
        PdfX CLI 0.7.0 — Zero-Reflection NativeAOT PDF Toolkit & Sandboxed MCP Server

        Commands:
          pdfx inspect <file.pdf> [--root <dir>]
          pdfx audit-redactions <file.pdf> [--root <dir>]
          pdfx redact <in.pdf> <out.pdf> <regex1> [regex2...] [--root <dir>]
          pdfx stamp <in.pdf> <out.pdf> [--watermark TEXT] [--bates PREFIX] [--full-rewrite]
          pdfx render <spec.json> <out.pdf>
          pdfx schema
          pdfx --script <batch.json> [--root <dir>]
          pdfx --mcp [--compact] --root <dir>
        """);
    }
}
