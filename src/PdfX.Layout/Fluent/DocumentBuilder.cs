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

    public DocumentSpec BuildSpec() => _spec;

    public PdfDocument GenerateDocument() => LayoutEngine.Render(_spec);

    public byte[] GeneratePdfBytes()
    {
        using var doc = GenerateDocument();
        return doc.ToArray();
    }
}
