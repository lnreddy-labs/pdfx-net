using System.Text;
using System.Xml;
using System.Xml.Linq;
using PdfX.Core.Document;
using PdfX.Core.Syntax;

namespace PdfX.Core.Security;

public enum PdfUa1Severity
{
    Error,
    Warning
}

public sealed class PdfUa1Violation
{
    public string RuleId { get; init; } = "";
    public string Message { get; init; } = "";
    public PdfUa1Severity Severity { get; init; } = PdfUa1Severity.Error;
    public int? ObjectNumber { get; init; }

    public override string ToString() =>
        ObjectNumber.HasValue
            ? $"[{RuleId}] (obj {ObjectNumber.Value}) {Message}"
            : $"[{RuleId}] {Message}";
}

public sealed class PdfUa1ValidationResult
{
    public IReadOnlyList<PdfUa1Violation> Violations { get; init; } = Array.Empty<PdfUa1Violation>();
    public bool IsCompliant => Violations.All(v => v.Severity != PdfUa1Severity.Error);
}

/// <summary>
/// Structural and semantic validator for PDF/UA-1 (ISO 14289-1) and ISO 32000-2 §14.7–14.9 accessibility rules.
/// Reflection-free and AOT/trim-compatible.
/// </summary>
public static class PdfUa1Validator
{
    private static readonly XNamespace RdfNs = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace PdfUaIdNs = "http://www.aiim.org/pdfua/ns/id/";
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";

    public static PdfUa1ValidationResult Validate(PdfDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var violations = new List<PdfUa1Violation>();

        var catalog = doc.Catalog;
        if (catalog is null)
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-1",
                Message = "Document is missing a /Root catalog."
            });
            return new PdfUa1ValidationResult { Violations = violations };
        }

        CheckMarkInfo(doc, catalog, violations);
        var (structTreeRoot, structTreeRootObjNum) = CheckStructTreeRoot(doc, catalog, violations);
        CheckXmpMetadata(doc, catalog, violations);
        CheckViewerPreferences(doc, catalog, violations);
        CheckLanguage(doc, catalog, violations);

        if (structTreeRoot is not null)
        {
            var roleMap = ReadRoleMap(doc, structTreeRoot);
            int lastHeadingLevel = 0;
            var visited = new HashSet<int>();
            if (structTreeRootObjNum.HasValue)
                visited.Add(structTreeRootObjNum.Value);

            TraverseStructureChildren(doc, structTreeRoot["K"], roleMap, visited, ref lastHeadingLevel, violations);
        }

        var pageStructParents = CheckPages(doc, structTreeRoot is not null, violations);
        if (structTreeRoot is not null && pageStructParents.Count > 0)
        {
            CheckParentTree(doc, structTreeRoot, structTreeRootObjNum, pageStructParents, violations);
        }

        return new PdfUa1ValidationResult { Violations = violations };
    }

    private static void CheckMarkInfo(PdfDocument doc, PdfDictionary catalog, List<PdfUa1Violation> violations)
    {
        var markInfoObj = catalog["MarkInfo"];
        int? objNum = (markInfoObj as PdfIndirectRef)?.ObjectNumber;
        if (doc.Resolve(markInfoObj) is not PdfDictionary markInfo)
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-1",
                Message = "Catalog is missing required /MarkInfo dictionary with /Marked true."
            });
            return;
        }

        if (doc.Resolve(markInfo["Marked"]) is not PdfBool marked || !marked.Value)
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-1",
                Message = "Catalog /MarkInfo must set /Marked true.",
                ObjectNumber = objNum
            });
        }
    }

    private static (PdfDictionary? StructTreeRoot, int? ObjNum) CheckStructTreeRoot(
        PdfDocument doc,
        PdfDictionary catalog,
        List<PdfUa1Violation> violations)
    {
        var stObj = catalog["StructTreeRoot"];
        int? stObjNum = (stObj as PdfIndirectRef)?.ObjectNumber;
        if (doc.Resolve(stObj) is not PdfDictionary structTreeRoot)
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-2",
                Message = "Catalog is missing required /StructTreeRoot dictionary."
            });
            return (null, null);
        }

        if (!string.Equals(structTreeRoot.GetName("Type"), "StructTreeRoot", StringComparison.Ordinal))
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-2",
                Message = "/StructTreeRoot dictionary must declare /Type /StructTreeRoot.",
                ObjectNumber = stObjNum
            });
        }

        var kidsObj = doc.Resolve(structTreeRoot["K"]);
        bool hasNonEmptyK = kidsObj switch
        {
            PdfDictionary => true,
            PdfArray arr => arr.Count > 0,
            _ => false
        };

        if (!hasNonEmptyK)
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-2",
                Message = "/StructTreeRoot must contain a non-empty /K structure hierarchy.",
                ObjectNumber = stObjNum
            });
        }

        return (structTreeRoot, stObjNum);
    }

    private static void CheckXmpMetadata(PdfDocument doc, PdfDictionary catalog, List<PdfUa1Violation> violations)
    {
        var metaRef = catalog["Metadata"];
        int? metaObjNum = (metaRef as PdfIndirectRef)?.ObjectNumber;
        if (doc.Resolve(metaRef) is not PdfStream metaStream)
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-3",
                Message = "Catalog is missing required XMP /Metadata stream with pdfuaid:part=1 and dc:title."
            });
            return;
        }

        if (!string.Equals(metaStream.Dictionary.GetName("Type"), "Metadata", StringComparison.Ordinal) ||
            !string.Equals(metaStream.Dictionary.GetName("Subtype"), "XML", StringComparison.Ordinal))
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-3",
                Message = "Catalog /Metadata stream must declare /Type /Metadata and /Subtype /XML.",
                ObjectNumber = metaObjNum
            });
        }

        if (!TryGetDecodedBytes(metaStream, out byte[] metaBytes))
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-3",
                Message = "Catalog /Metadata XMP stream could not be decoded.",
                ObjectNumber = metaObjNum
            });
            return;
        }

        string xmlText = Encoding.UTF8.GetString(metaBytes).Trim('\0', '\uFEFF', ' ', '\r', '\n', '\t');
        XDocument xmpDoc;
        try
        {
            xmpDoc = XDocument.Parse(xmlText, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-3",
                Message = $"Catalog /Metadata stream contains malformed XML: {ex.Message}",
                ObjectNumber = metaObjNum
            });
            return;
        }

        string? uaPart = GetXmpSimpleValue(xmpDoc, PdfUaIdNs + "part");
        if (!string.Equals(uaPart, "1", StringComparison.Ordinal))
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-3",
                Message = $"XMP pdfuaid:part must be '1' in namespace '{PdfUaIdNs.NamespaceName}' (found '{uaPart ?? "missing"}').",
                ObjectNumber = metaObjNum
            });
        }

        string? title = GetXmpLangAltDefault(xmpDoc, DcNs + "title") ?? GetXmpSimpleValue(xmpDoc, DcNs + "title");
        if (string.IsNullOrWhiteSpace(title))
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-3",
                Message = "XMP metadata must contain a non-empty dc:title.",
                ObjectNumber = metaObjNum
            });
        }
    }

    private static void CheckViewerPreferences(PdfDocument doc, PdfDictionary catalog, List<PdfUa1Violation> violations)
    {
        var vpObj = catalog["ViewerPreferences"];
        int? vpObjNum = (vpObj as PdfIndirectRef)?.ObjectNumber;
        if (doc.Resolve(vpObj) is not PdfDictionary vp ||
            doc.Resolve(vp["DisplayDocTitle"]) is not PdfBool displayTitle ||
            !displayTitle.Value)
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.1-4",
                Message = "Catalog /ViewerPreferences must exist and set /DisplayDocTitle true.",
                ObjectNumber = vpObjNum
            });
        }
    }

    private static void CheckLanguage(PdfDocument doc, PdfDictionary catalog, List<PdfUa1Violation> violations)
    {
        var langObj = doc.Resolve(catalog["Lang"]);
        string? lang = (langObj as PdfString)?.DecodeText()?.Trim();
        if (string.IsNullOrWhiteSpace(lang) || !IsValidBcp47Tag(lang))
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.2-1",
                Message = $"Catalog /Lang must be a non-empty valid BCP-47 language tag (found '{lang ?? "missing"}')."
            });
        }
    }

    private static Dictionary<string, string> ReadRoleMap(PdfDocument doc, PdfDictionary structTreeRoot)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (doc.Resolve(structTreeRoot["RoleMap"]) is PdfDictionary roleMapDict)
        {
            foreach (var kv in roleMapDict.Entries)
            {
                if (doc.Resolve(kv.Value) is PdfName targetName)
                    map[kv.Key] = targetName.Value;
            }
        }
        return map;
    }

    private static string ResolveRole(string role, Dictionary<string, string> roleMap)
    {
        string current = role;
        int hops = 0;
        while (hops++ < 16 && roleMap.TryGetValue(current, out string? mapped) && !string.Equals(mapped, current, StringComparison.Ordinal))
        {
            current = mapped;
        }
        return current;
    }

    private static void TraverseStructureChildren(
        PdfDocument doc,
        PdfObject? nodeObj,
        Dictionary<string, string> roleMap,
        HashSet<int> visited,
        ref int lastHeadingLevel,
        List<PdfUa1Violation> violations)
    {
        if (nodeObj is null) return;

        int? objNum = (nodeObj as PdfIndirectRef)?.ObjectNumber;
        if (objNum.HasValue && !visited.Add(objNum.Value))
            return;

        var resolved = doc.Resolve(nodeObj);
        switch (resolved)
        {
            case PdfArray arr:
                foreach (var item in arr.Items)
                    TraverseStructureChildren(doc, item, roleMap, visited, ref lastHeadingLevel, violations);
                break;

            case PdfDictionary elem:
            {
                // Skip MCR / OBJR dictionaries (which have /Type /MCR or /Type /OBJR and no /S)
                string? rawRole = elem.GetName("S");
                if (!string.IsNullOrEmpty(rawRole))
                {
                    string role = ResolveRole(rawRole, roleMap);

                    // PDFUA-7.3-1: Every /Figure must have non-empty /Alt or /ActualText
                    if (string.Equals(role, "Figure", StringComparison.Ordinal))
                    {
                        string? alt = (doc.Resolve(elem["Alt"]) as PdfString)?.DecodeText();
                        string? actualText = (doc.Resolve(elem["ActualText"]) as PdfString)?.DecodeText();
                        if (string.IsNullOrWhiteSpace(alt) && string.IsNullOrWhiteSpace(actualText))
                        {
                            violations.Add(new PdfUa1Violation
                            {
                                RuleId = "PDFUA-7.3-1",
                                Message = "/Figure structure element is missing required non-empty /Alt or /ActualText description.",
                                ObjectNumber = objNum
                            });
                        }
                    }

                    // PDFUA-7.4-1: Heading hierarchy (/H1../H6) must not skip levels
                    if (TryParseHeadingLevel(role, out int level))
                    {
                        if (lastHeadingLevel > 0 && level > lastHeadingLevel + 1)
                        {
                            violations.Add(new PdfUa1Violation
                            {
                                RuleId = "PDFUA-7.4-1",
                                Message = $"Heading hierarchy skips level(s): /{role} follows /H{lastHeadingLevel}.",
                                Severity = PdfUa1Severity.Error,
                                ObjectNumber = objNum
                            });
                        }
                        else if (lastHeadingLevel == 0 && level > 1)
                        {
                            violations.Add(new PdfUa1Violation
                            {
                                RuleId = "PDFUA-7.4-1",
                                Message = $"Document heading hierarchy starts at /{role} instead of /H1.",
                                Severity = PdfUa1Severity.Warning,
                                ObjectNumber = objNum
                            });
                        }
                        lastHeadingLevel = level;
                    }
                }

                if (elem.ContainsKey("K"))
                    TraverseStructureChildren(doc, elem["K"], roleMap, visited, ref lastHeadingLevel, violations);
                break;
            }
        }
    }

    private static List<(int PageIndex, int PageObjNum, long StructParentsKey)> CheckPages(
        PdfDocument doc,
        bool hasStructTree,
        List<PdfUa1Violation> violations)
    {
        var pageStructParents = new List<(int PageIndex, int PageObjNum, long StructParentsKey)>();
        var pageRefs = doc.GetPageRefs();

        for (int i = 0; i < pageRefs.Count; i++)
        {
            var pageRef = pageRefs[i];
            if (doc.Resolve(pageRef) is not PdfDictionary pageDict)
                continue;

            string? tabs = pageDict.GetName("Tabs");
            if (!string.Equals(tabs, "S", StringComparison.Ordinal))
            {
                violations.Add(new PdfUa1Violation
                {
                    RuleId = "PDFUA-7.5-1",
                    Message = $"Page {i + 1} must set /Tabs /S for structure tab order (found '{tabs ?? "missing"}').",
                    ObjectNumber = pageRef.ObjectNumber
                });
            }

            if (doc.Resolve(pageDict["StructParents"]) is PdfInt spInt && spInt.Value >= 0)
            {
                pageStructParents.Add((i, pageRef.ObjectNumber, spInt.Value));
            }
            else if (hasStructTree)
            {
                violations.Add(new PdfUa1Violation
                {
                    RuleId = "PDFUA-7.5-1",
                    Message = $"Page {i + 1} is missing required non-negative integer /StructParents entry.",
                    ObjectNumber = pageRef.ObjectNumber
                });
            }
        }

        return pageStructParents;
    }

    private static void CheckParentTree(
        PdfDocument doc,
        PdfDictionary structTreeRoot,
        int? structTreeRootObjNum,
        List<(int PageIndex, int PageObjNum, long StructParentsKey)> pageStructParents,
        List<PdfUa1Violation> violations)
    {
        var ptObj = structTreeRoot["ParentTree"];
        int? ptObjNum = (ptObj as PdfIndirectRef)?.ObjectNumber ?? structTreeRootObjNum;
        if (doc.Resolve(ptObj) is not PdfDictionary parentTree)
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.18-1",
                Message = "/StructTreeRoot is missing required /ParentTree number tree for page /StructParents references.",
                ObjectNumber = ptObjNum
            });
            return;
        }

        var keys = new HashSet<long>();
        var visited = new HashSet<int>();
        if (ptObj is PdfIndirectRef ptRef)
            visited.Add(ptRef.ObjectNumber);

        CollectNumberTreeKeys(doc, parentTree, keys, visited);

        if (keys.Count == 0)
        {
            violations.Add(new PdfUa1Violation
            {
                RuleId = "PDFUA-7.18-1",
                Message = "/StructTreeRoot /ParentTree number tree contains no /Nums entries.",
                ObjectNumber = ptObjNum
            });
            return;
        }

        foreach (var (pageIndex, pageObjNum, key) in pageStructParents)
        {
            if (!keys.Contains(key))
            {
                violations.Add(new PdfUa1Violation
                {
                    RuleId = "PDFUA-7.18-1",
                    Message = $"Page {pageIndex + 1} /StructParents key ({key}) is not present in /StructTreeRoot /ParentTree.",
                    ObjectNumber = pageObjNum
                });
            }
        }
    }

    private static void CollectNumberTreeKeys(PdfDocument doc, PdfDictionary node, HashSet<long> keys, HashSet<int> visited)
    {
        if (doc.Resolve(node["Nums"]) is PdfArray nums)
        {
            for (int i = 0; i + 1 < nums.Count; i += 2)
            {
                if (doc.Resolve(nums[i]) is PdfInt keyInt)
                    keys.Add(keyInt.Value);
            }
        }

        if (doc.Resolve(node["Kids"]) is PdfArray kids)
        {
            foreach (var item in kids.Items)
            {
                if (item is PdfIndirectRef ir && !visited.Add(ir.ObjectNumber))
                    continue;
                if (doc.Resolve(item) is PdfDictionary child)
                    CollectNumberTreeKeys(doc, child, keys, visited);
            }
        }
    }

    private static bool TryParseHeadingLevel(string role, out int level)
    {
        if (role.Length == 2 && role[0] == 'H' && role[1] >= '1' && role[1] <= '6')
        {
            level = role[1] - '0';
            return true;
        }
        level = 0;
        return false;
    }

    private static bool IsValidBcp47Tag(string tag)
    {
        if (tag.Length < 2) return false;
        string[] parts = tag.Split('-');
        if (parts.Length == 0) return false;

        // Primary language subtag: 2-3 ASCII letters (or single 'i'/'x' for grandfathered/private)
        string primary = parts[0];
        if (primary.Length < 2 || primary.Length > 3)
            return false;
        foreach (char c in primary)
        {
            if (!char.IsAsciiLetter(c))
                return false;
        }

        for (int i = 1; i < parts.Length; i++)
        {
            string sub = parts[i];
            if (sub.Length == 0 || sub.Length > 8)
                return false;
            foreach (char c in sub)
            {
                if (!char.IsAsciiLetterOrDigit(c))
                    return false;
            }
        }

        return true;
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
}
