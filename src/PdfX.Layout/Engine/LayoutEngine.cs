using System.Globalization;
using System.Text;
using System.Text.Json;
using PdfX.Core.Document;
using PdfX.Core.Fonts;

namespace PdfX.Layout.Engine;

/// <summary>
/// Deterministic multi-page PDF layout engine with word wrapping, callouts, key-value grids,
/// and auto-paginating tables with repeating headers.
/// </summary>
public static class LayoutEngine
{
    private static readonly TrueTypeFontMetrics Metrics = new();

    public static PdfDocument RenderJson(string jsonSpec)
    {
        var spec = JsonSerializer.Deserialize(jsonSpec, PdfXLayoutJsonContext.Default.DocumentSpec)
            ?? throw new InvalidDataException("Invalid DocumentSpec JSON.");
        return Render(spec);
    }

    public static PdfDocument Render(DocumentSpec spec)
    {
        var doc = PdfDocument.Create();
        doc.SetMetadata(new PdfMetadata
        {
            Title = spec.Title,
            Author = spec.Author,
            Creator = "PdfX.Layout 0.5",
            Producer = "PdfX NetWasm Engine"
        });

        double pageW = spec.PageWidth > 100 ? spec.PageWidth : 595.28;
        double pageH = spec.PageHeight > 100 ? spec.PageHeight : 841.89;
        double margin = Math.Clamp(spec.Margin, 18, 120);
        double contentW = pageW - (margin * 2);
        double topStart = pageH - margin - (string.IsNullOrWhiteSpace(spec.HeaderText) ? 0 : 18);
        double bottomLimit = margin + (string.IsNullOrWhiteSpace(spec.FooterText) ? 0 : 20);
        var accent = ParseHexRgb(spec.AccentHex);

        var pageBuffers = new List<StringBuilder>();
        StringBuilder current = NewPage(doc, pageBuffers, pageW, pageH);
        double y = topStart;

        void EnsureSpace(double neededHeight)
        {
            if (y - neededHeight < bottomLimit)
            {
                current = NewPage(doc, pageBuffers, pageW, pageH);
                y = topStart;
            }
        }

        foreach (var block in spec.Blocks)
        {
            switch (block.Type.ToLowerInvariant())
            {
                case "heading":
                {
                    double fs = block.FontSize > 0 ? block.FontSize : 18;
                    var lines = WrapText(block.Text ?? "", contentW, fs);
                    double lineH = fs * 1.3;
                    EnsureSpace(lines.Count * lineH + 6);
                    var color = string.IsNullOrWhiteSpace(block.ColorHex) ? accent : ParseHexRgb(block.ColorHex);
                    foreach (var line in lines)
                    {
                        y -= lineH;
                        DrawText(current, "/F2", fs, margin, y, line, color);
                    }
                    y -= block.SpaceAfter;
                    break;
                }

                case "subheading":
                {
                    double fs = block.FontSize > 0 ? block.FontSize : 12.5;
                    var lines = WrapText(block.Text ?? "", contentW, fs);
                    double lineH = fs * 1.35;
                    EnsureSpace(lines.Count * lineH + 4);
                    var color = string.IsNullOrWhiteSpace(block.ColorHex) ? (0.12, 0.16, 0.24) : ParseHexRgb(block.ColorHex);
                    foreach (var line in lines)
                    {
                        y -= lineH;
                        DrawText(current, "/F2", fs, margin, y, line, color);
                    }
                    y -= block.SpaceAfter;
                    break;
                }

                case "paragraph":
                {
                    double fs = block.FontSize > 0 ? block.FontSize : 10.5;
                    var lines = WrapText(block.Text ?? "", contentW, fs);
                    double lineH = fs * 1.45;
                    string font = block.Bold ? "/F2" : "/F1";
                    var color = string.IsNullOrWhiteSpace(block.ColorHex) ? (0.15, 0.18, 0.22) : ParseHexRgb(block.ColorHex);
                    foreach (var line in lines)
                    {
                        EnsureSpace(lineH);
                        y -= lineH;
                        DrawText(current, font, fs, margin, y, line, color);
                    }
                    y -= block.SpaceAfter;
                    break;
                }

                case "callout":
                {
                    double fs = block.FontSize > 0 ? block.FontSize : 10;
                    var lines = WrapText(block.Text ?? "", contentW - 24, fs);
                    double lineH = fs * 1.45;
                    double boxH = lines.Count * lineH + 16;
                    EnsureSpace(boxH);
                    double boxBottom = y - boxH;
                    // Soft fill + accent left stripe
                    current.AppendLine($"q 0.94 0.96 0.99 rg {F(margin)} {F(boxBottom)} {F(contentW)} {F(boxH)} re f Q");
                    current.AppendLine($"q {F(accent.R)} {F(accent.G)} {F(accent.B)} rg {F(margin)} {F(boxBottom)} 3.5 {F(boxH)} re f Q");
                    double ty = y - 8;
                    foreach (var line in lines)
                    {
                        ty -= lineH;
                        DrawText(current, "/F1", fs, margin + 12, ty + 3, line, (0.12, 0.16, 0.24));
                    }
                    y = boxBottom - block.SpaceAfter;
                    break;
                }

                case "divider":
                {
                    EnsureSpace(10);
                    y -= 4;
                    current.AppendLine($"q 0.82 0.85 0.90 RG 0.75 w {F(margin)} {F(y)} m {F(margin + contentW)} {F(y)} l S Q");
                    y -= block.SpaceAfter;
                    break;
                }

                case "spacer":
                {
                    y -= Math.Max(4, block.SpaceAfter);
                    break;
                }

                case "keyvalues":
                {
                    if (block.Items is null || block.Items.Count == 0) break;
                    int cols = 2;
                    double colW = contentW / cols;
                    double rowH = 26;
                    for (int i = 0; i < block.Items.Count; i += cols)
                    {
                        EnsureSpace(rowH);
                        for (int c = 0; c < cols && i + c < block.Items.Count; c++)
                        {
                            var kv = block.Items[i + c];
                            double x = margin + c * colW;
                            DrawText(current, "/F2", 8.5, x, y - 10, kv.Key.ToUpperInvariant(), (0.42, 0.46, 0.54));
                            DrawText(current, "/F1", 10.5, x, y - 22, kv.Value, (0.09, 0.12, 0.18));
                        }
                        y -= rowH;
                    }
                    y -= block.SpaceAfter;
                    break;
                }

                case "table":
                {
                    if (block.Columns is null || block.Columns.Count == 0) break;
                    var colWidths = ComputeColumnWidths(block.Columns.Count, block.ColumnWeights, contentW);
                    double headerH = 24;
                    double rowH = 21;

                    void DrawTableHeader()
                    {
                        double rectY = y - headerH;
                        current.AppendLine($"q {F(accent.R)} {F(accent.G)} {F(accent.B)} rg {F(margin)} {F(rectY)} {F(contentW)} {F(headerH)} re f Q");
                        double cx = margin;
                        for (int c = 0; c < block.Columns.Count; c++)
                        {
                            DrawText(current, "/F2", 9.5, cx + 6, rectY + 8, TruncateToWidth(block.Columns[c], colWidths[c] - 12, 9.5), (1, 1, 1));
                            cx += colWidths[c];
                        }
                        y = rectY;
                    }

                    EnsureSpace(headerH + rowH);
                    DrawTableHeader();

                    var rows = block.Rows ?? [];
                    for (int r = 0; r < rows.Count; r++)
                    {
                        if (y - rowH < bottomLimit)
                        {
                            current = NewPage(doc, pageBuffers, pageW, pageH);
                            y = topStart;
                            if (block.RepeatHeaderOnPageBreak)
                                DrawTableHeader();
                        }

                        double rectY = y - rowH;
                        if (r % 2 == 1)
                            current.AppendLine($"q 0.96 0.97 0.98 rg {F(margin)} {F(rectY)} {F(contentW)} {F(rowH)} re f Q");

                        current.AppendLine($"q 0.88 0.90 0.93 RG 0.5 w {F(margin)} {F(rectY)} m {F(margin + contentW)} {F(rectY)} l S Q");

                        double cx = margin;
                        var row = rows[r];
                        for (int c = 0; c < block.Columns.Count; c++)
                        {
                            string cell = c < row.Count ? row[c] : "";
                            DrawText(current, "/F1", 9.2, cx + 6, rectY + 6.5, TruncateToWidth(cell, colWidths[c] - 12, 9.2), (0.14, 0.17, 0.22));
                            cx += colWidths[c];
                        }
                        y = rectY;
                    }
                    y -= block.SpaceAfter;
                    break;
                }
            }
        }

        // Stamp headers & footers with accurate total page count and flush streams
        int totalPages = pageBuffers.Count;
        for (int i = 0; i < totalPages; i++)
        {
            var sb = pageBuffers[i];
            if (!string.IsNullOrWhiteSpace(spec.HeaderText))
            {
                string hdr = spec.HeaderText
                    .Replace("{{page}}", (i + 1).ToString())
                    .Replace("{{pages}}", totalPages.ToString());
                DrawText(sb, "/F2", 8.5, margin, pageH - margin + 6, hdr, (0.45, 0.50, 0.58));
                sb.AppendLine($"q 0.86 0.88 0.92 RG 0.5 w {F(margin)} {F(pageH - margin + 1)} m {F(pageW - margin)} {F(pageH - margin + 1)} l S Q");
            }
            if (!string.IsNullOrWhiteSpace(spec.FooterText))
            {
                string ftr = spec.FooterText
                    .Replace("{{page}}", (i + 1).ToString())
                    .Replace("{{pages}}", totalPages.ToString());
                sb.AppendLine($"q 0.86 0.88 0.92 RG 0.5 w {F(margin)} {F(margin - 4)} m {F(pageW - margin)} {F(margin - 4)} l S Q");
                DrawText(sb, "/F1", 8.5, margin, margin - 16, ftr, (0.45, 0.50, 0.58));
            }
            doc.SetPageContentBytes(i, Encoding.Latin1.GetBytes(sb.ToString()), compress: true);
        }

        return doc;
    }

    private static StringBuilder NewPage(PdfDocument doc, List<StringBuilder> buffers, double w, double h)
    {
        doc.AddBlankPage(w, h);
        var sb = new StringBuilder(2048);
        buffers.Add(sb);
        return sb;
    }

    private static void DrawText(StringBuilder sb, string font, double size, double x, double y, string text, (double R, double G, double B) rgb)
    {
        sb.AppendLine($"q {F(rgb.R)} {F(rgb.G)} {F(rgb.B)} rg BT {font} {F(size)} Tf {F(x)} {F(y)} Td ({PdfPageOperations.EscapePdf(text)}) Tj ET Q");
    }

    private static List<string> WrapText(string text, double maxWidth, double fontSize)
    {
        var lines = new List<string>();
        foreach (var rawPara in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(rawPara))
            {
                lines.Add("");
                continue;
            }
            var words = rawPara.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var current = new StringBuilder();
            foreach (var word in words)
            {
                string candidate = current.Length == 0 ? word : $"{current} {word}";
                if (Metrics.MeasureText(candidate, fontSize) <= maxWidth || current.Length == 0)
                {
                    if (current.Length > 0) current.Append(' ');
                    current.Append(word);
                }
                else
                {
                    lines.Add(current.ToString());
                    current.Clear();
                    current.Append(word);
                }
            }
            if (current.Length > 0) lines.Add(current.ToString());
        }
        return lines;
    }

    private static string TruncateToWidth(string text, double maxWidth, double fontSize)
    {
        if (Metrics.MeasureText(text, fontSize) <= maxWidth) return text;
        int len = text.Length;
        while (len > 3 && Metrics.MeasureText(text[..len] + "...", fontSize) > maxWidth)
            len--;
        return len <= 3 ? text[..Math.Min(3, text.Length)] : text[..len] + "...";
    }

    private static double[] ComputeColumnWidths(int count, List<double>? weights, double totalWidth)
    {
        var w = new double[count];
        double sum = 0;
        for (int i = 0; i < count; i++)
        {
            double weight = weights is not null && i < weights.Count && weights[i] > 0 ? weights[i] : 1.0;
            w[i] = weight;
            sum += weight;
        }
        for (int i = 0; i < count; i++)
            w[i] = (w[i] / sum) * totalWidth;
        return w;
    }

    private static (double R, double G, double B) ParseHexRgb(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return (0.15, 0.39, 0.92);
        string clean = hex.Trim().TrimStart('#');
        if (clean.Length == 6 && int.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
            return (((rgb >> 16) & 0xFF) / 255.0, ((rgb >> 8) & 0xFF) / 255.0, (rgb & 0xFF) / 255.0);
        return (0.15, 0.39, 0.92);
    }

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
