using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.Forms;
using PdfX.Core.Redaction;
using PdfX.Core.Security;

namespace PdfX.Cli;

public sealed class CliInspectResult
{
    public string File { get; set; } = "";
    public string Version { get; set; } = "1.7";
    public int PageCount { get; set; }
    public int ObjectCount { get; set; }
    public long ByteLength { get; set; }
    public bool CanIncrementalSave { get; set; }
    public PdfMetadata Metadata { get; set; } = new();
    public PdfSecurityInfo Security { get; set; } = new();
    public List<FontAuditEntry> Fonts { get; set; } = [];
    public List<string> Bookmarks { get; set; } = [];
    public List<string> Layers { get; set; } = [];
    public List<string> Attachments { get; set; } = [];
    public List<AcroFormFieldInfo> FormFields { get; set; } = [];
}

public sealed class ScriptStep
{
    public string Tool { get; set; } = "";
    public JsonObject? Args { get; set; }
}

public sealed class ScriptBatchFile
{
    public List<ScriptStep> Steps { get; set; } = [];
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(CliInspectResult))]
[JsonSerializable(typeof(FakeRedactionAuditReport))]
[JsonSerializable(typeof(FakeRedactionFinding))]
[JsonSerializable(typeof(RedactionReport))]
[JsonSerializable(typeof(PdfMetadata))]
[JsonSerializable(typeof(PdfSecurityInfo))]
[JsonSerializable(typeof(PdfPermissions))]
[JsonSerializable(typeof(PdfSignatureVerificationReport))]
[JsonSerializable(typeof(PdfSignatureVerificationEntry))]
[JsonSerializable(typeof(SignerCertificateInfo))]
[JsonSerializable(typeof(FontAuditEntry))]
[JsonSerializable(typeof(AcroFormFieldInfo))]
[JsonSerializable(typeof(ScriptBatchFile))]
[JsonSerializable(typeof(ScriptStep))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(string))]
public sealed partial class CliJsonContext : JsonSerializerContext
{
}
