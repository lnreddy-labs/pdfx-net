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
    public List<AcroFormFieldDto> FormFields { get; set; } = [];
    public List<ObjectPreview> Objects { get; set; } = [];
}

public sealed class AcroFormFieldDto
{
    public string Name { get; set; } = "";
    public string FieldType { get; set; } = "Tx";
    public string Value { get; set; } = "";
    public double[] Rect { get; set; } = [0, 0, 0, 0];
    public int ObjectNumber { get; set; }
    public int PageIndex { get; set; }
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
    public bool ScrubAnnotations { get; set; } = false;
    public bool ScrubFormFields { get; set; } = false;
    public bool ScrubOutlines { get; set; } = false;
    public bool ScrubPagePieceInfo { get; set; } = false;
    public bool ApplyRedactAnnotations { get; set; } = false;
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
    public int SubRunsSplit { get; set; }
    public int RegionsExcised { get; set; }
    public int AnnotationsScrubbed { get; set; }
    public int FormFieldsScrubbed { get; set; }
    public int OutlinesScrubbed { get; set; }
    public int PagePieceInfosScrubbed { get; set; }
    public int RedactAnnotationsApplied { get; set; }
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

public sealed class OptimizePdfResponse
{
    public int InputBytes { get; set; }
    public int OutputBytes { get; set; }
    public int SavedBytes { get; set; }
    public double SavingsPercent { get; set; }
    public int PageCount { get; set; }
    public bool UseObjectStreams { get; set; }
    public bool UseXRefStream { get; set; }
    public string PdfBase64 { get; set; } = "";
}

public sealed class SecurityTransformResponse
{
    public PdfSecurityInfo Security { get; set; } = new();
    public PdfSecurityInfo? PreviousSecurity { get; set; }
    public int PageCount { get; set; }
    public int ByteLength { get; set; }
    public string PdfBase64 { get; set; } = "";
}

public sealed class DssSummaryDto
{
    public bool HasDss { get; set; }
    public int CertCount { get; set; }
    public int OcspCount { get; set; }
    public int CrlCount { get; set; }
    public int VriCount { get; set; }
    public List<string> VriKeys { get; set; } = [];
}

public sealed class SignatureInspectionEntryDto
{
    public string FieldName { get; set; } = "";
    public string? Type { get; set; }
    public string? Filter { get; set; }
    public string? SubFilter { get; set; }
    public string? Name { get; set; }
    public string? Reason { get; set; }
    public string? Location { get; set; }
    public string? SigningDate { get; set; }
    public long[] ByteRange { get; set; } = [];
    public bool IsSigned { get; set; }
    public bool IsByteRangeValid { get; set; }
    public bool CoversWholeDocument { get; set; }
    public bool ModifiedAfterSigning { get; set; }
    public bool IsDocumentTimestamp { get; set; }
    public bool HasVriEntry { get; set; }
    public string? ComputedSha256Hex { get; set; }
    public string Status { get; set; } = "";
    public List<string> Diagnostics { get; set; } = [];
}

public sealed class InspectSignaturesAndDssResponse
{
    public int TotalSignatures { get; set; }
    public int DocumentTimestampCount { get; set; }
    public bool CmsVerificationSupported { get; set; }
    public DssSummaryDto Dss { get; set; } = new();
    public List<SignatureInspectionEntryDto> Signatures { get; set; } = [];
}

public sealed class ComplianceViolationDto
{
    public string RuleId { get; set; } = "";
    public string Message { get; set; } = "";
    public string Severity { get; set; } = "Error";
    public int? ObjectNumber { get; set; }
}

public sealed class ComplianceReportDto
{
    public bool IsCompliant { get; set; }
    public int ErrorCount { get; set; }
    public int WarningCount { get; set; }
    public List<ComplianceViolationDto> Violations { get; set; } = [];
}

public sealed class ValidateComplianceResponse
{
    public ComplianceReportDto PdfA2b { get; set; } = new();
    public ComplianceReportDto PdfUa1 { get; set; } = new();
}

public sealed class ApplyPdfA2bRequest
{
    public string? Title { get; set; }
    public string? Author { get; set; }
}

public sealed class ApplyPdfA2bResponse
{
    public ComplianceReportDto Validation { get; set; } = new();
    public int ByteLength { get; set; }
    public string PdfBase64 { get; set; } = "";
}

public sealed class OrganizePageItem
{
    public int PageIndex { get; set; }
    public int RotateDegrees { get; set; }
}

public sealed class OrganizePagesRequest
{
    public List<OrganizePageItem> Pages { get; set; } = [];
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
[JsonSerializable(typeof(AcroFormFieldDto))]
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
[JsonSerializable(typeof(PdfDssInfo))]
[JsonSerializable(typeof(PageIndicesRequest))]
[JsonSerializable(typeof(MergeBatchRequest))]
[JsonSerializable(typeof(EncryptRequest))]
[JsonSerializable(typeof(OptimizePdfResponse))]
[JsonSerializable(typeof(SecurityTransformResponse))]
[JsonSerializable(typeof(DssSummaryDto))]
[JsonSerializable(typeof(SignatureInspectionEntryDto))]
[JsonSerializable(typeof(InspectSignaturesAndDssResponse))]
[JsonSerializable(typeof(ComplianceViolationDto))]
[JsonSerializable(typeof(ComplianceReportDto))]
[JsonSerializable(typeof(ValidateComplianceResponse))]
[JsonSerializable(typeof(ApplyPdfA2bRequest))]
[JsonSerializable(typeof(ApplyPdfA2bResponse))]
[JsonSerializable(typeof(OrganizePageItem))]
[JsonSerializable(typeof(OrganizePagesRequest))]
public sealed partial class PdfXWorkerJsonContext : JsonSerializerContext
{
}
