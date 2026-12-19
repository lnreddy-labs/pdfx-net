using System.Buffers;
using System.Text;
using PdfX.Core.IO;
using PdfX.Core.Syntax;
using PdfX.Core.Text;

namespace PdfX.Core.Document;

public sealed class PdfMetadata
{
    public string? Title { get; set; }
    public string? Author { get; set; }
    public string? Subject { get; set; }
    public string? Keywords { get; set; }
    public string? Creator { get; set; }
    public string? Producer { get; set; }
}

public sealed class PdfPageInfo
{
    public int PageIndex { get; init; }
    public int ObjectNumber { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public int Rotation { get; init; }
}

public sealed class PdfSaveResult
{
    public byte[] Bytes { get; init; } = Array.Empty<byte>();
    public bool UsedIncrementalSave { get; init; }
    public int PreservedOriginalBytes { get; init; }
    public int AppendedBytes { get; init; }
}

/// <summary>
/// Editable PDF 1.4-2.0 document model backed by an indirect object table with
/// dirty-object tracking for byte-preserving incremental saves.
/// </summary>
public sealed class PdfDocument : IDisposable
{
    private int _nextObjectId = 1;
    private byte[]? _originalBytes;
    private long _originalStartXRef = -1;
    private readonly HashSet<int> _dirtyObjectIds = [];
    private readonly List<string> _repairWarnings = [];
    private PdfParserOptions _parserOptions = PdfParserOptions.Default;

    public string Version { get; set; } = "1.7";
    public Dictionary<int, PdfObject> Objects { get; } = [];
    public PdfDictionary Trailer { get; private set; } = new();
    public bool HasDamagedXRefGenerations { get; set; }
    public bool WasRepaired { get; private set; }
    public IReadOnlyList<string> RepairWarnings => _repairWarnings;
    public PdfParserOptions ParserOptions => _parserOptions;
    public bool CanIncrementalSave => _originalBytes is { Length: > 0 } && _originalStartXRef >= 0 && !HasDamagedXRefGenerations && !WasRepaired;
    public IReadOnlySet<int> DirtyObjectIds => _dirtyObjectIds;

    private PdfDocument() { }

    public static PdfDocument Create()
    {
        var doc = new PdfDocument();
        var pagesDict = new PdfDictionary();
        pagesDict.SetName("Type", "Pages");
        pagesDict["Kids"] = new PdfArray();
        pagesDict.SetInt("Count", 0);
        var pagesRef = doc.AddObject(pagesDict);

        var catalog = new PdfDictionary();
        catalog.SetName("Type", "Catalog");
        catalog["Pages"] = pagesRef;
        var catalogRef = doc.AddObject(catalog);

        var info = new PdfDictionary();
        info.SetString("Producer", "PdfX NetWasm Engine 0.7");
        var infoRef = doc.AddObject(info);

        doc.Trailer["Root"] = catalogRef;
        doc.Trailer["Info"] = infoRef;
        return doc;
    }

    public static PdfDocument Open(ReadOnlyMemory<byte> pdfBytes) => Open(pdfBytes, null);

    public static PdfDocument Open(ReadOnlyMemory<byte> pdfBytes, PdfParserOptions? options)
    {
        var effectiveOptions = options ?? PdfParserOptions.Default;
        var parser = new PdfParser(pdfBytes, effectiveOptions);
        var parsed = parser.ParseAll();
        var doc = new PdfDocument
        {
            Version = parsed.Version,
            Trailer = parsed.Trailer,
            _originalBytes = pdfBytes.ToArray(),
            _originalStartXRef = parsed.StartXRefOffset,
            HasDamagedXRefGenerations = parsed.HasDamagedXRefGenerations,
            WasRepaired = parsed.WasRepaired,
            _parserOptions = effectiveOptions
        };
        doc._repairWarnings.AddRange(parsed.RepairWarnings);

        int maxId = 0;
        foreach (var kv in parsed.Objects)
        {
            if (kv.Key > maxId) maxId = kv.Key;
            if (kv.Value is PdfStream stm)
            {
                string? stmType = stm.Dictionary.GetName("Type");
                if (stmType is "XRef" or "ObjStm")
                    continue;
            }
            doc.Objects[kv.Key] = kv.Value;
        }
        foreach (int xrefId in parsed.XRef.Keys)
        {
            if (xrefId > maxId) maxId = xrefId;
        }
        doc._nextObjectId = maxId + 1;
        return doc;
    }

    public PdfIndirectRef AddObject(PdfObject obj)
    {
        int id = _nextObjectId++;
        Objects[id] = obj;
        _dirtyObjectIds.Add(id);
        return new PdfIndirectRef(id, 0);
    }

    public void MarkDirty(int objectId)
    {
        if (Objects.ContainsKey(objectId))
            _dirtyObjectIds.Add(objectId);
    }

    public void MarkDirty(PdfIndirectRef? objRef)
    {
        if (objRef is not null)
            MarkDirty(objRef.ObjectNumber);
    }

    public PdfObject? Resolve(PdfObject? obj)
    {
        if (obj is not PdfIndirectRef firstRef)
            return obj;

        int depth = 0;
        int firstId = firstRef.ObjectNumber;
        HashSet<int>? visited = null;
        PdfObject? current = firstRef;

        while (current is PdfIndirectRef ir)
        {
            depth++;
            if (depth > _parserOptions.MaxIndirectRefDepth)
                throw new PdfLimitException(nameof(PdfParserOptions.MaxIndirectRefDepth),
                    $"Indirect reference resolution depth exceeded {_parserOptions.MaxIndirectRefDepth}.");

            if (depth == 2)
            {
                if (ir.ObjectNumber == firstId)
                    throw new PdfLimitException(nameof(PdfParserOptions.MaxIndirectRefDepth),
                        $"Cyclic indirect object reference detected at object {ir.ObjectNumber}.");
                visited = [firstId, ir.ObjectNumber];
            }
            else if (visited is not null && !visited.Add(ir.ObjectNumber))
            {
                throw new PdfLimitException(nameof(PdfParserOptions.MaxIndirectRefDepth),
                    $"Cyclic indirect object reference detected at object {ir.ObjectNumber}.");
            }

            if (!Objects.TryGetValue(ir.ObjectNumber, out current))
                return null;
        }
        return current;
    }

    public PdfIndirectRef? CatalogRef => Trailer.GetRef("Root");
    public PdfDictionary? Catalog => Resolve(Trailer["Root"]) as PdfDictionary;
    public PdfIndirectRef? PagesRootRef => Catalog?.GetRef("Pages");

    public List<PdfIndirectRef> GetPageRefs()
    {
        var result = new List<PdfIndirectRef>();
        if (PagesRootRef is not null)
            CollectPages(PagesRootRef, result, new HashSet<int>());
        return result;
    }

    private void CollectPages(PdfIndirectRef nodeRef, List<PdfIndirectRef> acc, HashSet<int> visited)
    {
        if (!visited.Add(nodeRef.ObjectNumber)) return;
        if (Resolve(nodeRef) is not PdfDictionary dict) return;
        string? type = dict.GetName("Type");
        if (type == "Page")
        {
            acc.Add(nodeRef);
            return;
        }
        if (Resolve(dict["Kids"]) is PdfArray kids)
        {
            foreach (var item in kids.Items)
                if (item is PdfIndirectRef kidRef) CollectPages(kidRef, acc, visited);
        }
    }

    public int PageCount => GetPageRefs().Count;

    public List<PdfPageInfo> GetPagesInfo()
    {
        var refs = GetPageRefs();
        var infos = new List<PdfPageInfo>(refs.Count);
        for (int i = 0; i < refs.Count; i++)
        {
            var dict = Resolve(refs[i]) as PdfDictionary;
            var box = ResolveMediaBox(dict);
            int rot = (int)(dict?.GetInt("Rotate") ?? 0);
            infos.Add(new PdfPageInfo
            {
                PageIndex = i,
                ObjectNumber = refs[i].ObjectNumber,
                Width = box[2] - box[0],
                Height = box[3] - box[1],
                Rotation = rot
            });
        }
        return infos;
    }

    public double[] ResolveMediaBox(PdfDictionary? pageDict)
    {
        var cur = pageDict;
        int hops = 0;
        while (cur is not null && hops++ < _parserOptions.MaxIndirectRefDepth)
        {
            if (Resolve(cur["MediaBox"]) is PdfArray arr && arr.Count == 4)
                return arr.ToDoubleArray();
            cur = Resolve(cur["Parent"]) as PdfDictionary;
        }
        return [0, 0, 595.28, 841.89];
    }

    public PdfIndirectRef AddBlankPage(double width = 595.28, double height = 841.89)
    {
        var pagesRef = PagesRootRef ?? throw new InvalidOperationException("Document has no /Pages root.");
        var pagesDict = (PdfDictionary)Resolve(pagesRef)!;
        var kids = (PdfArray)(Resolve(pagesDict["Kids"]) ?? new PdfArray());
        pagesDict["Kids"] = kids;

        var fontDict = new PdfDictionary();
        fontDict.SetName("Type", "Font");
        fontDict.SetName("Subtype", "Type1");
        fontDict.SetName("BaseFont", "Helvetica");
        var fontRef = AddObject(fontDict);

        var boldFontDict = new PdfDictionary();
        boldFontDict.SetName("Type", "Font");
        boldFontDict.SetName("Subtype", "Type1");
        boldFontDict.SetName("BaseFont", "Helvetica-Bold");
        var boldFontRef = AddObject(boldFontDict);

        var monoFontDict = new PdfDictionary();
        monoFontDict.SetName("Type", "Font");
        monoFontDict.SetName("Subtype", "Type1");
        monoFontDict.SetName("BaseFont", "Courier");
        var monoFontRef = AddObject(monoFontDict);

        var fonts = new PdfDictionary();
        fonts["F1"] = fontRef;
        fonts["F2"] = boldFontRef;
        fonts["F3"] = monoFontRef;

        var resources = new PdfDictionary();
        resources["Font"] = fonts;

        var contentStream = new PdfStream(new PdfDictionary(), Array.Empty<byte>());
        contentStream.SetUncompressedBytes(Array.Empty<byte>(), compress: false);
        var contentRef = AddObject(contentStream);

        var page = new PdfDictionary();
        page.SetName("Type", "Page");
        page["Parent"] = pagesRef;
        page["MediaBox"] = new PdfArray(new PdfReal(0), new PdfReal(0), new PdfReal(width), new PdfReal(height));
        page["Resources"] = resources;
        page["Contents"] = contentRef;

        var pageRef = AddObject(page);
        kids.Add(pageRef);
        pagesDict.SetInt("Count", GetPageRefs().Count);
        MarkDirty(pagesRef);
        return pageRef;
    }

    public PdfMetadata GetMetadata()
    {
        var info = Resolve(Trailer["Info"]) as PdfDictionary;
        if (info is null) return new PdfMetadata();
        return new PdfMetadata
        {
            Title = info.GetString("Title"),
            Author = info.GetString("Author"),
            Subject = info.GetString("Subject"),
            Keywords = info.GetString("Keywords"),
            Creator = info.GetString("Creator"),
            Producer = info.GetString("Producer")
        };
    }

    public void SetMetadata(PdfMetadata meta)
    {
        var infoRef = Trailer.GetRef("Info");
        var info = Resolve(infoRef) as PdfDictionary;
        if (info is null)
        {
            info = new PdfDictionary();
            infoRef = AddObject(info);
            Trailer["Info"] = infoRef;
        }
        else
        {
            MarkDirty(infoRef);
        }

        SetOrRemove(info, "Title", meta.Title);
        SetOrRemove(info, "Author", meta.Author);
        SetOrRemove(info, "Subject", meta.Subject);
        SetOrRemove(info, "Keywords", meta.Keywords);
        SetOrRemove(info, "Creator", meta.Creator);
        SetOrRemove(info, "Producer", meta.Producer);
    }

    public void ScrubMetadata()
    {
        Trailer.Remove("Info");
        Trailer.Remove("ID");
        if (Catalog is not null)
        {
            Catalog.Remove("Metadata");
            Catalog.Remove("PieceInfo");
            Catalog.Remove("MarkInfo");
            MarkDirty(CatalogRef);
        }
    }

    public List<string> ListBookmarkTitles()
    {
        var titles = new List<string>();
        var outlines = Resolve(Catalog?["Outlines"]) as PdfDictionary;
        if (outlines is null) return titles;
        CollectOutlineTitles(outlines["First"], 0, titles, new HashSet<int>());
        return titles;
    }

    private void CollectOutlineTitles(PdfObject? itemObj, int depth, List<string> acc, HashSet<int> visited)
    {
        while (itemObj is not null)
        {
            if (itemObj is PdfIndirectRef ir && !visited.Add(ir.ObjectNumber)) break;
            if (Resolve(itemObj) is not PdfDictionary dict) break;
            string? title = dict.GetString("Title");
            if (!string.IsNullOrEmpty(title))
                acc.Add(new string(' ', depth * 2) + title);
            if (dict["First"] is not null)
                CollectOutlineTitles(dict["First"], depth + 1, acc, visited);
            itemObj = dict["Next"];
        }
    }

    public List<string> ListLayerNames()
    {
        var names = new List<string>();
        var ocProps = Resolve(Catalog?["OCProperties"]) as PdfDictionary;
        if (ocProps is null) return names;
        if (Resolve(ocProps["OCGs"]) is PdfArray ocgs)
        {
            foreach (var item in ocgs.Items)
            {
                if (Resolve(item) is PdfDictionary ocg)
                {
                    string name = ocg.GetString("Name") ?? "(Unnamed Layer)";
                    names.Add(name);
                }
            }
        }
        return names;
    }

    public List<string> ListAttachmentNames()
    {
        var names = new List<string>();
        var namesDict = Resolve(Catalog?["Names"]) as PdfDictionary;
        var efTree = Resolve(namesDict?["EmbeddedFiles"]) as PdfDictionary;
        if (efTree is null) return names;
        CollectNameTreeKeys(efTree, names);
        return names;
    }

    private void CollectNameTreeKeys(PdfDictionary node, List<string> acc)
    {
        if (Resolve(node["Names"]) is PdfArray arr)
        {
            for (int i = 0; i + 1 < arr.Count; i += 2)
            {
                if (arr[i] is PdfString s) acc.Add(s.DecodeText());
            }
        }
        if (Resolve(node["Kids"]) is PdfArray kids)
        {
            foreach (var k in kids.Items)
            {
                if (Resolve(k) is PdfDictionary kd) CollectNameTreeKeys(kd, acc);
            }
        }
    }

    public void AddAttachment(string fileName, byte[] data, string mimeType = "application/octet-stream")
    {
        var efStream = new PdfStream(new PdfDictionary(), Array.Empty<byte>());
        efStream.Dictionary.SetName("Type", "EmbeddedFile");
        efStream.Dictionary.SetName("Subtype", mimeType.Replace("/", "#2F"));
        efStream.SetUncompressedBytes(data, compress: true);
        var efStreamRef = AddObject(efStream);

        var efSub = new PdfDictionary();
        efSub["F"] = efStreamRef;
        efSub["UF"] = efStreamRef;

        var fileSpec = new PdfDictionary();
        fileSpec.SetName("Type", "Filespec");
        fileSpec.SetString("F", fileName);
        fileSpec.SetString("UF", fileName);
        fileSpec["EF"] = efSub;
        var fileSpecRef = AddObject(fileSpec);

        var catalog = Catalog ?? throw new InvalidOperationException("No catalog.");
        var namesDict = Resolve(catalog["Names"]) as PdfDictionary;
        if (namesDict is null)
        {
            namesDict = new PdfDictionary();
            catalog["Names"] = AddObject(namesDict);
            MarkDirty(CatalogRef);
        }

        var efTree = Resolve(namesDict["EmbeddedFiles"]) as PdfDictionary;
        if (efTree is null)
        {
            efTree = new PdfDictionary();
            efTree["Names"] = new PdfArray();
            namesDict["EmbeddedFiles"] = AddObject(efTree);
        }

        var arr = Resolve(efTree["Names"]) as PdfArray ?? new PdfArray();
        efTree["Names"] = arr;
        arr.Add(new PdfString(fileName));
        arr.Add(fileSpecRef);
    }

    public void AddLayer(string layerName, bool visibleByDefault = true)
    {
        var ocg = new PdfDictionary();
        ocg.SetName("Type", "OCG");
        ocg.SetString("Name", layerName);
        var ocgRef = AddObject(ocg);

        var catalog = Catalog ?? throw new InvalidOperationException("No catalog.");
        var ocProps = Resolve(catalog["OCProperties"]) as PdfDictionary;
        if (ocProps is null)
        {
            ocProps = new PdfDictionary();
            ocProps["OCGs"] = new PdfArray();
            var d = new PdfDictionary();
            d.SetString("Name", "Default");
            d["Order"] = new PdfArray();
            d["ON"] = new PdfArray();
            d["OFF"] = new PdfArray();
            ocProps["D"] = d;
            catalog["OCProperties"] = ocProps;
            MarkDirty(CatalogRef);
        }

        ((PdfArray)Resolve(ocProps["OCGs"])!).Add(ocgRef);
        var def = (PdfDictionary)Resolve(ocProps["D"])!;
        ((PdfArray)Resolve(def["Order"])!).Add(ocgRef);
        ((PdfArray)Resolve(def[visibleByDefault ? "ON" : "OFF"])!).Add(ocgRef);
    }

    public byte[] GetPageContentBytes(int pageIndex)
    {
        var refs = GetPageRefs();
        if (pageIndex < 0 || pageIndex >= refs.Count) return Array.Empty<byte>();
        var pageDict = Resolve(refs[pageIndex]) as PdfDictionary;
        if (pageDict is null) return Array.Empty<byte>();

        var contents = Resolve(pageDict["Contents"]);
        if (contents is PdfStream single) return single.GetDecodedBytes(_parserOptions);
        if (contents is PdfArray arr)
        {
            using var ms = new MemoryStream();
            foreach (var item in arr.Items)
            {
                if (Resolve(item) is PdfStream stm)
                {
                    var decoded = stm.GetDecodedBytes(_parserOptions);
                    ms.Write(decoded, 0, decoded.Length);
                    ms.WriteByte((byte)'\n');
                }
            }
            return ms.ToArray();
        }
        return Array.Empty<byte>();
    }

    /// <summary>
    /// Extracts decoded text runs with device-space bounding boxes from a single page
    /// (including nested Form XObjects) using <see cref="PdfTextInterpreter"/>.
    /// </summary>
    public IReadOnlyList<PdfTextRun> ExtractPageTextRuns(int pageIndex) =>
        PdfTextInterpreter.InterpretPage(this, pageIndex).TextRuns;

    /// <summary>
    /// Extracts decoded Unicode plain text from a single page using <see cref="PdfTextInterpreter"/>.
    /// </summary>
    public string ExtractPageText(int pageIndex) =>
        PdfTextInterpreter.ExtractPageText(this, pageIndex);

    /// <summary>
    /// Extracts decoded Unicode plain text from all pages in the document.
    /// </summary>
    public string ExtractText()
    {
        int count = PageCount;
        if (count == 0) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            string pageText = ExtractPageText(i);
            if (pageText.Length == 0) continue;
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(pageText);
        }
        return sb.ToString();
    }

    public void SetPageContentBytes(int pageIndex, byte[] contentBytes, bool compress = true)
    {
        var refs = GetPageRefs();
        var pageRef = refs[pageIndex];
        var pageDict = (PdfDictionary)Resolve(pageRef)!;
        var stm = new PdfStream(new PdfDictionary(), Array.Empty<byte>());
        stm.SetUncompressedBytes(contentBytes, compress);
        pageDict["Contents"] = AddObject(stm);
        MarkDirty(pageRef);
    }

    public void AppendPageContent(int pageIndex, string pdfOperators)
    {
        var existing = GetPageContentBytes(pageIndex);
        var appended = Encoding.Latin1.GetBytes("\nq\n" + pdfOperators + "\nQ\n");
        var combined = new byte[existing.Length + appended.Length];
        Buffer.BlockCopy(existing, 0, combined, 0, existing.Length);
        Buffer.BlockCopy(appended, 0, combined, existing.Length, appended.Length);
        SetPageContentBytes(pageIndex, combined);
    }

    public PdfName EnsureStandardFont(int pageIndex, string baseFont = "Helvetica")
    {
        var refs = GetPageRefs();
        var pageRef = refs[pageIndex];
        var pageDict = (PdfDictionary)Resolve(pageRef)!;
        var resources = Resolve(pageDict["Resources"]) as PdfDictionary;
        if (resources is null)
        {
            resources = new PdfDictionary();
            pageDict["Resources"] = resources;
            MarkDirty(pageRef);
        }

        var fonts = Resolve(resources["Font"]) as PdfDictionary;
        if (fonts is null)
        {
            fonts = new PdfDictionary();
            resources["Font"] = fonts;
            MarkDirty(pageRef);
        }

        foreach (var kv in fonts.Entries)
        {
            if (Resolve(kv.Value) is PdfDictionary fd && fd.GetName("BaseFont") == baseFont)
                return new PdfName(kv.Key);
        }

        string alias = $"FX{fonts.Count + 1}";
        var fontDict = new PdfDictionary();
        fontDict.SetName("Type", "Font");
        fontDict.SetName("Subtype", "Type1");
        fontDict.SetName("BaseFont", baseFont);
        fonts[alias] = AddObject(fontDict);
        MarkDirty(pageRef);
        if (pageDict["Resources"] is PdfIndirectRef resRef) MarkDirty(resRef);
        if (resources["Font"] is PdfIndirectRef fontsRef) MarkDirty(fontsRef);
        return new PdfName(alias);
    }

    public void Save(IBufferWriter<byte> destination, PdfSaveOptions? options = null)
    {
        options ??= new PdfSaveOptions();
        var writer = new PdfWriter(destination);

        bool canInc = options.Incremental
                      && _originalBytes is { Length: > 0 }
                      && _originalStartXRef >= 0
                      && !WasRepaired
                      && (!HasDamagedXRefGenerations || !options.AutoFallbackOnDamagedXRef);

        if (canInc)
        {
            writer.WriteIncrementalUpdate(_originalBytes!, _originalStartXRef, Objects, _dirtyObjectIds, Trailer);
            return;
        }

        writer.WriteDocument(Objects, Trailer, options);
    }

    public PdfSaveResult SaveDetailed(PdfSaveOptions? options = null)
    {
        options ??= new PdfSaveOptions();
        bool willUseInc = options.Incremental
                          && _originalBytes is { Length: > 0 }
                          && _originalStartXRef >= 0
                          && !WasRepaired
                          && (!HasDamagedXRefGenerations || !options.AutoFallbackOnDamagedXRef);

        var bytes = ToArray(options);
        int origLen = willUseInc && _originalBytes is not null ? _originalBytes.Length : 0;
        return new PdfSaveResult
        {
            Bytes = bytes,
            UsedIncrementalSave = willUseInc,
            PreservedOriginalBytes = origLen,
            AppendedBytes = willUseInc ? Math.Max(0, bytes.Length - origLen) : bytes.Length
        };
    }

    public byte[] ToArray(PdfSaveOptions? options = null)
    {
        var buffer = new ArrayBufferWriter<byte>(8192);
        Save(buffer, options);
        return buffer.WrittenSpan.ToArray();
    }

    private static void SetOrRemove(PdfDictionary dict, string key, string? value)
    {
        if (string.IsNullOrEmpty(value)) dict.Remove(key);
        else dict.SetString(key, value);
    }

    public void Dispose() => Objects.Clear();
}
