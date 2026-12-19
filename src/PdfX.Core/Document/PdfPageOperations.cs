using System.Globalization;
using System.Text;
using PdfX.Core.Syntax;

namespace PdfX.Core.Document;

public sealed class StampOptions
{
    public string? WatermarkText { get; set; }
    public string? HeaderText { get; set; }
    public string? FooterText { get; set; }
    public string? BatesPrefix { get; set; }
    public int BatesStart { get; set; } = 1;
    public int BatesDigits { get; set; } = 6;
    public double FontSize { get; set; } = 42;
    public double AngleDegrees { get; set; } = 35;
    public (double R, double G, double B) Color { get; set; } = (0.78, 0.22, 0.22);
}

public sealed class MergeOptions
{
    public IReadOnlyList<string>? DocumentNames { get; set; }
    public bool CreateDocumentBookmarks { get; set; } = true;
    public bool PreserveSourceBookmarks { get; set; } = true;
    public bool PreserveAcroForms { get; set; } = true;
    public bool PreserveLayers { get; set; } = true;
    public bool PreserveAttachments { get; set; } = true;
    public bool RewriteInternalLinks { get; set; } = true;
}

/// <summary>
/// Lossless structural PDF operations: Merge, Extract, Split, Rotate, Crop, Watermark &amp; Bates stamping.
/// Preserves nested bookmarks, internal links, interactive AcroForm fields, OCG layers, and embedded attachments.
/// </summary>
public static class PdfPageOperations
{
    public static PdfDocument Merge(IReadOnlyList<PdfDocument> sources, MergeOptions? options = null)
    {
        options ??= new MergeOptions();
        var target = PdfDocument.Create();

        var topOutlineRefs = new List<PdfIndirectRef>();
        var mergedFormFields = new PdfArray();
        var usedFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int sIdx = 0; sIdx < sources.Count; sIdx++)
        {
            var src = sources[sIdx];
            var allIndices = Enumerable.Range(0, src.PageCount).ToArray();
            var (pageMap, idMap) = ImportPagesInternal(src, target, allIndices, options.RewriteInternalLinks);

            if (options.CreateDocumentBookmarks && pageMap.Count > 0)
            {
                string docTitle = options.DocumentNames is not null && sIdx < options.DocumentNames.Count && !string.IsNullOrWhiteSpace(options.DocumentNames[sIdx])
                    ? options.DocumentNames[sIdx]
                    : src.GetMetadata().Title ?? $"Document {sIdx + 1}";

                var firstImportedPage = pageMap[src.GetPageRefs()[0].ObjectNumber];
                var parentOutline = new PdfDictionary();
                parentOutline.SetString("Title", docTitle);
                parentOutline["Dest"] = new PdfArray(firstImportedPage, new PdfName("Fit"));
                var parentOutlineRef = target.AddObject(parentOutline);

                if (options.PreserveSourceBookmarks)
                {
                    var childRefs = CloneOutlineTree(src, target, parentOutlineRef, pageMap);
                    if (childRefs.Count > 0)
                    {
                        parentOutline["First"] = childRefs[0];
                        parentOutline["Last"] = childRefs[^1];
                        parentOutline.SetInt("Count", childRefs.Count);
                    }
                }
                topOutlineRefs.Add(parentOutlineRef);
            }

            if (options.PreserveAcroForms)
                MergeAcroFormFields(src, target, idMap, mergedFormFields, usedFieldNames, sIdx + 1);

            if (options.PreserveLayers)
                MergeLayers(src, target, idMap);

            if (options.PreserveAttachments)
                MergeAttachments(src, target, idMap);
        }

        if (topOutlineRefs.Count > 0)
            AttachRootOutlines(target, topOutlineRefs);

        if (mergedFormFields.Count > 0 && target.Catalog is not null)
        {
            var acro = new PdfDictionary();
            acro["Fields"] = mergedFormFields;
            acro["NeedAppearances"] = PdfBool.True;
            target.Catalog["AcroForm"] = target.AddObject(acro);
        }

        return target;
    }

    public static PdfDocument ExtractPages(PdfDocument source, IReadOnlyList<int> zeroBasedIndices, MergeOptions? options = null)
    {
        options ??= new MergeOptions { CreateDocumentBookmarks = false };
        var target = PdfDocument.Create();
        var (pageMap, idMap) = ImportPagesInternal(source, target, zeroBasedIndices, options.RewriteInternalLinks);
        target.SetMetadata(source.GetMetadata());

        if (options.PreserveSourceBookmarks && pageMap.Count > 0)
        {
            var outlinesRoot = new PdfDictionary();
            outlinesRoot.SetName("Type", "Outlines");
            var rootRef = target.AddObject(outlinesRoot);
            var kids = CloneOutlineTree(source, target, rootRef, pageMap);
            if (kids.Count > 0)
            {
                outlinesRoot["First"] = kids[0];
                outlinesRoot["Last"] = kids[^1];
                outlinesRoot.SetInt("Count", kids.Count);
                target.Catalog!["Outlines"] = rootRef;
            }
        }

        if (options.PreserveAcroForms)
        {
            var fields = new PdfArray();
            MergeAcroFormFields(source, target, idMap, fields, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 1);
            if (fields.Count > 0)
            {
                var acro = new PdfDictionary();
                acro["Fields"] = fields;
                acro["NeedAppearances"] = PdfBool.True;
                target.Catalog!["AcroForm"] = target.AddObject(acro);
            }
        }

        if (options.PreserveLayers)
            MergeLayers(source, target, idMap);

        if (options.PreserveAttachments)
            MergeAttachments(source, target, idMap);

        return target;
    }

    public static List<PdfDocument> Split(PdfDocument source, int pagesPerChunk = 1)
    {
        pagesPerChunk = Math.Max(1, pagesPerChunk);
        var chunks = new List<PdfDocument>();
        int total = source.PageCount;
        for (int i = 0; i < total; i += pagesPerChunk)
        {
            var indices = new List<int>();
            for (int j = i; j < Math.Min(total, i + pagesPerChunk); j++)
                indices.Add(j);
            chunks.Add(ExtractPages(source, indices));
        }
        return chunks;
    }

    public static void RotatePages(PdfDocument doc, int degreesDelta, IReadOnlyList<int>? pageIndices = null)
    {
        var refs = doc.GetPageRefs();
        var targets = pageIndices ?? Enumerable.Range(0, refs.Count).ToArray();
        foreach (int idx in targets)
        {
            if (idx < 0 || idx >= refs.Count) continue;
            if (doc.Resolve(refs[idx]) is PdfDictionary page)
            {
                int current = (int)(page.GetInt("Rotate") ?? 0);
                int next = ((current + degreesDelta) % 360 + 360) % 360;
                page.SetInt("Rotate", next);
                doc.MarkDirty(refs[idx]);
            }
        }
    }

    public static void CropPage(PdfDocument doc, int pageIndex, double x, double y, double width, double height)
    {
        var refs = doc.GetPageRefs();
        if (pageIndex < 0 || pageIndex >= refs.Count) return;
        if (doc.Resolve(refs[pageIndex]) is PdfDictionary page)
        {
            page["CropBox"] = new PdfArray(
                new PdfReal(x), new PdfReal(y),
                new PdfReal(x + width), new PdfReal(y + height));
            doc.MarkDirty(refs[pageIndex]);
        }
    }

    public static void ApplyStamp(PdfDocument doc, StampOptions options)
    {
        var pages = doc.GetPagesInfo();
        int total = pages.Count;

        for (int i = 0; i < total; i++)
        {
            var info = pages[i];
            var font = doc.EnsureStandardFont(i, "Helvetica-Bold");
            var sb = new StringBuilder();
            string r = options.Color.R.ToString("0.###", CultureInfo.InvariantCulture);
            string g = options.Color.G.ToString("0.###", CultureInfo.InvariantCulture);
            string b = options.Color.B.ToString("0.###", CultureInfo.InvariantCulture);

            if (!string.IsNullOrWhiteSpace(options.WatermarkText))
            {
                double rad = options.AngleDegrees * Math.PI / 180.0;
                double cos = Math.Cos(rad);
                double sin = Math.Sin(rad);
                double cx = info.Width * 0.22;
                double cy = info.Height * 0.42;
                sb.AppendLine($"q {r} {g} {b} rg BT {font} {F(options.FontSize)} Tf");
                sb.AppendLine($"{F(cos)} {F(sin)} {F(-sin)} {F(cos)} {F(cx)} {F(cy)} Tm");
                sb.AppendLine($"({EscapePdf(options.WatermarkText)}) Tj ET Q");
            }

            if (!string.IsNullOrWhiteSpace(options.HeaderText))
            {
                string txt = options.HeaderText
                    .Replace("{{page}}", (i + 1).ToString())
                    .Replace("{{pages}}", total.ToString());
                sb.AppendLine($"q 0.25 0.28 0.34 rg BT {font} 9 Tf 36 {F(info.Height - 24)} Td ({EscapePdf(txt)}) Tj ET Q");
            }

            if (!string.IsNullOrWhiteSpace(options.FooterText))
            {
                string txt = options.FooterText
                    .Replace("{{page}}", (i + 1).ToString())
                    .Replace("{{pages}}", total.ToString());
                sb.AppendLine($"q 0.25 0.28 0.34 rg BT {font} 9 Tf 36 20 Td ({EscapePdf(txt)}) Tj ET Q");
            }

            if (!string.IsNullOrWhiteSpace(options.BatesPrefix))
            {
                string bates = $"{options.BatesPrefix}{(options.BatesStart + i).ToString().PadLeft(options.BatesDigits, '0')}";
                double x = Math.Max(36, info.Width - 150);
                sb.AppendLine($"q 0.1 0.1 0.1 rg BT {font} 10 Tf {F(x)} 20 Td ({EscapePdf(bates)}) Tj ET Q");
            }

            if (sb.Length > 0)
                doc.AppendPageContent(i, sb.ToString());
        }
    }

    private static (Dictionary<int, PdfIndirectRef> PageMap, Dictionary<int, int> IdMap) ImportPagesInternal(
        PdfDocument source,
        PdfDocument target,
        IReadOnlyList<int> pageIndices,
        bool rewriteLinks)
    {
        var sourcePageRefs = source.GetPageRefs();
        var targetPagesRef = target.PagesRootRef!;
        var targetPagesDict = (PdfDictionary)target.Resolve(targetPagesRef)!;
        var targetKids = (PdfArray)target.Resolve(targetPagesDict["Kids"])!;
        var idMap = new Dictionary<int, int>();
        var pageMap = new Dictionary<int, PdfIndirectRef>();

        // Pre-reserve target object numbers for all imported pages so internal cross-page links resolve cleanly
        foreach (int idx in pageIndices)
        {
            if (idx < 0 || idx >= sourcePageRefs.Count) continue;
            var srcPageRef = sourcePageRefs[idx];
            if (!pageMap.ContainsKey(srcPageRef.ObjectNumber))
            {
                var placeholder = target.AddObject(PdfNull.Instance);
                pageMap[srcPageRef.ObjectNumber] = placeholder;
                idMap[srcPageRef.ObjectNumber] = placeholder.ObjectNumber;
            }
        }

        var assignedPrimaryPages = new HashSet<int>();
        foreach (int idx in pageIndices)
        {
            if (idx < 0 || idx >= sourcePageRefs.Count) continue;
            var srcPageRef = sourcePageRefs[idx];
            if (source.Resolve(srcPageRef) is not PdfDictionary srcPageDict) continue;

            var clonedPage = (PdfDictionary)CloneGraph(srcPageDict, source, target, idMap, skipParent: true);
            if (!clonedPage.ContainsKey("MediaBox"))
            {
                var box = source.ResolveMediaBox(srcPageDict);
                clonedPage["MediaBox"] = new PdfArray(
                    new PdfReal(box[0]), new PdfReal(box[1]),
                    new PdfReal(box[2]), new PdfReal(box[3]));
            }

            if (rewriteLinks)
                SanitizePageLinks(clonedPage, target, pageMap);

            clonedPage["Parent"] = targetPagesRef;
            PdfIndirectRef targetPageRef;
            if (assignedPrimaryPages.Add(srcPageRef.ObjectNumber))
            {
                targetPageRef = pageMap[srcPageRef.ObjectNumber];
                target.SetObjectInternal(targetPageRef.ObjectNumber, clonedPage);
            }
            else
            {
                // Duplicate page reference (e.g., ExtractPages(src, [0, 0])): allocate an independent page object
                targetPageRef = target.AddObject(clonedPage);
            }
            targetKids.Add(targetPageRef);
        }

        target.InvalidatePageCache();
        targetPagesDict.SetInt("Count", target.PageCount);
        target.MarkDirty(targetPagesRef);
        return (pageMap, idMap);
    }

    private static void SanitizePageLinks(PdfDictionary clonedPage, PdfDocument target, Dictionary<int, PdfIndirectRef> pageMap)
    {
        if (target.Resolve(clonedPage["Annots"]) is not PdfArray annots) return;
        var validTargetIds = new HashSet<int>(pageMap.Values.Select(v => v.ObjectNumber));

        annots.Items.RemoveAll(item =>
        {
            if (target.Resolve(item) is not PdfDictionary annot) return false;
            if (annot.GetName("Subtype") != "Link") return false;

            // Check /Dest [pageRef ...]
            if (target.Resolve(annot["Dest"]) is PdfArray dest && dest.Count > 0 && dest[0] is PdfIndirectRef destRef)
                return !validTargetIds.Contains(destRef.ObjectNumber);

            // Check /A << /S /GoTo /D [pageRef ...] >>
            if (target.Resolve(annot["A"]) is PdfDictionary act && act.GetName("S") == "GoTo")
            {
                if (target.Resolve(act["D"]) is PdfArray dArr && dArr.Count > 0 && dArr[0] is PdfIndirectRef dRef)
                    return !validTargetIds.Contains(dRef.ObjectNumber);
            }
            return false;
        });
    }

    private static List<PdfIndirectRef> CloneOutlineTree(
        PdfDocument source,
        PdfDocument target,
        PdfIndirectRef parentRef,
        Dictionary<int, PdfIndirectRef> pageMap)
    {
        var srcOutlines = source.Resolve(source.Catalog?["Outlines"]) as PdfDictionary;
        if (srcOutlines is null) return [];
        return CloneOutlineSiblings(source, target, srcOutlines["First"], parentRef, pageMap, new HashSet<int>());
    }

    private static List<PdfIndirectRef> CloneOutlineSiblings(
        PdfDocument source,
        PdfDocument target,
        PdfObject? firstItem,
        PdfIndirectRef parentRef,
        Dictionary<int, PdfIndirectRef> pageMap,
        HashSet<int> visited)
    {
        var created = new List<PdfIndirectRef>();
        var cur = firstItem;
        while (cur is not null)
        {
            if (cur is PdfIndirectRef ir && !visited.Add(ir.ObjectNumber)) break;
            if (source.Resolve(cur) is not PdfDictionary srcDict) break;

            var remappedDest = RemapOutlineDestination(source, srcDict, pageMap);
            var itemDict = new PdfDictionary();
            itemDict.SetString("Title", srcDict.GetString("Title") ?? "Bookmark");
            itemDict["Parent"] = parentRef;
            if (remappedDest is not null) itemDict["Dest"] = remappedDest;

            var itemRef = target.AddObject(itemDict);
            var children = CloneOutlineSiblings(source, target, srcDict["First"], itemRef, pageMap, visited);
            if (children.Count > 0)
            {
                itemDict["First"] = children[0];
                itemDict["Last"] = children[^1];
                itemDict.SetInt("Count", children.Count);
            }

            if (remappedDest is not null || children.Count > 0)
                created.Add(itemRef);

            cur = srcDict["Next"];
        }

        for (int i = 0; i < created.Count; i++)
        {
            var dict = (PdfDictionary)target.Resolve(created[i])!;
            if (i > 0) dict["Prev"] = created[i - 1];
            if (i + 1 < created.Count) dict["Next"] = created[i + 1];
        }
        return created;
    }

    private static PdfArray? RemapOutlineDestination(PdfDocument source, PdfDictionary outlineDict, Dictionary<int, PdfIndirectRef> pageMap)
    {
        PdfArray? srcDest = source.Resolve(outlineDict["Dest"]) as PdfArray;
        if (srcDest is null && source.Resolve(outlineDict["A"]) is PdfDictionary act && act.GetName("S") == "GoTo")
            srcDest = source.Resolve(act["D"]) as PdfArray;

        if (srcDest is null || srcDest.Count == 0 || srcDest[0] is not PdfIndirectRef srcPageRef)
            return null;

        if (!pageMap.TryGetValue(srcPageRef.ObjectNumber, out var targetPageRef))
            return null;

        var newDest = new PdfArray();
        newDest.Add(targetPageRef);
        for (int i = 1; i < srcDest.Count; i++)
            newDest.Add(srcDest[i].DeepClone());
        return newDest;
    }

    private static void AttachRootOutlines(PdfDocument target, List<PdfIndirectRef> topItems)
    {
        var root = new PdfDictionary();
        root.SetName("Type", "Outlines");
        var rootRef = target.AddObject(root);

        for (int i = 0; i < topItems.Count; i++)
        {
            var dict = (PdfDictionary)target.Resolve(topItems[i])!;
            dict["Parent"] = rootRef;
            if (i > 0) dict["Prev"] = topItems[i - 1];
            if (i + 1 < topItems.Count) dict["Next"] = topItems[i + 1];
        }

        root["First"] = topItems[0];
        root["Last"] = topItems[^1];
        root.SetInt("Count", topItems.Count);
        target.Catalog!["Outlines"] = rootRef;
    }

    private static void MergeAcroFormFields(
        PdfDocument source,
        PdfDocument target,
        Dictionary<int, int> idMap,
        PdfArray targetFields,
        HashSet<string> usedNames,
        int docOrdinal)
    {
        var srcAcro = source.Resolve(source.Catalog?["AcroForm"]) as PdfDictionary;
        if (srcAcro is null) return;
        if (source.Resolve(srcAcro["Fields"]) is not PdfArray srcFields) return;

        foreach (var item in srcFields.Items)
        {
            if (item is PdfIndirectRef ir && idMap.TryGetValue(ir.ObjectNumber, out int mappedId))
            {
                if (target.TryGetObject(mappedId, out var mappedObj) && mappedObj is PdfDictionary fieldDict)
                {
                    string? name = fieldDict.GetString("T");
                    if (!string.IsNullOrEmpty(name) && !usedNames.Add(name))
                    {
                        string renamed = $"Doc{docOrdinal}_{name}";
                        usedNames.Add(renamed);
                        fieldDict.SetString("T", renamed);
                    }
                }
                targetFields.Add(new PdfIndirectRef(mappedId, 0));
            }
        }
    }

    private static void MergeLayers(PdfDocument source, PdfDocument target, Dictionary<int, int> idMap)
    {
        var srcOc = source.Resolve(source.Catalog?["OCProperties"]) as PdfDictionary;
        if (srcOc is null) return;
        if (source.Resolve(srcOc["OCGs"]) is not PdfArray srcOcgs || srcOcgs.Count == 0) return;

        var targetOc = target.Resolve(target.Catalog!["OCProperties"]) as PdfDictionary;
        if (targetOc is null)
        {
            targetOc = new PdfDictionary();
            targetOc["OCGs"] = new PdfArray();
            var d = new PdfDictionary();
            d.SetString("Name", "Default");
            d["Order"] = new PdfArray();
            d["ON"] = new PdfArray();
            d["OFF"] = new PdfArray();
            targetOc["D"] = d;
            target.Catalog["OCProperties"] = targetOc;
        }

        var tgtOcgs = (PdfArray)target.Resolve(targetOc["OCGs"])!;
        var tgtDef = (PdfDictionary)target.Resolve(targetOc["D"])!;
        var tgtOrder = (PdfArray)target.Resolve(tgtDef["Order"])!;
        var tgtOn = (PdfArray)target.Resolve(tgtDef["ON"])!;
        var tgtOff = (PdfArray)target.Resolve(tgtDef["OFF"])!;

        var srcDef = source.Resolve(srcOc["D"]) as PdfDictionary;
        var srcOffIds = new HashSet<int>();
        if (srcDef is not null && source.Resolve(srcDef["OFF"]) is PdfArray offArr)
        {
            foreach (var o in offArr.Items)
                if (o is PdfIndirectRef orf) srcOffIds.Add(orf.ObjectNumber);
        }

        foreach (var ocgItem in srcOcgs.Items)
        {
            var cloned = CloneGraph(ocgItem, source, target, idMap);
            tgtOcgs.Add(cloned);
            tgtOrder.Add(cloned.DeepClone());
            bool isOff = ocgItem is PdfIndirectRef ir && srcOffIds.Contains(ir.ObjectNumber);
            (isOff ? tgtOff : tgtOn).Add(cloned.DeepClone());
        }
    }

    private static void MergeAttachments(PdfDocument source, PdfDocument target, Dictionary<int, int> idMap)
    {
        var srcNames = source.Resolve(source.Catalog?["Names"]) as PdfDictionary;
        var srcEf = source.Resolve(srcNames?["EmbeddedFiles"]) as PdfDictionary;
        if (srcEf is null) return;

        var pairs = new List<(string Name, PdfObject Spec)>();
        CollectAttachmentPairs(source, srcEf, pairs);
        if (pairs.Count == 0) return;

        var tgtNames = target.Resolve(target.Catalog!["Names"]) as PdfDictionary;
        if (tgtNames is null)
        {
            tgtNames = new PdfDictionary();
            target.Catalog["Names"] = target.AddObject(tgtNames);
        }

        var tgtEf = target.Resolve(tgtNames["EmbeddedFiles"]) as PdfDictionary;
        if (tgtEf is null)
        {
            tgtEf = new PdfDictionary();
            tgtEf["Names"] = new PdfArray();
            tgtNames["EmbeddedFiles"] = target.AddObject(tgtEf);
        }

        var tgtArr = (PdfArray)target.Resolve(tgtEf["Names"])!;
        foreach (var (name, spec) in pairs)
        {
            tgtArr.Add(new PdfString(name));
            tgtArr.Add(CloneGraph(spec, source, target, idMap));
        }
    }

    private static void CollectAttachmentPairs(PdfDocument source, PdfDictionary node, List<(string, PdfObject)> acc)
    {
        if (source.Resolve(node["Names"]) is PdfArray arr)
        {
            for (int i = 0; i + 1 < arr.Count; i += 2)
                if (arr[i] is PdfString s) acc.Add((s.DecodeText(), arr[i + 1]));
        }
        if (source.Resolve(node["Kids"]) is PdfArray kids)
        {
            foreach (var k in kids.Items)
                if (source.Resolve(k) is PdfDictionary kd) CollectAttachmentPairs(source, kd, acc);
        }
    }

    private static PdfObject CloneGraph(
        PdfObject obj,
        PdfDocument source,
        PdfDocument target,
        Dictionary<int, int> idMap,
        bool skipParent = false)
    {
        switch (obj)
        {
            case PdfIndirectRef ir:
                if (idMap.TryGetValue(ir.ObjectNumber, out int mapped))
                    return new PdfIndirectRef(mapped, 0);

                var placeholderRef = target.AddObject(PdfNull.Instance);
                idMap[ir.ObjectNumber] = placeholderRef.ObjectNumber;

                if (source.TryGetObject(ir.ObjectNumber, out var srcTarget))
                    target.SetObjectInternal(placeholderRef.ObjectNumber, CloneGraph(srcTarget, source, target, idMap));
                return placeholderRef;

            case PdfArray arr:
                var clonedArr = new PdfArray();
                foreach (var item in arr.Items)
                    clonedArr.Add(CloneGraph(item, source, target, idMap));
                return clonedArr;

            case PdfDictionary dict:
                var clonedDict = new PdfDictionary();
                foreach (var kv in dict.Entries)
                {
                    if (skipParent && kv.Key == "Parent") continue;
                    clonedDict[kv.Key] = CloneGraph(kv.Value, source, target, idMap);
                }
                return clonedDict;

            case PdfStream stm:
                var clonedStmDict = (PdfDictionary)CloneGraph(stm.Dictionary, source, target, idMap);
                return new PdfStream(clonedStmDict, stm.RawMemory);

            default:
                return obj.DeepClone();
        }
    }

    private static string F(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    public static string EscapePdf(string text) =>
        text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
}
