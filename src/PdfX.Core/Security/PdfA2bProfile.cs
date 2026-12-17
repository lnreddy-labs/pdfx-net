using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PdfX.Core.Color;
using PdfX.Core.Document;
using PdfX.Core.Syntax;

namespace PdfX.Core.Security;

/// <summary>
/// Configuration options for <see cref="PdfA2bProfile.Apply"/>.
/// </summary>
public sealed class PdfA2bOptions
{
    public string? Title { get; set; }
    public string? Author { get; set; }
    public string? Subject { get; set; }
    public string? Keywords { get; set; }
    public string? Creator { get; set; }
    public string? Producer { get; set; }

    public DateTimeOffset? CreateDate { get; set; }
    public DateTimeOffset? ModifyDate { get; set; }
    public DateTimeOffset? MetadataDate { get; set; }

    public string OutputConditionIdentifier { get; set; } = "sRGB IEC61966-2.1";
    public string OutputCondition { get; set; } = "sRGB IEC61966-2.1";
    public string RegistryName { get; set; } = "http://www.color.org";
    public string OutputInfo { get; set; } = "sRGB IEC61966-2.1";

    public bool EnsureFileId { get; set; } = true;
    public bool CompressIccProfile { get; set; } = true;

    /// <summary>
    /// Optional custom ICC profile bytes. When null, the built-in programmatic sRGB ICC v2 profile is embedded.
    /// </summary>
    public byte[]? CustomIccProfile { get; set; }

    /// <summary>
    /// Number of color components (<c>/N</c>) for the embedded ICC profile (3 for sRGB).
    /// </summary>
    public int IccComponentCount { get; set; } = 3;
}

/// <summary>
/// Applies PDF/A-2b (ISO 19005-2) document-level requirements: synchronized XMP and <c>/Info</c> metadata,
/// <c>/OutputIntents</c> with an embedded sRGB ICC v2 profile, and trailer file <c>/ID</c>.
/// </summary>
public static class PdfA2bProfile
{
    /// <summary>
    /// Applies full PDF/A-2b profile metadata, sRGB <c>/OutputIntents</c>, synchronized <c>/Info</c> + XMP,
    /// PDF 1.7 version, and trailer <c>/ID</c> to the document.
    /// </summary>
    public static void Apply(PdfDocument doc, PdfA2bOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        options ??= new PdfA2bOptions();

        var catalog = doc.Catalog ?? throw new InvalidOperationException("Document has no /Root catalog.");
        doc.Version = "1.7";

        // 1. Resolve or create /Info dictionary and merge metadata values
        var infoRef = doc.Trailer.GetRef("Info");
        var info = doc.Resolve(infoRef) as PdfDictionary;
        if (info is null)
        {
            info = new PdfDictionary();
            infoRef = doc.AddObject(info);
            doc.Trailer["Info"] = infoRef;
        }
        else
        {
            doc.MarkDirty(infoRef);
        }

        string? title = Coalesce(options.Title, info.GetString("Title"));
        string? author = Coalesce(options.Author, info.GetString("Author"));
        string? subject = Coalesce(options.Subject, info.GetString("Subject"));
        string? keywords = Coalesce(options.Keywords, info.GetString("Keywords"));
        string? creator = Coalesce(options.Creator, info.GetString("Creator")) ?? "PdfX";
        string? producer = Coalesce(options.Producer, info.GetString("Producer")) ?? "PdfX NetWasm Engine 0.7";

        DateTimeOffset nowUtc = TruncateToSeconds(DateTimeOffset.UtcNow);
        DateTimeOffset createDate = TruncateToSeconds(options.CreateDate ?? TryParseOrDefault(info.GetString("CreationDate"), nowUtc));
        DateTimeOffset modifyDate = TruncateToSeconds(options.ModifyDate ?? createDate);
        DateTimeOffset metadataDate = TruncateToSeconds(options.MetadataDate ?? modifyDate);

        // Sync /Info dictionary with exact values written into XMP
        SetOrRemove(info, "Title", title);
        SetOrRemove(info, "Author", author);
        SetOrRemove(info, "Subject", subject);
        SetOrRemove(info, "Keywords", keywords);
        SetOrRemove(info, "Creator", creator);
        SetOrRemove(info, "Producer", producer);
        info.SetString("CreationDate", FormatPdfDate(createDate));
        info.SetString("ModDate", FormatPdfDate(modifyDate));

        // 2. Build and attach uncompressed XMP Metadata stream (ISO 19005-2, clause 6.6)
        string xmp = BuildXmpPacket(
            title: title,
            author: author,
            subject: subject,
            keywords: keywords,
            creatorTool: creator,
            producer: producer,
            createDate: createDate,
            modifyDate: modifyDate,
            metadataDate: metadataDate);

        var metaDict = new PdfDictionary();
        metaDict.SetName("Type", "Metadata");
        metaDict.SetName("Subtype", "XML");
        byte[] xmpBytes = Encoding.UTF8.GetBytes(xmp);
        var metaStream = new PdfStream(metaDict, xmpBytes);
        metaStream.SetUncompressedBytes(xmpBytes, compress: false);
        catalog["Metadata"] = doc.AddObject(metaStream);

        // 3. Embed sRGB ICC v2 profile and attach /OutputIntents (/S /GTS_PDFA1)
        byte[] iccBytes = options.CustomIccProfile is { Length: > 0 }
            ? options.CustomIccProfile.ToArray()
            : SrgbIccProfile.CreateBytes();

        var iccDict = new PdfDictionary();
        iccDict.SetInt("N", options.IccComponentCount);
        var iccStream = new PdfStream(iccDict, Array.Empty<byte>());
        iccStream.SetUncompressedBytes(iccBytes, compress: options.CompressIccProfile);
        var iccRef = doc.AddObject(iccStream);

        var intentDict = new PdfDictionary();
        intentDict.SetName("Type", "OutputIntent");
        intentDict.SetName("S", "GTS_PDFA1");
        intentDict.SetString("OutputConditionIdentifier", options.OutputConditionIdentifier);
        intentDict.SetString("OutputCondition", options.OutputCondition);
        intentDict.SetString("RegistryName", options.RegistryName);
        intentDict.SetString("Info", options.OutputInfo);
        intentDict["DestOutputProfile"] = iccRef;
        var intentRef = doc.AddObject(intentDict);

        var intents = doc.Resolve(catalog["OutputIntents"]) as PdfArray;
        if (intents is null)
        {
            intents = new PdfArray(intentRef);
            catalog["OutputIntents"] = intents;
        }
        else
        {
            int existingIdx = -1;
            for (int i = 0; i < intents.Count; i++)
            {
                if (doc.Resolve(intents[i]) is PdfDictionary existing &&
                    string.Equals(existing.GetName("S"), "GTS_PDFA1", StringComparison.Ordinal))
                {
                    existingIdx = i;
                    break;
                }
            }
            if (existingIdx >= 0) intents[existingIdx] = intentRef;
            else intents.Add(intentRef);

            if (catalog["OutputIntents"] is PdfIndirectRef intentsRef)
                doc.MarkDirty(intentsRef);
        }

        doc.MarkDirty(doc.CatalogRef);

        // 4. Ensure trailer /ID (two identical-length byte strings, ISO 19005-2 clause 6.1.3)
        if (options.EnsureFileId)
        {
            EnsureTrailerFileId(doc, title, author, producer, createDate, modifyDate);
        }
    }

    /// <summary>
    /// Backward-compatible helper that attaches a minimal PDF/A-2b XMP metadata stream with title and author.
    /// </summary>
    public static void ApplyXmpMetadata(PdfDocument doc, string title, string author)
    {
        ArgumentNullException.ThrowIfNull(doc);

        string xmp =
            "<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n" +
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">\n" +
            "  <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n" +
            "    <rdf:Description rdf:about=\"\" xmlns:pdfaid=\"http://www.aiim.org/pdfa/ns/id/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">\n" +
            "      <pdfaid:part>2</pdfaid:part>\n" +
            "      <pdfaid:conformance>B</pdfaid:conformance>\n" +
            $"      <dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">{EscapeXml(title)}</rdf:li></rdf:Alt></dc:title>\n" +
            $"      <dc:creator><rdf:Seq><rdf:li>{EscapeXml(author)}</rdf:li></rdf:Seq></dc:creator>\n" +
            "    </rdf:Description>\n" +
            "  </rdf:RDF>\n" +
            "</x:xmpmeta>\n" +
            "<?xpacket end=\"w\"?>";

        var dict = new PdfDictionary();
        dict.SetName("Type", "Metadata");
        dict.SetName("Subtype", "XML");
        byte[] bytes = Encoding.UTF8.GetBytes(xmp);
        var stm = new PdfStream(dict, bytes);
        stm.SetUncompressedBytes(bytes, compress: false);

        if (doc.Catalog is not null)
        {
            doc.Catalog["Metadata"] = doc.AddObject(stm);
            doc.MarkDirty(doc.CatalogRef);
        }
    }

    /// <summary>
    /// Formats a <see cref="DateTimeOffset"/> as a PDF date string (<c>D:YYYYMMDDHHmmSSZ</c> or <c>D:YYYYMMDDHHmmSS+HH'mm'</c>).
    /// </summary>
    public static string FormatPdfDate(DateTimeOffset dt)
    {
        string core = dt.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        if (dt.Offset == TimeSpan.Zero)
            return $"D:{core}Z";

        char sign = dt.Offset < TimeSpan.Zero ? '-' : '+';
        TimeSpan abs = dt.Offset.Duration();
        return $"D:{core}{sign}{abs.Hours:D2}'{abs.Minutes:D2}'";
    }

    /// <summary>
    /// Formats a <see cref="DateTimeOffset"/> as an XMP ISO 8601 date string (<c>YYYY-MM-DDTHH:mm:ssZ</c> or <c>+HH:mm</c>).
    /// </summary>
    public static string FormatIso8601Date(DateTimeOffset dt)
    {
        string core = dt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        if (dt.Offset == TimeSpan.Zero)
            return core + "Z";

        char sign = dt.Offset < TimeSpan.Zero ? '-' : '+';
        TimeSpan abs = dt.Offset.Duration();
        return $"{core}{sign}{abs.Hours:D2}:{abs.Minutes:D2}";
    }

    /// <summary>
    /// Parses a PDF date string (<c>D:YYYY[MM[DD[HH[mm[SS[Z|+HH'mm'|-HH'mm']]]]]]</c>) into a <see cref="DateTimeOffset"/>.
    /// </summary>
    public static bool TryParsePdfDate(string? pdfDate, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(pdfDate)) return false;

        ReadOnlySpan<char> s = pdfDate.AsSpan().Trim();
        if (s.StartsWith("D:", StringComparison.Ordinal))
            s = s[2..];

        if (s.Length < 4 || !int.TryParse(s[..4], NumberStyles.None, CultureInfo.InvariantCulture, out int year))
            return false;

        int pos = 4;
        int month = ReadTwoDigits(s, ref pos, 1);
        int day = ReadTwoDigits(s, ref pos, 1);
        int hour = ReadTwoDigits(s, ref pos, 0);
        int minute = ReadTwoDigits(s, ref pos, 0);
        int second = ReadTwoDigits(s, ref pos, 0);

        TimeSpan offset = TimeSpan.Zero;
        if (pos < s.Length)
        {
            char tz = s[pos];
            if (tz == 'Z' || tz == 'z')
            {
                offset = TimeSpan.Zero;
            }
            else if (tz == '+' || tz == '-')
            {
                pos++;
                int tzHour = ReadTwoDigits(s, ref pos, 0);
                if (pos < s.Length && s[pos] == '\'') pos++;
                int tzMin = ReadTwoDigits(s, ref pos, 0);
                offset = new TimeSpan(tzHour, tzMin, 0);
                if (tz == '-') offset = -offset;
            }
        }

        try
        {
            result = new DateTimeOffset(year, month, day, hour, minute, second, offset);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static int ReadTwoDigits(ReadOnlySpan<char> s, ref int pos, int defaultValue)
    {
        if (pos + 2 <= s.Length && char.IsAsciiDigit(s[pos]) && char.IsAsciiDigit(s[pos + 1]))
        {
            int val = (s[pos] - '0') * 10 + (s[pos + 1] - '0');
            pos += 2;
            return val;
        }
        return defaultValue;
    }

    private static string BuildXmpPacket(
        string? title,
        string? author,
        string? subject,
        string? keywords,
        string? creatorTool,
        string? producer,
        DateTimeOffset createDate,
        DateTimeOffset modifyDate,
        DateTimeOffset metadataDate)
    {
        var sb = new StringBuilder(1024);
        sb.Append("<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n");
        sb.Append("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">\n");
        sb.Append("  <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n");
        sb.Append("    <rdf:Description rdf:about=\"\"\n");
        sb.Append("      xmlns:pdfaid=\"http://www.aiim.org/pdfa/ns/id/\"\n");
        sb.Append("      xmlns:dc=\"http://purl.org/dc/elements/1.1/\"\n");
        sb.Append("      xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\"\n");
        sb.Append("      xmlns:pdf=\"http://ns.adobe.com/pdf/1.3/\">\n");
        sb.Append("      <pdfaid:part>2</pdfaid:part>\n");
        sb.Append("      <pdfaid:conformance>B</pdfaid:conformance>\n");

        if (!string.IsNullOrEmpty(title))
            sb.Append($"      <dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">{EscapeXml(title)}</rdf:li></rdf:Alt></dc:title>\n");

        if (!string.IsNullOrEmpty(author))
            sb.Append($"      <dc:creator><rdf:Seq><rdf:li>{EscapeXml(author)}</rdf:li></rdf:Seq></dc:creator>\n");

        if (!string.IsNullOrEmpty(subject))
            sb.Append($"      <dc:description><rdf:Alt><rdf:li xml:lang=\"x-default\">{EscapeXml(subject)}</rdf:li></rdf:Alt></dc:description>\n");

        if (!string.IsNullOrEmpty(keywords))
            sb.Append($"      <pdf:Keywords>{EscapeXml(keywords)}</pdf:Keywords>\n");

        if (!string.IsNullOrEmpty(producer))
            sb.Append($"      <pdf:Producer>{EscapeXml(producer)}</pdf:Producer>\n");

        if (!string.IsNullOrEmpty(creatorTool))
            sb.Append($"      <xmp:CreatorTool>{EscapeXml(creatorTool)}</xmp:CreatorTool>\n");

        sb.Append($"      <xmp:CreateDate>{FormatIso8601Date(createDate)}</xmp:CreateDate>\n");
        sb.Append($"      <xmp:ModifyDate>{FormatIso8601Date(modifyDate)}</xmp:ModifyDate>\n");
        sb.Append($"      <xmp:MetadataDate>{FormatIso8601Date(metadataDate)}</xmp:MetadataDate>\n");

        sb.Append("    </rdf:Description>\n");
        sb.Append("  </rdf:RDF>\n");
        sb.Append("</x:xmpmeta>\n");
        sb.Append("<?xpacket end=\"w\"?>");
        return sb.ToString();
    }

    private static void EnsureTrailerFileId(
        PdfDocument doc,
        string? title,
        string? author,
        string? producer,
        DateTimeOffset createDate,
        DateTimeOffset modifyDate)
    {
        string seed = $"{title}|{author}|{producer}|{createDate:O}|{modifyDate:O}|{doc.PageCount}|{doc.Objects.Count}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        byte[] newId = hash[..16];

        if (doc.Trailer["ID"] is PdfArray existing &&
            existing.Count == 2 &&
            existing[0] is PdfString first &&
            first.Bytes.Length > 0)
        {
            byte[] secondBytes = first.Bytes.Length <= hash.Length
                ? hash[..first.Bytes.Length]
                : newId;
            if (secondBytes.Length != first.Bytes.Length)
            {
                // Keep both byte strings identical length as required by ISO 32000-1 / PDF/A-2b
                secondBytes = first.Bytes.ToArray();
            }
            doc.Trailer["ID"] = new PdfArray(
                new PdfString(first.Bytes.ToArray(), isHex: true),
                new PdfString(secondBytes, isHex: true));
            return;
        }

        doc.Trailer["ID"] = new PdfArray(
            new PdfString(newId, isHex: true),
            new PdfString(newId.ToArray(), isHex: true));
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset dt) =>
        new(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, dt.Second, dt.Offset);

    private static DateTimeOffset TryParseOrDefault(string? pdfDate, DateTimeOffset fallback) =>
        TryParsePdfDate(pdfDate, out var parsed) ? parsed : fallback;

    private static string? Coalesce(string? preferred, string? fallback) =>
        !string.IsNullOrEmpty(preferred) ? preferred : (!string.IsNullOrEmpty(fallback) ? fallback : null);

    private static void SetOrRemove(PdfDictionary dict, string key, string? value)
    {
        if (string.IsNullOrEmpty(value)) dict.Remove(key);
        else dict.SetString(key, value);
    }

    private static string EscapeXml(string s) =>
        s.Replace("&", "&amp;")
         .Replace("<", "&lt;")
         .Replace(">", "&gt;")
         .Replace("\"", "&quot;")
         .Replace("'", "&apos;");
}
