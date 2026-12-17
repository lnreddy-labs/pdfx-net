using System.Globalization;
using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Syntax;

namespace PdfX.Core.Forms;

public sealed class AcroFormFieldInfo
{
    public string Name { get; init; } = "";
    public string FieldType { get; init; } = "Tx";
    public string Value { get; init; } = "";
    public double[] Rect { get; init; } = [0, 0, 0, 0];
    public int ObjectNumber { get; init; }
}

public static class PdfAcroForm
{
    public static List<AcroFormFieldInfo> ListFields(PdfDocument doc)
    {
        var results = new List<AcroFormFieldInfo>();
        var acro = doc.Resolve(doc.Catalog?["AcroForm"]) as PdfDictionary;
        if (acro is null) return results;

        if (doc.Resolve(acro["Fields"]) is PdfArray fields)
        {
            foreach (var item in fields.Items)
                TraverseField(doc, item, "", results);
        }
        return results;
    }

    public static int FillFields(PdfDocument doc, IReadOnlyDictionary<string, string> values, bool flatten = false)
    {
        var acro = doc.Resolve(doc.Catalog?["AcroForm"]) as PdfDictionary;
        if (acro is null) return 0;

        int updated = 0;
        var flattenedOverlays = new List<(int PageIdx, string Ops)>();

        if (doc.Resolve(acro["Fields"]) is PdfArray fields)
        {
            foreach (var item in fields.Items)
                updated += FillRecursive(doc, item, "", values, flatten, flattenedOverlays);
        }

        if (flatten)
        {
            foreach (var (pageIdx, ops) in flattenedOverlays)
                doc.AppendPageContent(pageIdx, ops);

            doc.Catalog?.Remove("AcroForm");
            foreach (var pageRef in doc.GetPageRefs())
            {
                if (doc.Resolve(pageRef) is PdfDictionary pageDict && doc.Resolve(pageDict["Annots"]) is PdfArray annots)
                {
                    annots.Items.RemoveAll(a =>
                        doc.Resolve(a) is PdfDictionary ad && ad.GetName("Subtype") == "Widget");
                }
            }
        }
        else
        {
            acro["NeedAppearances"] = PdfBool.True;
        }

        return updated;
    }

    public static void AddTextField(
        PdfDocument doc,
        int pageIndex,
        string fieldName,
        double x, double y, double width, double height,
        string defaultValue = "")
    {
        var pageRefs = doc.GetPageRefs();
        var pageRef = pageRefs[pageIndex];
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;

        var widget = new PdfDictionary();
        widget.SetName("Type", "Annot");
        widget.SetName("Subtype", "Widget");
        widget.SetName("FT", "Tx");
        widget.SetString("T", fieldName);
        widget.SetString("V", defaultValue);
        widget.SetString("DA", "/Helv 11 Tf 0 0 0 rg");
        widget["Rect"] = new PdfArray(new PdfReal(x), new PdfReal(y), new PdfReal(x + width), new PdfReal(y + height));
        widget["P"] = pageRef;

        var widgetRef = doc.AddObject(widget);

        var annots = doc.Resolve(pageDict["Annots"]) as PdfArray;
        if (annots is null)
        {
            annots = new PdfArray();
            pageDict["Annots"] = annots;
        }
        annots.Add(widgetRef);

        var acro = doc.Resolve(doc.Catalog!["AcroForm"]) as PdfDictionary;
        if (acro is null)
        {
            acro = new PdfDictionary();
            acro["Fields"] = new PdfArray();
            acro["NeedAppearances"] = PdfBool.True;
            doc.Catalog["AcroForm"] = doc.AddObject(acro);
        }

        var fields = (PdfArray)doc.Resolve(acro["Fields"])!;
        fields.Add(widgetRef);
    }

    private static void TraverseField(PdfDocument doc, PdfObject fieldObj, string prefix, List<AcroFormFieldInfo> acc)
    {
        int objNum = fieldObj is PdfIndirectRef ir ? ir.ObjectNumber : 0;
        if (doc.Resolve(fieldObj) is not PdfDictionary dict) return;

        string part = dict.GetString("T") ?? "";
        string fullName = string.IsNullOrEmpty(prefix) ? part : string.IsNullOrEmpty(part) ? prefix : $"{prefix}.{part}";

        if (doc.Resolve(dict["Kids"]) is PdfArray kids && kids.Count > 0 && dict["FT"] is null)
        {
            foreach (var k in kids.Items) TraverseField(doc, k, fullName, acc);
            return;
        }

        string ft = dict.GetName("FT") ?? "Tx";
        string val = dict["V"] switch
        {
            PdfString s => s.DecodeText(),
            PdfName n => n.Value,
            _ => ""
        };
        double[] rect = doc.Resolve(dict["Rect"]) is PdfArray r && r.Count == 4 ? r.ToDoubleArray() : [0, 0, 0, 0];

        acc.Add(new AcroFormFieldInfo
        {
            Name = fullName,
            FieldType = ft,
            Value = val,
            Rect = rect,
            ObjectNumber = objNum
        });
    }

    private static int FillRecursive(
        PdfDocument doc,
        PdfObject fieldObj,
        string prefix,
        IReadOnlyDictionary<string, string> values,
        bool flatten,
        List<(int PageIdx, string Ops)> flattenedOverlays)
    {
        if (doc.Resolve(fieldObj) is not PdfDictionary dict) return 0;

        string part = dict.GetString("T") ?? "";
        string fullName = string.IsNullOrEmpty(prefix) ? part : string.IsNullOrEmpty(part) ? prefix : $"{prefix}.{part}";

        if (doc.Resolve(dict["Kids"]) is PdfArray kids && kids.Count > 0 && dict["FT"] is null)
        {
            int count = 0;
            foreach (var k in kids.Items) count += FillRecursive(doc, k, fullName, values, flatten, flattenedOverlays);
            return count;
        }

        if (!values.TryGetValue(fullName, out var newValue)) return 0;

        string ft = dict.GetName("FT") ?? "Tx";
        if (ft == "Btn")
        {
            bool checkedVal = newValue.Equals("true", StringComparison.OrdinalIgnoreCase)
                           || newValue.Equals("yes", StringComparison.OrdinalIgnoreCase)
                           || newValue == "1";
            dict.SetName("V", checkedVal ? "Yes" : "Off");
            dict.SetName("AS", checkedVal ? "Yes" : "Off");
        }
        else
        {
            dict.SetString("V", newValue);
        }

        double[] rect = doc.Resolve(dict["Rect"]) is PdfArray r && r.Count == 4 ? r.ToDoubleArray() : [0, 0, 120, 20];
        double w = Math.Max(10, rect[2] - rect[0]);
        double h = Math.Max(10, rect[3] - rect[1]);

        var apDict = new PdfDictionary();
        apDict.SetName("Type", "XObject");
        apDict.SetName("Subtype", "Form");
        apDict["BBox"] = new PdfArray(new PdfReal(0), new PdfReal(0), new PdfReal(w), new PdfReal(h));
        string apOps = $"/Tx BMC q BT /F1 10 Tf 0.08 0.1 0.14 rg 3 {F(Math.Max(2, h * 0.28))} Td ({PdfPageOperations.EscapePdf(newValue)}) Tj ET Q EMC";
        var apStream = new PdfStream(apDict, Encoding.Latin1.GetBytes(apOps));
        apStream.SetUncompressedBytes(Encoding.Latin1.GetBytes(apOps), compress: true);

        var apContainer = new PdfDictionary();
        apContainer["N"] = doc.AddObject(apStream);
        dict["AP"] = apContainer;

        if (flatten)
        {
            int pageIdx = ResolveFieldPageIndex(doc, dict);
            var font = doc.EnsureStandardFont(pageIdx, "Helvetica");
            string drawOps = $"0.08 0.1 0.14 rg BT {font} 10.5 Tf {F(rect[0] + 3)} {F(rect[1] + Math.Max(3, h * 0.28))} Td ({PdfPageOperations.EscapePdf(newValue)}) Tj ET";
            flattenedOverlays.Add((pageIdx, drawOps));
        }

        return 1;
    }

    private static int ResolveFieldPageIndex(PdfDocument doc, PdfDictionary fieldDict)
    {
        if (fieldDict["P"] is PdfIndirectRef pRef)
        {
            var pages = doc.GetPageRefs();
            for (int i = 0; i < pages.Count; i++)
                if (pages[i].ObjectNumber == pRef.ObjectNumber) return i;
        }
        return 0;
    }

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
