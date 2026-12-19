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
    public string Language { get; set; } = "en-US";
    public bool EnablePdfUaTagging { get; set; } = false;
    public List<LayoutBlock> Blocks { get; set; } = [];
}

public sealed class LayoutBlock
{
    /// <summary>Supported: heading, subheading, paragraph, keyvalues, table, callout, divider, spacer, image, vector, columns</summary>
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

    // For image
    public string? ImageBase64 { get; set; }
    public string? ImageFormat { get; set; }
    public double ImageWidth { get; set; }
    public double ImageHeight { get; set; }
    public string? AltText { get; set; }

    // For vector
    public double Height { get; set; }
    public List<VectorPrimitive>? VectorItems { get; set; }

    // For columns
    public int ColumnsCount { get; set; } = 2;
    public double ColumnGap { get; set; } = 16;
    public List<ColumnSlot>? ColumnCells { get; set; }
}

public sealed class KeyValueItem
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public sealed class VectorPrimitive
{
    /// <summary>Supported: rect, line, circle</summary>
    public string Kind { get; set; } = "rect";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }
    public double Radius { get; set; }
    public string? FillHex { get; set; }
    public string? StrokeHex { get; set; }
    public double LineWidth { get; set; } = 1.0;
}

public sealed class ColumnSlot
{
    public List<LayoutBlock> Blocks { get; set; } = [];
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false)]
[JsonSerializable(typeof(DocumentSpec))]
[JsonSerializable(typeof(LayoutBlock))]
[JsonSerializable(typeof(KeyValueItem))]
[JsonSerializable(typeof(VectorPrimitive))]
[JsonSerializable(typeof(ColumnSlot))]
public sealed partial class PdfXLayoutJsonContext : JsonSerializerContext
{
}
