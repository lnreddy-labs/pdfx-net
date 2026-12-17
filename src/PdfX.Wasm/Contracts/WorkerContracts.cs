using System.Text.Json.Serialization;
using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.Forms;
using PdfX.Core.Redaction;
using PdfX.Core.Security;

namespace PdfX.Wasm.Contracts;

public sealed class InspectPdfResponse
{
    public string Version { get; set; } = "1.7";
    public int PageCount { get; set; }
    public int ObjectCount { get; set; }
    public int ByteLength { get; set; }
    public bool CanIncrementalSave { get; set; }
    public PdfMetadata Metadata { get; set; } = new();
    public PdfSecurityInfo Security { get; set; } = new();
    public List<FontAuditEntry> Fonts { get; set; } = [];
    public List<string> Bookmarks { get; set; } = [];
    public List<string> Layers { get; set; } = [];
    public List<string> Attachments { get; set; } = [];
    public List<PdfPageInfo> Pages { get; set; } = [];
    public List<AcroFormFieldInfo> FormFields { get; set; } = [];
    public List<ObjectPreview> Objects { get; set; } = [];
}

public sealed class ObjectPreview
{
    public int Id { get; set; }
    public string Kind { get; set; } = "";
    public string Summary { get; set; } = "";
}

public sealed class StampRequest
{
    public string? WatermarkText { get; set; }
    public string? HeaderText { get; set; }
    public string? FooterText { get; set; }
    public string? BatesPrefix { get; set; }
    public int BatesStart { get; set; } = 1;
    public int BatesDigits { get; set; } = 6;
    public double FontSize { get; set; } = 42;
    public double AngleDegrees { get; set; } = 35;
    public bool Incremental { get; set; } = false;
}

public sealed class SaveResultResponse
{
    public bool UsedIncrementalSave { get; set; }
    public int PreservedOriginalBytes { get; set; }
    public int AppendedBytes { get; set; }
    public string PdfBase64 { get; set; } = "";
}

public sealed class RedactRequest
{
    public List<string> Patterns { get; set; } = [];
    public List<RedactRectDto> Regions { get; set; } = [];
    public bool ScrubMetadata { get; set; } = true;
    public string ReplacementLabel { get; set; } = "[REDACTED]";
    public bool DrawBlackoutBar { get; set; } = true;
}

public sealed class RedactRectDto
{
    public int PageIndex { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
}

public sealed class RedactResponse
{
    public int PagesScanned { get; set; }
    public int TextRunsRemoved { get; set; }
    public int RegionsExcised { get; set; }
    public List<string> MatchedSamples { get; set; } = [];
    public string PdfBase64 { get; set; } = "";
}

public sealed class FillFormsRequest
{
    public Dictionary<string, string> Values { get; set; } = [];
    public bool Flatten { get; set; }
}

public sealed class SignPrepareRequest
{
    public string SignerName { get; set; } = "PdfX User";
    public string Reason { get; set; } = "Zero-Upload Client Approval";
    public string Location { get; set; } = "Browser Wasm Worker";
    public string? FieldName { get; set; }
    public string SubFilter { get; set; } = "adbe.pkcs7.detached";
    public bool Incremental { get; set; } = true;
}

public sealed class SignPrepareResponse
{
    public long[] ByteRange { get; set; } = new long[4];
    public string Sha256DigestHex { get; set; } = "";
    public int ContentsHexOffset { get; set; }
    public int ContentsHexLength { get; set; }
    public string PreparedPdfBase64 { get; set; } = "";
}

public sealed class PageIndicesRequest
{
    public List<int> Indices { get; set; } = [];
    public int RotateDegrees { get; set; }
    public bool Incremental { get; set; } = false;
}

public sealed class MergeBatchRequest
{
    public List<string> PdfsBase64 { get; set; } = [];
    public List<string>? DocumentNames { get; set; }
    public bool CreateDocumentBookmarks { get; set; } = true;
    public bool PreserveSourceBookmarks { get; set; } = true;
    public bool PreserveAcroForms { get; set; } = true;
    public bool PreserveLayers { get; set; } = true;
    public bool PreserveAttachments { get; set; } = true;
}

public sealed class EncryptRequest
{
    public string UserPassword { get; set; } = "";
    public string OwnerPassword { get; set; } = "";
    public bool UseAes128 { get; set; } = true;
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InspectPdfResponse))]
[JsonSerializable(typeof(ObjectPreview))]
[JsonSerializable(typeof(PdfMetadata))]
[JsonSerializable(typeof(PdfSecurityInfo))]
[JsonSerializable(typeof(PdfPermissions))]
[JsonSerializable(typeof(FontAuditEntry))]
[JsonSerializable(typeof(PdfPageInfo))]
[JsonSerializable(typeof(AcroFormFieldInfo))]
[JsonSerializable(typeof(StampRequest))]
[JsonSerializable(typeof(SaveResultResponse))]
[JsonSerializable(typeof(RedactRequest))]
[JsonSerializable(typeof(RedactResponse))]
[JsonSerializable(typeof(FakeRedactionAuditReport))]
[JsonSerializable(typeof(FakeRedactionFinding))]
[JsonSerializable(typeof(FillFormsRequest))]
[JsonSerializable(typeof(SignPrepareRequest))]
[JsonSerializable(typeof(SignPrepareResponse))]
[JsonSerializable(typeof(PdfSignatureVerificationReport))]
[JsonSerializable(typeof(PdfSignatureVerificationEntry))]
[JsonSerializable(typeof(SignerCertificateInfo))]
[JsonSerializable(typeof(PageIndicesRequest))]
[JsonSerializable(typeof(MergeBatchRequest))]
[JsonSerializable(typeof(EncryptRequest))]
public sealed partial class PdfXWorkerJsonContext : JsonSerializerContext
{
}
