using PdfX.Core.Document;
using PdfX.Layout.Engine;

namespace PdfX.Layout.Fluent;

/// <summary>
/// QuestPDF-inspired zero-reflection fluent builder for .NET callers.
/// </summary>
public sealed class DocumentBuilder
{
    private readonly DocumentSpec _spec = new();

    private DocumentBuilder() { }

    public static DocumentBuilder Create(Action<DocumentBuilder> configure)
    {
        var builder = new DocumentBuilder();
        configure(builder);
        return builder;
    }

    public DocumentBuilder Meta(string title, string author = "PdfX")
    {
        _spec.Title = title;
        _spec.Author = author;
        return this;
    }

    public DocumentBuilder PageSize(double widthPt, double heightPt, double marginPt = 42)
    {
        _spec.PageWidth = widthPt;
        _spec.PageHeight = heightPt;
        _spec.Margin = marginPt;
        return this;
    }

    public DocumentBuilder Accent(string hex)
    {
        _spec.AccentHex = hex;
        return this;
    }

    public DocumentBuilder Header(string text)
    {
        _spec.HeaderText = text;
        return this;
    }

    public DocumentBuilder Footer(string text)
    {
        _spec.FooterText = text;
        return this;
    }

    public DocumentBuilder Language(string language)
    {
        _spec.Language = language;
        return this;
    }

    public DocumentBuilder EnablePdfUaTagging(bool enable = true)
    {
        _spec.EnablePdfUaTagging = enable;
        return this;
    }

    public DocumentBuilder Heading(string text, double size = 18)
    {
        _spec.Blocks.Add(new LayoutBlock { Type = "heading", Text = text, FontSize = size, Bold = true, SpaceAfter = 10 });
        return this;
    }

    public DocumentBuilder Subheading(string text, double size = 12.5)
    {
        _spec.Blocks.Add(new LayoutBlock { Type = "subheading", Text = text, FontSize = size, Bold = true, SpaceAfter = 6 });
        return this;
    }

    public DocumentBuilder Paragraph(string text, double size = 10.5, bool bold = false)
    {
        _spec.Blocks.Add(new LayoutBlock { Type = "paragraph", Text = text, FontSize = size, Bold = bold, SpaceAfter = 8 });
        return this;
    }

    public DocumentBuilder Callout(string text)
    {
        _spec.Blocks.Add(new LayoutBlock { Type = "callout", Text = text, FontSize = 10, SpaceAfter = 10 });
        return this;
    }

    public DocumentBuilder Divider()
    {
        _spec.Blocks.Add(new LayoutBlock { Type = "divider", SpaceAfter = 8 });
        return this;
    }

    public DocumentBuilder KeyValues(params (string Key, string Value)[] pairs)
    {
        _spec.Blocks.Add(new LayoutBlock
        {
            Type = "keyvalues",
            Items = pairs.Select(p => new KeyValueItem { Key = p.Key, Value = p.Value }).ToList(),
            SpaceAfter = 10
        });
        return this;
    }

    public DocumentBuilder Table(
        IReadOnlyList<string> columns,
        IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyList<double>? weights = null,
        bool repeatHeader = true)
    {
        _spec.Blocks.Add(new LayoutBlock
        {
            Type = "table",
            Columns = columns.ToList(),
            ColumnWeights = weights?.ToList(),
            Rows = rows.Select(r => r.ToList()).ToList(),
            RepeatHeaderOnPageBreak = repeatHeader,
            SpaceAfter = 12
        });
        return this;
    }

    public DocumentBuilder Image(byte[] imageBytes, string format, double width, double height, string altText = "")
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        _spec.Blocks.Add(new LayoutBlock
        {
            Type = "image",
            ImageBase64 = Convert.ToBase64String(imageBytes),
            ImageFormat = format,
            ImageWidth = width,
            ImageHeight = height,
            AltText = altText,
            SpaceAfter = 10
        });
        return this;
    }

    public DocumentBuilder Vector(double height, Action<List<VectorPrimitive>> configure) =>
        Vector(height, configure, null);

    public DocumentBuilder Vector(double height, Action<List<VectorPrimitive>> configure, string? altText)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var items = new List<VectorPrimitive>();
        configure(items);
        _spec.Blocks.Add(new LayoutBlock
        {
            Type = "vector",
            Height = height,
            VectorItems = items,
            AltText = altText,
            SpaceAfter = 10
        });
        return this;
    }

    public DocumentBuilder Columns(params Action<DocumentBuilder>[] columns) =>
        Columns(16, columns);

    public DocumentBuilder Columns(double gap, params Action<DocumentBuilder>[] columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var slots = new List<ColumnSlot>(columns.Length);
        foreach (var colAction in columns)
        {
            var colBuilder = new DocumentBuilder();
            colAction?.Invoke(colBuilder);
            slots.Add(new ColumnSlot { Blocks = colBuilder._spec.Blocks });
        }

        _spec.Blocks.Add(new LayoutBlock
        {
            Type = "columns",
            ColumnsCount = Math.Clamp(columns.Length, 1, 3),
            ColumnGap = gap,
            ColumnCells = slots,
            SpaceAfter = 10
        });
        return this;
    }

    public DocumentSpec BuildSpec() => _spec;

    public PdfDocument GenerateDocument() => LayoutEngine.Render(_spec);

    public byte[] GeneratePdfBytes()
    {
        using var doc = GenerateDocument();
        return doc.ToArray();
    }
}
