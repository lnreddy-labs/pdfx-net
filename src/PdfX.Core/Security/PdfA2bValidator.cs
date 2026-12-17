using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PdfX.Core.Color;
using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.Syntax;

namespace PdfX.Core.Security;

public enum PdfA2bSeverity
{
    Error,
    Warning
}

public sealed class PdfA2bViolation
{
    public string RuleId { get; init; } = "";
    public string Message { get; init; } = "";
    public PdfA2bSeverity Severity { get; init; } = PdfA2bSeverity.Error;
    public int? ObjectNumber { get; init; }

    public override string ToString() =>
        ObjectNumber.HasValue
            ? $"[{RuleId}] (obj {ObjectNumber.Value}) {Message}"
            : $"[{RuleId}] {Message}";
}

public sealed class PdfA2bValidationResult
{
    public IReadOnlyList<PdfA2bViolation> Violations { get; init; } = Array.Empty<PdfA2bViolation>();
    public bool IsCompliant => Violations.All(v => v.Severity != PdfA2bSeverity.Error);
}

/// <summary>
/// Structural and semantic validator for PDF/A-2b (ISO 19005-2) compliance.
/// Reflection-free and AOT/trim-compatible.
/// </summary>
public static class PdfA2bValidator
{
    private static readonly XNamespace RdfNs = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace PdfAIdNs = "http://www.aiim.org/pdfa/ns/id/";
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace XmpNs = "http://ns.adobe.com/xap/1.0/";
    private static readonly XNamespace PdfNs = "http://ns.adobe.com/pdf/1.3/";

    public static PdfA2bValidationResult Validate(PdfDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var violations = new List<PdfA2bViolation>();

        CheckEncryption(doc, violations);
        CheckFileId(doc, violations);
        bool hasValidOutputIntent = CheckOutputIntents(doc, violations);
        XDocument? xmpDoc = CheckXmpMetadata(doc, violations);
        if (xmpDoc is not null)
        {
            CheckInfoXmpSync(doc, xmpDoc, violations);
        }
        CheckFonts(doc, violations);
        CheckForbiddenActions(doc, violations);
        CheckLzwFilters(doc, violations);
        CheckTransparencyGroups(doc, hasValidOutputIntent, violations);
        CheckEmbeddedFiles(doc, violations);
        CheckAnnotations(doc, violations);

        return new PdfA2bValidationResult { Violations = violations };
    }

    private static void CheckEncryption(PdfDocument doc, List<PdfA2bViolation> violations)
    {
        if (doc.Trailer.ContainsKey("Encrypt"))
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.1.12",
                Message = "Encryption dictionary (/Encrypt) is prohibited in PDF/A-2b."
            });
        }
    }

    private static void CheckFileId(PdfDocument doc, List<PdfA2bViolation> violations)
    {
        if (doc.Trailer["ID"] is not PdfArray idArr ||
            idArr.Count != 2 ||
            idArr[0] is not PdfString s0 ||
            idArr[1] is not PdfString s1 ||
            s0.Bytes.Length == 0 ||
            s0.Bytes.Length != s1.Bytes.Length)
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.1.3",
                Message = "Trailer must contain a file /ID array of two identical-length non-empty byte strings."
            });
        }
    }

    private static bool CheckOutputIntents(PdfDocument doc, List<PdfA2bViolation> violations)
    {
        var catalog = doc.Catalog;
        if (catalog is null)
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.2.4",
                Message = "Document is missing a /Root catalog."
            });
            return false;
        }

        if (doc.Resolve(catalog["OutputIntents"]) is not PdfArray intents || intents.Count == 0)
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.2.4",
                Message = "Catalog is missing /OutputIntents with a /GTS_PDFA1 output intent."
            });
            return false;
        }

        PdfDictionary? pdfaIntent = null;
        int? intentObjNum = null;
        foreach (var item in intents.Items)
        {
            if (doc.Resolve(item) is PdfDictionary d &&
                string.Equals(d.GetName("S"), "GTS_PDFA1", StringComparison.Ordinal))
            {
                pdfaIntent = d;
                intentObjNum = (item as PdfIndirectRef)?.ObjectNumber;
                break;
            }
        }

        if (pdfaIntent is null)
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.2.4",
                Message = "/OutputIntents does not contain an entry with /S /GTS_PDFA1."
            });
            return false;
        }

        var profileRef = pdfaIntent["DestOutputProfile"];
        if (doc.Resolve(profileRef) is not PdfStream iccStream)
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.2.4",
                Message = "PDF/A OutputIntent is missing a valid /DestOutputProfile ICC stream.",
                ObjectNumber = intentObjNum
            });
            return false;
        }

        if (!TryGetDecodedBytes(iccStream, out byte[] iccBytes))
        {
            if (!doc.Trailer.ContainsKey("Encrypt"))
            {
                violations.Add(new PdfA2bViolation
                {
                    RuleId = "PDFA-2B-6.2.4",
                    Message = "/DestOutputProfile ICC stream could not be decoded.",
                    ObjectNumber = (profileRef as PdfIndirectRef)?.ObjectNumber
                });
            }
            return false;
        }
        if (!SrgbIccProfile.TryValidateHeader(iccBytes, out int iccComponents, out string? iccError))
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.2.4",
                Message = $"Invalid /DestOutputProfile ICC profile: {iccError}",
                ObjectNumber = (profileRef as PdfIndirectRef)?.ObjectNumber
            });
            return false;
        }

        long? nValue = iccStream.Dictionary.GetInt("N");
        if (nValue != iccComponents)
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.2.4",
                Message = $"/DestOutputProfile /N ({nValue?.ToString() ?? "missing"}) does not match ICC color space component count ({iccComponents}).",
                ObjectNumber = (profileRef as PdfIndirectRef)?.ObjectNumber
            });
            return false;
        }

        return true;
    }

    private static XDocument? CheckXmpMetadata(PdfDocument doc, List<PdfA2bViolation> violations)
    {
        var catalog = doc.Catalog;
        if (catalog is null) return null;

        var metaRef = catalog["Metadata"];
        if (doc.Resolve(metaRef) is not PdfStream metaStream)
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.6.2",
                Message = "Catalog is missing required XMP /Metadata stream."
            });
            return null;
        }

        int? metaObjNum = (metaRef as PdfIndirectRef)?.ObjectNumber;

        if (!string.Equals(metaStream.Dictionary.GetName("Type"), "Metadata", StringComparison.Ordinal) ||
            !string.Equals(metaStream.Dictionary.GetName("Subtype"), "XML", StringComparison.Ordinal))
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.6.2",
                Message = "Catalog /Metadata stream must declare /Type /Metadata and /Subtype /XML.",
                ObjectNumber = metaObjNum
            });
        }

        if (metaStream.Dictionary.ContainsKey("Filter"))
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.6.2",
                Message = "Catalog /Metadata XMP stream must not be compressed (/Filter is prohibited on metadata streams).",
                ObjectNumber = metaObjNum
            });
        }

        if (!TryGetDecodedBytes(metaStream, out byte[] metaBytes))
        {
            if (!doc.Trailer.ContainsKey("Encrypt"))
            {
                violations.Add(new PdfA2bViolation
                {
                    RuleId = "PDFA-2B-6.6.2",
                    Message = "Catalog /Metadata stream could not be decoded.",
                    ObjectNumber = metaObjNum
                });
            }
            return null;
        }
        string xmlText = Encoding.UTF8.GetString(metaBytes).Trim('\0', '\uFEFF', ' ', '\r', '\n', '\t');
        XDocument xmpDoc;
        try
        {
            xmpDoc = XDocument.Parse(xmlText, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.6.2",
                Message = $"Catalog /Metadata stream contains malformed XML: {ex.Message}",
                ObjectNumber = metaObjNum
            });
            return null;
        }

        string? part = GetXmpSimpleValue(xmpDoc, PdfAIdNs + "part");
        string? conformance = GetXmpSimpleValue(xmpDoc, PdfAIdNs + "conformance");

        if (!string.Equals(part, "2", StringComparison.Ordinal))
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.6.4",
                Message = $"XMP pdfaid:part must be '2' (found '{part ?? "missing"}').",
                ObjectNumber = metaObjNum
            });
        }

        if (!string.Equals(conformance, "B", StringComparison.Ordinal))
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.6.4",
                Message = $"XMP pdfaid:conformance must be 'B' for PDF/A-2b (found '{conformance ?? "missing"}').",
                ObjectNumber = metaObjNum
            });
        }

        return xmpDoc;
    }

    private static void CheckInfoXmpSync(PdfDocument doc, XDocument xmpDoc, List<PdfA2bViolation> violations)
    {
        if (doc.Resolve(doc.Trailer["Info"]) is not PdfDictionary info)
            return;

        CompareTextProperty(info.GetString("Title"), GetXmpLangAltDefault(xmpDoc, DcNs + "title"), "Title", "dc:title", violations);
        CompareTextProperty(info.GetString("Author"), GetXmpSeqFirst(xmpDoc, DcNs + "creator"), "Author", "dc:creator", violations);
        CompareTextProperty(info.GetString("Subject"), GetXmpLangAltDefault(xmpDoc, DcNs + "description"), "Subject", "dc:description", violations);
        CompareTextProperty(info.GetString("Keywords"), GetXmpSimpleValue(xmpDoc, PdfNs + "Keywords"), "Keywords", "pdf:Keywords", violations);
        CompareTextProperty(info.GetString("Creator"), GetXmpSimpleValue(xmpDoc, XmpNs + "CreatorTool"), "Creator", "xmp:CreatorTool", violations);
        CompareTextProperty(info.GetString("Producer"), GetXmpSimpleValue(xmpDoc, PdfNs + "Producer"), "Producer", "pdf:Producer", violations);

        CompareDateProperty(info.GetString("CreationDate"), GetXmpSimpleValue(xmpDoc, XmpNs + "CreateDate"), "CreationDate", "xmp:CreateDate", violations);
        CompareDateProperty(info.GetString("ModDate"), GetXmpSimpleValue(xmpDoc, XmpNs + "ModifyDate"), "ModDate", "xmp:ModifyDate", violations);
    }

    private static void CompareTextProperty(string? infoVal, string? xmpVal, string infoKey, string xmpName, List<PdfA2bViolation> violations)
    {
        if (string.IsNullOrEmpty(infoVal) && string.IsNullOrEmpty(xmpVal))
            return;

        if (!string.Equals(infoVal, xmpVal, StringComparison.Ordinal))
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.6.2.3",
                Message = $"/Info /{infoKey} ('{infoVal ?? ""}') does not match XMP {xmpName} ('{xmpVal ?? ""}')."
            });
        }
    }

    private static void CompareDateProperty(string? infoDate, string? xmpDate, string infoKey, string xmpName, List<PdfA2bViolation> violations)
    {
        if (string.IsNullOrEmpty(infoDate) && string.IsNullOrEmpty(xmpDate))
            return;

        bool infoOk = PdfA2bProfile.TryParsePdfDate(infoDate, out var infoDto);
        DateTimeOffset xmpDto = default;
        bool xmpOk = !string.IsNullOrEmpty(xmpDate) &&
                     DateTimeOffset.TryParse(xmpDate, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out xmpDto);

        if (!infoOk || !xmpOk ||
            Math.Abs((infoDto.ToUniversalTime() - xmpDto.ToUniversalTime()).TotalSeconds) >= 1.0)
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.6.2.3",
                Message = $"/Info /{infoKey} ('{infoDate ?? ""}') is not synchronized with XMP {xmpName} ('{xmpDate ?? ""}')."
            });
        }
    }

    private static void CheckFonts(PdfDocument doc, List<PdfA2bViolation> violations)
    {
        var fonts = PdfFontAuditor.AuditFonts(doc);
        foreach (var font in fonts)
        {
            if (!font.IsEmbedded)
            {
                string pages = font.Pages.Count > 0 ? string.Join(", ", font.Pages) : "?";
                violations.Add(new PdfA2bViolation
                {
                    RuleId = "PDFA-2B-6.2.11.4",
                    Message = $"Font '{font.BaseFont}' ({font.Subtype}, pages {pages}) is not embedded. All fonts must be embedded in PDF/A-2b."
                });
            }
        }
    }

    private static void CheckForbiddenActions(PdfDocument doc, List<PdfA2bViolation> violations)
    {
        // Check Catalog /Names /JavaScript
        if (doc.Resolve(doc.Catalog?["Names"]) is PdfDictionary namesDict &&
            namesDict.ContainsKey("JavaScript"))
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.5.1",
                Message = "Catalog /Names contains a /JavaScript name tree, which is prohibited in PDF/A-2b."
            });
        }

        var reportedObjs = new HashSet<int>();
        foreach (var kv in doc.Objects)
        {
            InspectDictionaryForForbiddenActions(doc, kv.Value, kv.Key, reportedObjs, violations);
        }
    }

    private static void InspectDictionaryForForbiddenActions(
        PdfDocument doc,
        PdfObject? obj,
        int ownerObjNum,
        HashSet<int> reportedObjs,
        List<PdfA2bViolation> violations)
    {
        switch (obj)
        {
            case PdfDictionary dict:
                string? actionType = dict.GetName("S");
                if (actionType is "JavaScript" or "Launch" or "Sound" or "Movie" or "ResetForm" or "ImportData" or "Hide" or "SetOCGState" or "Rendition" or "Trans" or "GoTo3DView")
                {
                    if (reportedObjs.Add(ownerObjNum))
                    {
                        violations.Add(new PdfA2bViolation
                        {
                            RuleId = "PDFA-2B-6.5.1",
                            Message = $"Prohibited action type /{actionType} found.",
                            ObjectNumber = ownerObjNum
                        });
                    }
                }
                else if (dict.ContainsKey("JS"))
                {
                    if (reportedObjs.Add(ownerObjNum))
                    {
                        violations.Add(new PdfA2bViolation
                        {
                            RuleId = "PDFA-2B-6.5.1",
                            Message = "Prohibited JavaScript (/JS) entry found.",
                            ObjectNumber = ownerObjNum
                        });
                    }
                }

                // Recurse into direct (non-indirect) nested dictionaries/arrays
                foreach (var kv in dict.Entries)
                {
                    if (kv.Value is PdfDictionary or PdfArray)
                        InspectDictionaryForForbiddenActions(doc, kv.Value, ownerObjNum, reportedObjs, violations);
                }
                break;

            case PdfArray arr:
                foreach (var item in arr.Items)
                {
                    if (item is PdfDictionary or PdfArray)
                        InspectDictionaryForForbiddenActions(doc, item, ownerObjNum, reportedObjs, violations);
                }
                break;

            case PdfStream stm:
                InspectDictionaryForForbiddenActions(doc, stm.Dictionary, ownerObjNum, reportedObjs, violations);
                break;
        }
    }

    private static void CheckLzwFilters(PdfDocument doc, List<PdfA2bViolation> violations)
    {
        foreach (var kv in doc.Objects)
        {
            if (kv.Value is not PdfStream stm) continue;
            var filter = stm.Dictionary["Filter"];
            if (filter is PdfName single && (single.Value == "LZWDecode" || single.Value == "LZW"))
            {
                violations.Add(new PdfA2bViolation
                {
                    RuleId = "PDFA-2B-6.1.10",
                    Message = "LZWDecode stream compression is prohibited in PDF/A-2b.",
                    ObjectNumber = kv.Key
                });
            }
            else if (filter is PdfArray arr)
            {
                foreach (var item in arr.Items)
                {
                    if (item is PdfName n && (n.Value == "LZWDecode" || n.Value == "LZW"))
                    {
                        violations.Add(new PdfA2bViolation
                        {
                            RuleId = "PDFA-2B-6.1.10",
                            Message = "LZWDecode stream compression is prohibited in PDF/A-2b.",
                            ObjectNumber = kv.Key
                        });
                        break;
                    }
                }
            }
        }
    }

    private static void CheckTransparencyGroups(PdfDocument doc, bool hasValidOutputIntent, List<PdfA2bViolation> violations)
    {
        if (hasValidOutputIntent)
            return;

        foreach (var kv in doc.Objects)
        {
            PdfDictionary? dict = kv.Value switch
            {
                PdfDictionary d => d,
                PdfStream s => s.Dictionary,
                _ => null
            };
            if (dict is null) continue;

            if (doc.Resolve(dict["Group"]) is PdfDictionary group &&
                string.Equals(group.GetName("S"), "Transparency", StringComparison.Ordinal) &&
                !group.ContainsKey("CS"))
            {
                violations.Add(new PdfA2bViolation
                {
                    RuleId = "PDFA-2B-6.2.10",
                    Message = "Transparency group (/S /Transparency) is missing a blending color space (/CS) and no valid PDF/A OutputIntent is present.",
                    ObjectNumber = kv.Key
                });
            }
        }
    }

    private static void CheckEmbeddedFiles(PdfDocument doc, List<PdfA2bViolation> violations)
    {
        var checkedFileSpecs = new HashSet<int>();

        // 1. Check /Catalog /Names /EmbeddedFiles name tree
        var namesDict = doc.Resolve(doc.Catalog?["Names"]) as PdfDictionary;
        var efTree = doc.Resolve(namesDict?["EmbeddedFiles"]) as PdfDictionary;
        if (efTree is not null)
        {
            InspectEmbeddedFileNameTree(doc, efTree, checkedFileSpecs, violations);
        }

        // 2. Also scan any standalone /Filespec dictionaries with /EF
        foreach (var kv in doc.Objects)
        {
            if (kv.Value is PdfDictionary dict &&
                (string.Equals(dict.GetName("Type"), "Filespec", StringComparison.Ordinal) || dict.ContainsKey("EF")) &&
                checkedFileSpecs.Add(kv.Key))
            {
                ValidateFileSpec(doc, dict, kv.Key, violations);
            }
        }
    }

    private static void InspectEmbeddedFileNameTree(
        PdfDocument doc,
        PdfDictionary node,
        HashSet<int> checkedFileSpecs,
        List<PdfA2bViolation> violations)
    {
        if (doc.Resolve(node["Names"]) is PdfArray arr)
        {
            for (int i = 0; i + 1 < arr.Count; i += 2)
            {
                var specObj = arr[i + 1];
                int? objNum = (specObj as PdfIndirectRef)?.ObjectNumber;
                if (objNum.HasValue) checkedFileSpecs.Add(objNum.Value);
                if (doc.Resolve(specObj) is PdfDictionary fileSpec)
                {
                    ValidateFileSpec(doc, fileSpec, objNum, violations);
                }
            }
        }

        if (doc.Resolve(node["Kids"]) is PdfArray kids)
        {
            foreach (var k in kids.Items)
            {
                if (doc.Resolve(k) is PdfDictionary kd)
                    InspectEmbeddedFileNameTree(doc, kd, checkedFileSpecs, violations);
            }
        }
    }

    private static void ValidateFileSpec(PdfDocument doc, PdfDictionary fileSpec, int? objNum, List<PdfA2bViolation> violations)
    {
        if (doc.Resolve(fileSpec["EF"]) is not PdfDictionary ef)
            return;

        string fileName = fileSpec.GetString("UF") ?? fileSpec.GetString("F") ?? "(unnamed)";
        var stmRef = ef["UF"] ?? ef["F"];
        if (doc.Resolve(stmRef) is not PdfStream efStream)
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.8",
                Message = $"Embedded file '{fileName}' does not resolve to a valid stream.",
                ObjectNumber = objNum
            });
            return;
        }

        if (!TryGetDecodedBytes(efStream, out byte[] data))
        {
            if (!doc.Trailer.ContainsKey("Encrypt"))
            {
                violations.Add(new PdfA2bViolation
                {
                    RuleId = "PDFA-2B-6.8",
                    Message = $"Embedded file '{fileName}' stream could not be decoded.",
                    ObjectNumber = objNum
                });
            }
            return;
        }
        if (!IsEmbeddedPdfA(data))
        {
            violations.Add(new PdfA2bViolation
            {
                RuleId = "PDFA-2B-6.8",
                Message = $"Embedded file '{fileName}' is not a PDF/A-1 or PDF/A-2 compliant PDF (PDF/A-2b only permits embedded PDF/A files).",
                ObjectNumber = objNum
            });
        }
    }

    private static bool IsEmbeddedPdfA(byte[] data)
    {
        if (data.Length < 8) return false;
        // Must start with %PDF-
        if (data[0] != (byte)'%' || data[1] != (byte)'P' || data[2] != (byte)'D' || data[3] != (byte)'F' || data[4] != (byte)'-')
            return false;

        string latin1 = Encoding.Latin1.GetString(data);
        return latin1.Contains("http://www.aiim.org/pdfa/ns/id/", StringComparison.Ordinal) &&
               latin1.Contains("pdfaid:part", StringComparison.Ordinal);
    }

    private static void CheckAnnotations(PdfDocument doc, List<PdfA2bViolation> violations)
    {
        var pageRefs = doc.GetPageRefs();
        for (int p = 0; p < pageRefs.Count; p++)
        {
            var pageDict = doc.Resolve(pageRefs[p]) as PdfDictionary;
            if (doc.Resolve(pageDict?["Annots"]) is not PdfArray annots)
                continue;

            foreach (var item in annots.Items)
            {
                if (doc.Resolve(item) is not PdfDictionary annot)
                    continue;

                int? annotObjNum = (item as PdfIndirectRef)?.ObjectNumber;
                string subtype = annot.GetName("Subtype") ?? "(Unknown)";

                if (string.Equals(subtype, "Popup", StringComparison.Ordinal))
                    continue;

                long flags = annot.GetInt("F") ?? 0;
                bool hasPrint = (flags & 4) != 0;
                bool hasForbiddenFlags = (flags & (1 | 2 | 32)) != 0; // Invisible(1), Hidden(2), NoView(32)

                if (!hasPrint || hasForbiddenFlags)
                {
                    violations.Add(new PdfA2bViolation
                    {
                        RuleId = "PDFA-2B-6.3.1",
                        Message = $"Annotation ({subtype}, page {p + 1}) has invalid /F flags ({flags}): Print flag (4) must be set and Invisible/Hidden/NoView flags must be clear.",
                        ObjectNumber = annotObjNum
                    });
                }

                // Check appearance stream (/AP /N) for non-Link annotations with non-zero Rect
                if (!string.Equals(subtype, "Link", StringComparison.Ordinal) && HasNonZeroRect(doc, annot))
                {
                    var ap = doc.Resolve(annot["AP"]) as PdfDictionary;
                    if (ap is null || !ap.ContainsKey("N"))
                    {
                        violations.Add(new PdfA2bViolation
                        {
                            RuleId = "PDFA-2B-6.3.3",
                            Message = $"Annotation ({subtype}, page {p + 1}) is missing required /AP normal appearance (/N) stream.",
                            ObjectNumber = annotObjNum
                        });
                    }
                }
            }
        }
    }

    private static bool HasNonZeroRect(PdfDocument doc, PdfDictionary annot)
    {
        if (doc.Resolve(annot["Rect"]) is not PdfArray rect || rect.Count != 4)
            return true;
        double[] coords = rect.ToDoubleArray();
        return Math.Abs(coords[2] - coords[0]) > 1e-6 && Math.Abs(coords[3] - coords[1]) > 1e-6;
    }

    private static bool TryGetDecodedBytes(PdfStream stm, out byte[] bytes)
    {
        try
        {
            bytes = stm.GetDecodedBytes();
            return true;
        }
        catch
        {
            bytes = Array.Empty<byte>();
            return false;
        }
    }

    private static string? GetXmpSimpleValue(XDocument xmpDoc, XName elementName)
    {
        foreach (var desc in xmpDoc.Descendants(RdfNs + "Description"))
        {
            var attr = desc.Attribute(elementName);
            if (attr is not null) return attr.Value.Trim();

            var elem = desc.Element(elementName);
            if (elem is not null && !elem.HasElements)
                return elem.Value.Trim();
        }
        return null;
    }

    private static string? GetXmpLangAltDefault(XDocument xmpDoc, XName elementName)
    {
        foreach (var desc in xmpDoc.Descendants(RdfNs + "Description"))
        {
            var elem = desc.Element(elementName);
            if (elem is null) continue;
            var alt = elem.Element(RdfNs + "Alt");
            if (alt is null) return elem.Value.Trim();

            XElement? xDefault = null;
            XElement? first = null;
            foreach (var li in alt.Elements(RdfNs + "li"))
            {
                first ??= li;
                var lang = li.Attribute(XNamespace.Xml + "lang")?.Value;
                if (string.Equals(lang, "x-default", StringComparison.OrdinalIgnoreCase))
                {
                    xDefault = li;
                    break;
                }
            }
            return (xDefault ?? first)?.Value.Trim();
        }
        return null;
    }

    private static string? GetXmpSeqFirst(XDocument xmpDoc, XName elementName)
    {
        foreach (var desc in xmpDoc.Descendants(RdfNs + "Description"))
        {
            var elem = desc.Element(elementName);
            if (elem is null) continue;
            var seq = elem.Element(RdfNs + "Seq");
            if (seq is null) return elem.Value.Trim();

            var items = seq.Elements(RdfNs + "li").Select(li => li.Value.Trim()).ToList();
            return items.Count switch
            {
                0 => null,
                1 => items[0],
                _ => string.Join("; ", items)
            };
        }
        return null;
    }
}
