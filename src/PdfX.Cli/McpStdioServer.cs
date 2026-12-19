using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PdfX.Cli;

/// <summary>
/// Minimal zero-reflection JSON-RPC 2.0 stdio MCP server.
/// Supports --compact mode (exposing 3 core tools + tool_search/tool_call to minimize LLM context usage)
/// and strict --root directory sandboxing.
/// </summary>
public sealed class McpStdioServer
{
    private readonly ToolDispatcher _dispatcher;
    private readonly bool _compact;

    public McpStdioServer(ToolDispatcher dispatcher, bool compact)
    {
        _dispatcher = dispatcher;
        _compact = compact;
    }

    public int Run()
    {
        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonNode? id = null;
            try
            {
                var req = JsonNode.Parse(line)?.AsObject();
                if (req is null) continue;
                id = req["id"]?.DeepClone();
                string method = req["method"]?.GetValue<string>() ?? "";
                var parms = req["params"] as JsonObject ?? new JsonObject();

                if (method == "notifications/initialized") continue;

                JsonObject result = method switch
                {
                    "initialize" => HandleInitialize(),
                    "tools/list" => HandleToolsList(),
                    "tools/call" => HandleToolsCall(parms),
                    _ => throw new InvalidOperationException($"Unsupported MCP method '{method}'.")
                };

                WriteResponse(id, result, null);
            }
            catch (Exception ex)
            {
                WriteResponse(id, null, ex.Message);
            }
        }
        return 0;
    }

    private static JsonObject HandleInitialize() => new()
    {
        ["protocolVersion"] = "2024-11-05",
        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
        ["serverInfo"] = new JsonObject
        {
            ["name"] = "pdfx-mcp",
            ["version"] = GetServerVersion()
        }
    };

    private static string GetServerVersion()
    {
        string? infoVersion = typeof(McpStdioServer).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (string.IsNullOrWhiteSpace(infoVersion))
            return "0.9.0-preview.1";

        int plusIdx = infoVersion.IndexOf('+');
        return plusIdx >= 0 ? infoVersion[..plusIdx] : infoVersion;
    }

    private JsonObject HandleToolsList()
    {
        var tools = new JsonArray();
        foreach (var def in ToolDispatcher.Catalog)
        {
            if (_compact && !def.CoreCompact) continue;
            tools.Add((JsonNode)new JsonObject
            {
                ["name"] = def.Name,
                ["description"] = def.Description,
                ["inputSchema"] = JsonNode.Parse(def.InputSchemaJson)
            });
        }

        if (_compact)
        {
            tools.Add((JsonNode)new JsonObject
            {
                ["name"] = "tool_search",
                ["description"] = "Search additional PdfX tools (merge, stamp, fill_forms, render_layout, sign_prep, sign_embed, sign, verify_signatures, encrypt, unlock) by keyword.",
                ["inputSchema"] = JsonNode.Parse("""{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""")
            });
            tools.Add((JsonNode)new JsonObject
            {
                ["name"] = "tool_call",
                ["description"] = "Invoke any extended PdfX tool discovered via tool_search.",
                ["inputSchema"] = JsonNode.Parse("""{"type":"object","properties":{"name":{"type":"string"},"arguments":{"type":"object"}},"required":["name","arguments"]}""")
            });
        }

        return new JsonObject { ["tools"] = tools };
    }

    private JsonObject HandleToolsCall(JsonObject parms)
    {
        string name = parms["name"]?.GetValue<string>() ?? "";
        var args = parms["arguments"] as JsonObject ?? new JsonObject();

        string textOutput;
        if (name == "tool_search")
        {
            string q = args["query"]?.GetValue<string>() ?? "";
            var matches = new JsonArray();
            foreach (var t in ToolDispatcher.Catalog)
            {
                if (string.IsNullOrWhiteSpace(q)
                    || t.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || t.Description.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add((JsonNode)new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["inputSchema"] = JsonNode.Parse(t.InputSchemaJson)
                    });
                }
            }
            textOutput = matches.ToJsonString();
        }
        else if (name == "tool_call")
        {
            string target = args["name"]?.GetValue<string>() ?? "";
            var targetArgs = args["arguments"] as JsonObject ?? new JsonObject();
            textOutput = _dispatcher.Execute(target, targetArgs);
        }
        else
        {
            textOutput = _dispatcher.Execute(name, args);
        }

        return new JsonObject
        {
            ["content"] = new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = textOutput })
        };
    }

    private static void WriteResponse(JsonNode? id, JsonObject? result, string? errorMsg)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id ?? JsonValue.Create(0)
        };
        if (errorMsg is not null)
            envelope["error"] = new JsonObject { ["code"] = -32000, ["message"] = errorMsg };
        else
            envelope["result"] = result ?? new JsonObject();

        Console.Out.WriteLine(envelope.ToJsonString());
        Console.Out.Flush();
    }
}
