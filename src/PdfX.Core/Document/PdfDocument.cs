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
    private ReadOnlyMemory<byte> _originalMemory;
    private long _originalStartXRef = -1;
    private readonly Dictionary<int, PdfObject> _objects = [];
    private readonly HashSet<int> _dirtyObjectIds = [];
    private readonly List<string> _repairWarnings = [];
    private PdfParser? _lazyParser;
    private HashSet<int>? _excludedObjectIds;
    private bool _allObjectsLoaded = true;
    private bool _hasDamagedXRefGenerations;
    private bool _wasRepaired;
    private int _syncedWarningCount;
    private List<PdfIndirectRef>? _cachedPageRefs;
    private PdfParserOptions _parserOptions = PdfParserOptions.Default;

    public string Version { get; set; } = "1.7";

    public Dictionary<int, PdfObject> Objects
    {
        get
        {
            EnsureAllObjectsLoaded();
            return _objects;
        }
    }

    public int LoadedObjectCount => _objects.Count;
    public bool IsObjectLoaded(int objectId) => _objects.ContainsKey(objectId);
    public PdfDictionary Trailer { get; private set; } = new();

    public bool HasDamagedXRefGenerations
    {
        get => _hasDamagedXRefGenerations || (_lazyParser?.HasDamagedXRefGenerations ?? false);
        set
        {
            _hasDamagedXRefGenerations = value;
            if (!value)
                _lazyParser?.ClearDamagedXRefGenerations();
        }
    }

    public bool WasRepaired => _wasRepaired || (_lazyParser?.IsRepaired ?? false);

    public IReadOnlyList<string> RepairWarnings
    {
        get
        {
            SyncParserDiagnostics();
            return _repairWarnings;
        }
    }

    public PdfParserOptions ParserOptions => _parserOptions;
    public bool CanIncrementalSave => !_originalMemory.IsEmpty && _originalStartXRef >= 0 && !HasDamagedXRefGenerations && !WasRepaired;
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
        var parsed = parser.ParseStructureForDocument();
        var doc = new PdfDocument
        {
            Version = parsed.Version,
            Trailer = parsed.Trailer,
            _originalMemory = pdfBytes,
            _originalStartXRef = parsed.StartXRefOffset,
            _hasDamagedXRefGenerations = parsed.HasDamagedXRefGenerations,
            _wasRepaired = parsed.WasRepaired,
            _parserOptions = effectiveOptions
        };
        doc._repairWarnings.AddRange(parsed.RepairWarnings);
        doc._syncedWarningCount = parser.RepairWarnings.Count;

        int maxId = 0;
        if (parser.IsFullyRecovered)
        {
            foreach (var kv in parsed.Objects)
            {
                if (kv.Key > maxId) maxId = kv.Key;
                if (IsContainerStream(kv.Value))
                    continue;
                doc._objects[kv.Key] = kv.Value;
            }
            foreach (int xrefId in parser.XRefEntries.Keys)
            {
                if (xrefId > maxId) maxId = xrefId;
            }
            doc._allObjectsLoaded = true;
            doc._lazyParser = null;
        }
        else
        {
            foreach (int xrefId in parser.XRefEntries.Keys)
            {
                if (xrefId > maxId) maxId = xrefId;
            }
            doc._allObjectsLoaded = false;
            doc._lazyParser = parser;
        }

        doc._nextObjectId = maxId + 1;
        return doc;
    }

    internal bool TryGetObject(int objectId, out PdfObject obj)
    {
        if (_objects.TryGetValue(objectId, out obj!))
            return true;

        if (_allObjectsLoaded || _lazyParser is null)
        {
            obj = null!;
            return false;
        }

        if (_excludedObjectIds is not null && _excludedObjectIds.Contains(objectId))
        {
            obj = null!;
            return false;
        }

        if (!_lazyParser.XRefEntries.TryGetValue(objectId, out var entry) || entry.Type == 0)
        {
            obj = null!;
            return false;
        }

        var resolved = _lazyParser.TryResolveObject(objectId);
        if (resolved is null)
        {
            obj = null!;
            return false;
        }

        if (IsContainerStream(resolved))
        {
            _excludedObjectIds ??= [];
            _excludedObjectIds.Add(objectId);
            obj = null!;
            return false;
        }

        _objects[objectId] = resolved;
        obj = resolved;
        return true;
    }

    internal void SetObjectInternal(int objectId, PdfObject obj)
    {
        _objects[objectId] = obj;
    }

    internal void EnsureAllObjectsLoaded()
    {
        if (_allObjectsLoaded || _lazyParser is null)
            return;

        var parser = _lazyParser;
        foreach (var kv in parser.XRefEntries)
        {
            if (kv.Value.Type == 0) continue;
            int id = kv.Key;
            if (_objects.ContainsKey(id)) continue;
            if (_excludedObjectIds is not null && _excludedObjectIds.Contains(id)) continue;

            var resolved = parser.TryResolveObject(id);
            if (resolved is null) continue;
            if (IsContainerStream(resolved))
            {
                _excludedObjectIds ??= [];
                _excludedObjectIds.Add(id);
                continue;
            }
            _objects[id] = resolved;
        }

        SyncParserDiagnostics();
        _allObjectsLoaded = true;
    }

    private void EnsureReachableObjectsLoaded()
    {
        if (_allObjectsLoaded || _lazyParser is null)
            return;

        var visited = new HashSet<int>();
        var queue = new Queue<PdfObject>();
        queue.Enqueue(Trailer);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            switch (cur)
            {
                case PdfIndirectRef ir:
                    if (visited.Add(ir.ObjectNumber) && TryGetObject(ir.ObjectNumber, out var target))
                        queue.Enqueue(target);
                    break;
                case PdfArray arr:
                    foreach (var item in arr.Items)
                        queue.Enqueue(item);
                    break;
                case PdfDictionary d:
                    foreach (var kv in d.Entries)
                        queue.Enqueue(kv.Value);
                    break;
                case PdfStream stm:
                    queue.Enqueue(stm.Dictionary);
                    break;
            }
        }

        SyncParserDiagnostics();
    }

    private void SyncParserDiagnostics()
    {
        if (_lazyParser is null) return;
        if (_lazyParser.IsRepaired) _wasRepaired = true;
        if (_lazyParser.HasDamagedXRefGenerations) _hasDamagedXRefGenerations = true;
        var parserWarnings = _lazyParser.RepairWarnings;
        if (parserWarnings.Count > _syncedWarningCount)
        {
            for (int i = _syncedWarningCount; i < parserWarnings.Count; i++)
                _repairWarnings.Add(parserWarnings[i]);
            _syncedWarningCount = parserWarnings.Count;
        }
    }

    private static bool IsContainerStream(PdfObject obj) =>
        obj is PdfStream stm && stm.Dictionary.GetName("Type") is "XRef" or "ObjStm";

    public PdfIndirectRef AddObject(PdfObject obj)
    {
        int id = _nextObjectId++;
        _objects[id] = obj;
        _dirtyObjectIds.Add(id);
        return new PdfIndirectRef(id, 0);
    }

    public void MarkDirty(int objectId)
    {
        if (TryGetObject(objectId, out var obj))
        {
            _dirtyObjectIds.Add(objectId);
            if (obj is PdfDictionary dict)
            {
                string? type = dict.GetName("Type");
                if (type is "Pages" or "Catalog")
                    InvalidatePageCache();
            }
            else if (obj is PdfArray)
            {
                InvalidatePageCache();
            }
        }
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

            if (!TryGetObject(ir.ObjectNumber, out current))
                return null;
        }
        return current;
    }

    public PdfIndirectRef? CatalogRef => Trailer.GetRef("Root");
    public PdfDictionary? Catalog => Resolve(Trailer["Root"]) as PdfDictionary;
    public PdfIndirectRef? PagesRootRef => Catalog?.GetRef("Pages");

    public void InvalidatePageCache() => _cachedPageRefs = null;

    private List<PdfIndirectRef> GetPageRefsInternal()
    {
        if (_cachedPageRefs is not null)
            return _cachedPageRefs;

        var result = new List<PdfIndirectRef>();
        if (PagesRootRef is not null)
            CollectPages(PagesRootRef, result, new HashSet<int>());
        _cachedPageRefs = result;
        return result;
    }

    public List<PdfIndirectRef> GetPageRefs()
    {
        var cached = GetPageRefsInternal();
        var snapshot = new List<PdfIndirectRef>(cached.Count);
        snapshot.AddRange(cached);
        return snapshot;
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

    public int PageCount => GetPageRefsInternal().Count;

    public List<PdfPageInfo> GetPagesInfo()
    {
        var refs = GetPageRefsInternal();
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
        InvalidatePageCache();
        pagesDict.SetInt("Count", GetPageRefsInternal().Count);
        MarkDirty(pagesRef);
        return pageRef;
    }

    public void RemovePage(int pageIndex)
    {
        var refs = GetPageRefsInternal();
        if (pageIndex < 0 || pageIndex >= refs.Count)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        var pagesRootRef = PagesRootRef ?? throw new InvalidOperationException("Document has no /Pages root.");
        int remaining = pageIndex;
        if (!RemovePageAtIndex(pagesRootRef, ref remaining, new HashSet<int>()))
            throw new InvalidOperationException($"Page at index {pageIndex} could not be removed from /Pages tree.");

        InvalidatePageCache();
    }

    private bool RemovePageAtIndex(PdfIndirectRef nodeRef, ref int remainingIndex, HashSet<int> visited)
    {
        if (!visited.Add(nodeRef.ObjectNumber)) return false;
        if (Resolve(nodeRef) is not PdfDictionary nodeDict) return false;
        if (Resolve(nodeDict["Kids"]) is not PdfArray kids) return false;

        for (int i = 0; i < kids.Count; i++)
        {
            if (kids[i] is not PdfIndirectRef kidRef) continue;
            if (Resolve(kidRef) is not PdfDictionary kidDict) continue;

            if (kidDict.GetName("Type") == "Page")
            {
                if (remainingIndex == 0)
                {
                    kids.Items.RemoveAt(i);
                    long currentCount = nodeDict.GetInt("Count") ?? (kids.Count + 1);
                    nodeDict.SetInt("Count", Math.Max(0, currentCount - 1));
                    MarkDirty(nodeRef);
                    if (nodeDict["Kids"] is PdfIndirectRef kidsRef) MarkDirty(kidsRef);
                    return true;
                }
                remainingIndex--;
            }
            else if (RemovePageAtIndex(kidRef, ref remainingIndex, visited))
            {
                long currentCount = nodeDict.GetInt("Count") ?? 1;
                nodeDict.SetInt("Count", Math.Max(0, currentCount - 1));
                MarkDirty(nodeRef);
                return true;
            }
        }
        return false;
    }

    public void RearrangePages(IReadOnlyList<int> pageOrder)
    {
        ArgumentNullException.ThrowIfNull(pageOrder);
        var currentRefs = GetPageRefsInternal();
        var pagesRootRef = PagesRootRef ?? throw new InvalidOperationException("Document has no /Pages root.");
        var pagesRootDict = Resolve(pagesRootRef) as PdfDictionary
            ?? throw new InvalidOperationException("Document /Pages root could not be resolved.");

        var newKids = new PdfArray();
        for (int i = 0; i < pageOrder.Count; i++)
        {
            int idx = pageOrder[i];
            if (idx < 0 || idx >= currentRefs.Count)
                throw new ArgumentOutOfRangeException(nameof(pageOrder), $"Page index {idx} is out of range [0..{currentRefs.Count - 1}].");

            var pageRef = currentRefs[idx];
            if (Resolve(pageRef) is PdfDictionary pageDict)
            {
                if (!pageDict.ContainsKey("MediaBox"))
                {
                    var box = ResolveMediaBox(pageDict);
                    pageDict["MediaBox"] = new PdfArray(
                        new PdfReal(box[0]), new PdfReal(box[1]),
                        new PdfReal(box[2]), new PdfReal(box[3]));
                }
                pageDict["Parent"] = pagesRootRef;
                MarkDirty(pageRef);
            }
            newKids.Add(pageRef);
        }

        pagesRootDict["Kids"] = newKids;
        pagesRootDict.SetInt("Count", newKids.Count);
        InvalidatePageCache();
        MarkDirty(pagesRootRef);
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
        var refs = GetPageRefsInternal();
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
        var refs = GetPageRefsInternal();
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
        var refs = GetPageRefsInternal();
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
                      && !_originalMemory.IsEmpty
                      && _originalStartXRef >= 0
                      && !WasRepaired
                      && (!HasDamagedXRefGenerations || !options.AutoFallbackOnDamagedXRef);

        if (canInc)
        {
            writer.WriteIncrementalUpdate(_originalMemory.Span, _originalStartXRef, _objects, _dirtyObjectIds, Trailer, _nextObjectId - 1);
            return;
        }

        if (options.GarbageCollectUnusedObjects)
            EnsureReachableObjectsLoaded();
        else
            EnsureAllObjectsLoaded();

        writer.WriteDocument(_objects, Trailer, options);
    }

    public PdfSaveResult SaveDetailed(PdfSaveOptions? options = null)
    {
        options ??= new PdfSaveOptions();
        bool willUseInc = options.Incremental
                          && !_originalMemory.IsEmpty
                          && _originalStartXRef >= 0
                          && !WasRepaired
                          && (!HasDamagedXRefGenerations || !options.AutoFallbackOnDamagedXRef);

        var bytes = ToArray(options);
        int origLen = willUseInc ? _originalMemory.Length : 0;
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
        int initialCapacity = !_originalMemory.IsEmpty && options?.Incremental == true
            ? _originalMemory.Length + 4096
            : 8192;
        var buffer = new ArrayBufferWriter<byte>(initialCapacity);
        Save(buffer, options);
        return buffer.WrittenSpan.ToArray();
    }

    private static void SetOrRemove(PdfDictionary dict, string key, string? value)
    {
        if (string.IsNullOrEmpty(value)) dict.Remove(key);
        else dict.SetString(key, value);
    }

    public void Dispose()
    {
        _objects.Clear();
        _cachedPageRefs = null;
        _excludedObjectIds?.Clear();
        _lazyParser = null;
        _originalMemory = ReadOnlyMemory<byte>.Empty;
    }
}
