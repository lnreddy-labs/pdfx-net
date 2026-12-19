using System.Globalization;
using System.Reflection;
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

        if (args.Contains("--version"))
        {
            Console.WriteLine(GetVersion());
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
                    Console.Error.WriteLine("Warning: 'render' is deprecated and will be removed in a future release; use 'compose' instead.");
                    goto case "compose";
                case "compose":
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
                case "optimize":
                {
                    bool hasObjStm = args.Contains("--objstm");
                    bool hasXRefOnly = args.Contains("--xref-stream") && !hasObjStm;
                    bool useObjectStreams = !args.Contains("--no-objstm") && !hasXRefOnly;
                    bool useXRefStream = args.Contains("--xref-stream") || useObjectStreams || !args.Contains("--no-xref-stream");
                    var optArgs = new JsonObject
                    {
                        ["input"] = RequireArg(args, 1),
                        ["output"] = RequireArg(args, 2),
                        ["useObjectStreams"] = useObjectStreams,
                        ["useXRefStream"] = useXRefStream,
                        ["garbageCollect"] = !args.Contains("--no-gc")
                    };
                    string? maxObjStmStr = GetFlagValue(args, "--max-objstm");
                    if (maxObjStmStr is not null)
                    {
                        if (!int.TryParse(maxObjStmStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxObjStm) || maxObjStm < 1)
                            throw new ArgumentException($"Invalid --max-objstm value '{maxObjStmStr}'. Expected a positive integer.");
                        optArgs["maxObjectsPerObjectStream"] = maxObjStm;
                    }
                    Console.WriteLine(dispatcher.Execute("pdf_optimize", optArgs));
                    return 0;
                }
                case "sign":
                {
                    var signArgs = new JsonObject
                    {
                        ["input"] = RequireArg(args, 1),
                        ["pfx"] = RequireFlag(args, "--pfx"),
                        ["passwordEnv"] = GetFlagValue(args, "--password-env"),
                        ["field"] = GetFlagValue(args, "--field"),
                        ["output"] = RequireArg(args, 2)
                    };
                    string? subFilter = GetFlagValue(args, "--sub-filter");
                    if (subFilter is not null) signArgs["subFilter"] = subFilter;
                    string? signer = GetFlagValue(args, "--signer");
                    if (signer is not null) signArgs["signer"] = signer;
                    string? reason = GetFlagValue(args, "--reason");
                    if (reason is not null) signArgs["reason"] = reason;
                    string? location = GetFlagValue(args, "--location");
                    if (location is not null) signArgs["location"] = location;
                    Console.WriteLine(dispatcher.Execute("pdf_sign", signArgs));
                    return 0;
                }
                case "sign-embed":
                    Console.WriteLine(dispatcher.Execute("pdf_sign_embed", new JsonObject
                    {
                        ["input"] = RequireArg(args, 1),
                        ["signature"] = RequireArg(args, 2),
                        ["output"] = RequireArg(args, 3)
                    }));
                    return 0;
                case "verify-signatures":
                    Console.WriteLine(dispatcher.Execute("pdf_verify_signatures", new JsonObject
                    {
                        ["input"] = RequireArg(args, 1)
                    }));
                    return 0;
                case "encrypt":
                {
                    var encArgs = new JsonObject
                    {
                        ["input"] = RequireArg(args, 1),
                        ["output"] = RequireArg(args, 2),
                        ["encryptMetadata"] = !args.Contains("--no-encrypt-metadata")
                    };
                    string? userPassEnv = GetFlagValue(args, "--user-pass-env");
                    string? userPass = GetFlagValue(args, "--user-pass") ?? GetFlagValue(args, "--user-password");
                    if (!string.IsNullOrWhiteSpace(userPassEnv))
                        encArgs["userPasswordEnv"] = userPassEnv;
                    else if (userPass is not null)
                        encArgs["userPassword"] = userPass;
                    else
                        throw new ArgumentException("Missing required user password: specify --user-pass-env <VAR> or --user-pass <PWD>.");

                    string? ownerPassEnv = GetFlagValue(args, "--owner-pass-env");
                    string? ownerPass = GetFlagValue(args, "--owner-pass") ?? GetFlagValue(args, "--owner-password");
                    if (!string.IsNullOrWhiteSpace(ownerPassEnv))
                        encArgs["ownerPasswordEnv"] = ownerPassEnv;
                    else if (ownerPass is not null)
                        encArgs["ownerPassword"] = ownerPass;

                    string? algorithm = GetFlagValue(args, "--algorithm");
                    if (algorithm is not null) encArgs["algorithm"] = algorithm;
                    Console.WriteLine(dispatcher.Execute("pdf_encrypt", encArgs));
                    return 0;
                }
                case "unlock":
                {
                    var unlockArgs = new JsonObject
                    {
                        ["input"] = RequireArg(args, 1),
                        ["output"] = RequireArg(args, 2)
                    };
                    string? pwdEnv = GetFlagValue(args, "--password-env");
                    if (!string.IsNullOrWhiteSpace(pwdEnv))
                        unlockArgs["passwordEnv"] = pwdEnv;
                    else
                        unlockArgs["password"] = GetFlagValue(args, "--password") ?? "";
                    Console.WriteLine(dispatcher.Execute("pdf_unlock", unlockArgs));
                    return 0;
                }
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

    private static string GetVersion()
    {
        string? infoVersion = typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (string.IsNullOrWhiteSpace(infoVersion))
            return "0.8.0-preview.1";

        int plusIdx = infoVersion.IndexOf('+');
        return plusIdx >= 0 ? infoVersion[..plusIdx] : infoVersion;
    }

    private static string RequireArg(string[] args, int index) =>
        index < args.Length ? args[index] : throw new ArgumentException($"Missing positional argument #{index}.");

    private static string RequireFlag(string[] args, string flag) =>
        GetFlagValue(args, flag) ?? throw new ArgumentException($"Missing required option '{flag}'.");

    private static string? GetFlagValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == flag) return args[i + 1];
        return null;
    }

    private static void PrintUsage()
    {
        Console.WriteLine($"""
        PdfX CLI {GetVersion()} — Zero-Reflection NativeAOT PDF Toolkit & Sandboxed MCP Server

        Commands:
          pdfx inspect <file.pdf> [--root <dir>]
          pdfx audit-redactions <file.pdf> [--root <dir>]
          pdfx redact <in.pdf> <out.pdf> <regex1> [regex2...] [--root <dir>]
          pdfx stamp <in.pdf> <out.pdf> [--watermark TEXT] [--bates PREFIX] [--full-rewrite] [--root <dir>]
          pdfx optimize <in.pdf> <out.pdf> [--objstm] [--xref-stream] [--max-objstm N] [--root <dir>]
          pdfx compose <spec.json> <out.pdf> [--root <dir>]
          pdfx sign <in.pdf> <out.pdf> --pfx <cert.pfx> [--password-env VAR] [--sub-filter FILTER] [--field NAME] [--root <dir>]
          pdfx sign-embed <in.pdf> <signature.p7s> <out.pdf> [--root <dir>]
          pdfx verify-signatures <file.pdf> [--root <dir>]
          pdfx encrypt <in.pdf> <out.pdf> (--user-pass-env VAR | --user-pass PWD) [--owner-pass-env VAR | --owner-pass PWD] [--algorithm aes256|aes128|rc4] [--no-encrypt-metadata] [--root <dir>]
          pdfx unlock <in.pdf> <out.pdf> [--password-env VAR | --password PWD] [--root <dir>]
          pdfx schema
          pdfx --script <batch.json> [--root <dir>]
          pdfx --mcp [--compact] --root <dir>
          pdfx --version
        """);
    }
}
