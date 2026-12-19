using System.Globalization;
using System.Security.Cryptography;
using PdfX.Core.Document;
using PdfX.Core.IO;
using PdfX.Core.Syntax;

namespace PdfX.Core.Security;

public sealed class PdfLtvValidationData
{
    public List<byte[]> Certificates { get; set; } = [];
    public List<byte[]> OcspResponses { get; set; } = [];
    public List<byte[]> Crls { get; set; } = [];
    public DateTimeOffset? UpdateTime { get; set; }
}

public sealed class PdfDssInfo
{
    public bool HasDss { get; init; }
    public int CertCount { get; init; }
    public int OcspCount { get; init; }
    public int CrlCount { get; init; }
    public List<string> VriKeys { get; init; } = [];
}

/// <summary>
/// Manages ISO 32000-2 §12.8.4.3 / PAdES-B-LT Document Security Store (<c>/DSS</c>) and
/// Validation-Related Information (<c>/VRI</c>) dictionaries via byte-preserving incremental updates.
/// </summary>
public static class PdfLtvStore
{
    /// <summary>
    /// Adds or merges LTV validation material (certificates, OCSP responses, CRLs, and optional <c>/VRI</c> entry)
    /// into the document's <c>/Catalog /DSS</c> dictionary and saves the document (incrementally by default
    /// so existing signatures remain cryptographically intact).
    /// </summary>
    public static PdfSaveResult AddLtvData(
        PdfDocument doc,
        PdfLtvValidationData data,
        byte[]? signatureContentsForVri = null,
        bool incremental = true)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(data);

        var catalog = doc.Catalog ?? throw new InvalidOperationException("PDF document has no /Catalog.");

        PdfObject? existingDssObj = catalog["DSS"];
        PdfDictionary? dss = doc.Resolve(existingDssObj) as PdfDictionary;
        if (dss is null)
        {
            dss = new PdfDictionary();
            dss.SetName("Type", "DSS");
            var dssRef = doc.AddObject(dss);
            catalog["DSS"] = dssRef;
            doc.MarkDirty(doc.CatalogRef);
        }
        else if (existingDssObj is PdfIndirectRef existingDssRef)
        {
            doc.MarkDirty(existingDssRef);
        }
        else
        {
            doc.MarkDirty(doc.CatalogRef);
        }

        List<PdfIndirectRef> certRefs = AppendUniqueStreams(doc, dss, "Certs", data.Certificates);
        List<PdfIndirectRef> ocspRefs = AppendUniqueStreams(doc, dss, "OCSPs", data.OcspResponses);
        List<PdfIndirectRef> crlRefs = AppendUniqueStreams(doc, dss, "CRLs", data.Crls);

        if (signatureContentsForVri is { Length: > 0 })
        {
            string vriKey = ComputeVriKey(signatureContentsForVri);

            PdfObject? vriObj = dss["VRI"];
            PdfDictionary? vriDict = doc.Resolve(vriObj) as PdfDictionary;
            if (vriDict is null)
            {
                vriDict = new PdfDictionary();
                dss["VRI"] = vriDict;
            }
            else if (vriObj is PdfIndirectRef vriRef)
            {
                doc.MarkDirty(vriRef);
            }

            PdfObject? entryObj = vriDict[vriKey];
            PdfDictionary? vriEntry = doc.Resolve(entryObj) as PdfDictionary;
            if (vriEntry is null)
            {
                vriEntry = new PdfDictionary();
                vriEntry.SetName("Type", "VRI");
                vriDict[vriKey] = doc.AddObject(vriEntry);
            }
            else if (entryObj is PdfIndirectRef entryRef)
            {
                doc.MarkDirty(entryRef);
            }

            MergeIndirectRefArray(doc, vriEntry, "Cert", certRefs);
            MergeIndirectRefArray(doc, vriEntry, "OCSP", ocspRefs);
            MergeIndirectRefArray(doc, vriEntry, "CRL", crlRefs);

            DateTimeOffset updateTime = (data.UpdateTime ?? DateTimeOffset.UtcNow).ToUniversalTime();
            vriEntry.SetString("TU", string.Create(CultureInfo.InvariantCulture, $"D:{updateTime:yyyyMMddHHmmss}+00'00'"));
        }

        return doc.SaveDetailed(new PdfSaveOptions { Incremental = incremental });
    }

    /// <summary>
    /// Opens <paramref name="pdfBytes"/>, appends LTV validation material to <c>/DSS</c> (and optional <c>/VRI</c>),
    /// and returns the saved PDF result.
    /// </summary>
    public static PdfSaveResult AddLtvDataBytes(
        ReadOnlyMemory<byte> pdfBytes,
        PdfLtvValidationData data,
        byte[]? signatureContentsForVri = null,
        bool incremental = true)
    {
        using var doc = PdfDocument.Open(pdfBytes);
        return AddLtvData(doc, data, signatureContentsForVri, incremental);
    }

    /// <summary>
    /// Inspects the <c>/Catalog /DSS</c> dictionary of a PDF document and reports counts of embedded
    /// certificates, OCSP responses, CRLs, and <c>/VRI</c> keys.
    /// </summary>
    public static PdfDssInfo InspectDss(PdfDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);

        var dss = doc.Resolve(doc.Catalog?["DSS"]) as PdfDictionary;
        if (dss is null)
            return new PdfDssInfo { HasDss = false };

        int certCount = (doc.Resolve(dss["Certs"]) as PdfArray)?.Count ?? 0;
        int ocspCount = (doc.Resolve(dss["OCSPs"]) as PdfArray)?.Count ?? 0;
        int crlCount = (doc.Resolve(dss["CRLs"]) as PdfArray)?.Count ?? 0;

        var vriKeys = new List<string>();
        if (doc.Resolve(dss["VRI"]) is PdfDictionary vri)
        {
            foreach (var kv in vri.Entries)
                vriKeys.Add(kv.Key);
            vriKeys.Sort(StringComparer.Ordinal);
        }

        return new PdfDssInfo
        {
            HasDss = true,
            CertCount = certCount,
            OcspCount = ocspCount,
            CrlCount = crlCount,
            VriKeys = vriKeys
        };
    }

    /// <summary>
    /// Computes the ISO 32000-2 §12.8.4.3 <c>/VRI</c> dictionary key: the uppercase 40-character SHA-1 hex digest
    /// of the DER-encoded signature <c>/Contents</c> payload (after trimming any trailing zero-padding).
    /// </summary>
    public static string ComputeVriKey(ReadOnlySpan<byte> signatureContents)
    {
        ReadOnlySpan<byte> trimmed = TrimDerPadding(signatureContents);
        byte[] sha1 = SHA1.HashData(trimmed);
        return Convert.ToHexString(sha1);
    }

    private static List<PdfIndirectRef> AppendUniqueStreams(
        PdfDocument doc,
        PdfDictionary dss,
        string arrayKey,
        List<byte[]> items)
    {
        var refs = new List<PdfIndirectRef>(items.Count);
        if (items.Count == 0)
            return refs;

        PdfObject? arrObj = dss[arrayKey];
        PdfArray? arr = doc.Resolve(arrObj) as PdfArray;
        if (arr is null)
        {
            arr = new PdfArray();
            dss[arrayKey] = arr;
        }
        else if (arrObj is PdfIndirectRef arrRef)
        {
            doc.MarkDirty(arrRef);
        }

        // Index existing stream contents by SHA-256 to avoid duplicate streams when merging
        var existingByHash = new Dictionary<string, PdfIndirectRef>(StringComparer.Ordinal);
        foreach (var item in arr.Items)
        {
            if (item is PdfIndirectRef ir && doc.Resolve(ir) is PdfStream existingStream)
            {
                try
                {
                    byte[] decoded = existingStream.GetDecodedBytes(doc.ParserOptions);
                    string hash = Convert.ToHexString(SHA256.HashData(decoded));
                    existingByHash.TryAdd(hash, ir);
                }
                catch
                {
                    // Ignore unreadable pre-existing streams
                }
            }
        }

        foreach (byte[] payload in items)
        {
            if (payload is null || payload.Length == 0)
                continue;

            string hash = Convert.ToHexString(SHA256.HashData(payload));
            if (existingByHash.TryGetValue(hash, out PdfIndirectRef? existingRef))
            {
                refs.Add(existingRef);
                continue;
            }

            var stm = new PdfStream(new PdfDictionary(), Array.Empty<byte>());
            stm.SetUncompressedBytes(payload, compress: true);
            PdfIndirectRef stmRef = doc.AddObject(stm);
            arr.Add(stmRef);
            existingByHash[hash] = stmRef;
            refs.Add(stmRef);
        }

        return refs;
    }

    private static void MergeIndirectRefArray(
        PdfDocument doc,
        PdfDictionary dict,
        string arrayKey,
        List<PdfIndirectRef> refsToAdd)
    {
        if (refsToAdd.Count == 0)
            return;

        PdfObject? arrObj = dict[arrayKey];
        PdfArray? arr = doc.Resolve(arrObj) as PdfArray;
        if (arr is null)
        {
            arr = new PdfArray();
            dict[arrayKey] = arr;
        }
        else if (arrObj is PdfIndirectRef arrRef)
        {
            doc.MarkDirty(arrRef);
        }

        var existingObjNums = new HashSet<int>();
        foreach (var item in arr.Items)
        {
            if (item is PdfIndirectRef ir)
                existingObjNums.Add(ir.ObjectNumber);
        }

        foreach (var r in refsToAdd)
        {
            if (existingObjNums.Add(r.ObjectNumber))
                arr.Add(r);
        }
    }

    internal static ReadOnlySpan<byte> TrimDerPadding(ReadOnlySpan<byte> raw)
    {
        if (raw.Length >= 2 && raw[0] == 0x30)
        {
            byte lenByte = raw[1];
            if (lenByte < 0x80)
            {
                int total = 2 + lenByte;
                if (total <= raw.Length)
                    return raw[..total];
            }
            else if (lenByte != 0x80)
            {
                int numLenBytes = lenByte & 0x7F;
                if (numLenBytes >= 1 && numLenBytes <= 4 && 2 + numLenBytes <= raw.Length)
                {
                    long len = 0;
                    for (int i = 0; i < numLenBytes; i++)
                        len = (len << 8) | raw[2 + i];
                    long total = 2L + numLenBytes + len;
                    if (total > 0 && total <= raw.Length)
                        return raw[..(int)total];
                }
            }
        }

        int end = raw.Length;
        while (end > 0 && raw[end - 1] == 0)
            end--;
        return end == raw.Length ? raw : raw[..end];
    }
}
