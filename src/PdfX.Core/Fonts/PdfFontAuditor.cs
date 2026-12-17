using PdfX.Core.Document;
using PdfX.Core.Syntax;

namespace PdfX.Core.Fonts;

public sealed class FontAuditEntry
{
    public string Alias { get; init; } = "";
    public string BaseFont { get; init; } = "";
    public string Subtype { get; init; } = "";
    public string Encoding { get; init; } = "Default";
    public bool IsStandard14 { get; init; }
    public bool IsEmbedded { get; init; }
    public bool IsSubset { get; init; }
    public List<int> Pages { get; } = [];
    public string Status { get; set; } = "OK";
}

/// <summary>
/// Scans all page /Resources /Font dictionaries to audit font embedding, subsetting, and PDF/A readiness.
/// </summary>
public static class PdfFontAuditor
{
    private static readonly HashSet<string> Standard14 = new(StringComparer.Ordinal)
    {
        "Courier", "Courier-Bold", "Courier-Oblique", "Courier-BoldOblique",
        "Helvetica", "Helvetica-Bold", "Helvetica-Oblique", "Helvetica-BoldOblique",
        "Times-Roman", "Times-Bold", "Times-Italic", "Times-BoldItalic",
        "Symbol", "ZapfDingbats"
    };

    public static List<FontAuditEntry> AuditFonts(PdfDocument doc)
    {
        var map = new Dictionary<string, FontAuditEntry>(StringComparer.Ordinal);
        var pageRefs = doc.GetPageRefs();

        for (int p = 0; p < pageRefs.Count; p++)
        {
            var pageDict = doc.Resolve(pageRefs[p]) as PdfDictionary;
            var resources = doc.Resolve(pageDict?["Resources"]) as PdfDictionary;
            var fonts = doc.Resolve(resources?["Font"]) as PdfDictionary;
            if (fonts is null) continue;

            foreach (var kv in fonts.Entries)
            {
                if (doc.Resolve(kv.Value) is not PdfDictionary fd) continue;
                string baseFont = fd.GetName("BaseFont") ?? kv.Key;
                string subtype = fd.GetName("Subtype") ?? "Type1";
                string key = $"{baseFont}|{subtype}";

                if (!map.TryGetValue(key, out var entry))
                {
                    bool isStd14 = Standard14.Contains(baseFont);
                    bool isSubset = IsSubsetPrefix(baseFont);
                    bool isEmbedded = HasEmbeddedFontFile(doc, fd);
                    string enc = fd["Encoding"] switch
                    {
                        PdfName n => n.Value,
                        PdfDictionary => "CustomDict",
                        _ => "BuiltIn"
                    };

                    string status = isEmbedded
                        ? (isSubset ? "Embedded (Subset)" : "Embedded (Full)")
                        : (isStd14 ? "Standard 14 (Unembedded)" : "WARNING: Non-Standard Unembedded");

                    entry = new FontAuditEntry
                    {
                        Alias = kv.Key,
                        BaseFont = baseFont,
                        Subtype = subtype,
                        Encoding = enc,
                        IsStandard14 = isStd14,
                        IsEmbedded = isEmbedded,
                        IsSubset = isSubset,
                        Status = status
                    };
                    map[key] = entry;
                }

                if (!entry.Pages.Contains(p + 1))
                    entry.Pages.Add(p + 1);
            }
        }

        return map.Values.OrderBy(e => e.BaseFont, StringComparer.Ordinal).ToList();
    }

    private static bool HasEmbeddedFontFile(PdfDocument doc, PdfDictionary fontDict)
    {
        var descriptor = doc.Resolve(fontDict["FontDescriptor"]) as PdfDictionary;
        if (descriptor is not null && (descriptor.ContainsKey("FontFile") || descriptor.ContainsKey("FontFile2") || descriptor.ContainsKey("FontFile3")))
            return true;

        // Type0 composite fonts store descriptor inside /DescendantFonts
        if (doc.Resolve(fontDict["DescendantFonts"]) is PdfArray descendants)
        {
            foreach (var d in descendants.Items)
            {
                if (doc.Resolve(d) is PdfDictionary cid && HasEmbeddedFontFile(doc, cid))
                    return true;
            }
        }
        return false;
    }

    private static bool IsSubsetPrefix(string baseFont)
    {
        if (baseFont.Length <= 7 || baseFont[6] != '+') return false;
        for (int i = 0; i < 6; i++)
            if (baseFont[i] < 'A' || baseFont[i] > 'Z') return false;
        return true;
    }
}
