using System.Text.Json.Serialization;

namespace PdfX.Layout;

public sealed class DocumentSpec
{
    public string Title { get; set; } = "Untitled Document";
    public string Author { get; set; } = "PdfX Engine";
    public double PageWidth { get; set; } = 595.28;   // A4 width in pt
    public double PageHeight { get; set; } = 841.89;  // A4 height in pt
    public double Margin { get; set; } = 42;
    public string? HeaderText { get; set; }
    public string? FooterText { get; set; } = "Page {{page}} of {{pages}}";
    public string AccentHex { get; set; } = "#2563EB";
    public List<LayoutBlock> Blocks { get; set; } = [];
}

public sealed class LayoutBlock
{
    /// <summary>Supported: heading, subheading, paragraph, keyvalues, table, callout, divider, spacer</summary>
    public string Type { get; set; } = "paragraph";
    public string? Text { get; set; }
    public double FontSize { get; set; } = 10.5;
    public bool Bold { get; set; }
    public string? ColorHex { get; set; }
    public double SpaceAfter { get; set; } = 8;

    // For keyvalues
    public List<KeyValueItem>? Items { get; set; }

    // For table
    public List<string>? Columns { get; set; }
    public List<double>? ColumnWeights { get; set; }
    public List<List<string>>? Rows { get; set; }
    public bool RepeatHeaderOnPageBreak { get; set; } = true;
}

public sealed class KeyValueItem
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false)]
[JsonSerializable(typeof(DocumentSpec))]
[JsonSerializable(typeof(LayoutBlock))]
[JsonSerializable(typeof(KeyValueItem))]
public sealed partial class PdfXLayoutJsonContext : JsonSerializerContext
{
}
