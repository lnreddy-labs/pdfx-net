using System.Globalization;
using System.Text;
using System.Text.Json;
using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.Media;
using PdfX.Core.Syntax;

namespace PdfX.Layout.Engine;

/// <summary>
/// Deterministic multi-page PDF layout engine with word wrapping, callouts, key-value grids,
/// auto-paginating tables with repeating headers, images, vector paths, multi-column flow,
/// and optional PDF/UA-1 (ISO 14289-1) accessibility tagging.
/// </summary>
public static class LayoutEngine
{
    private static readonly TrueTypeFontMetrics Metrics = new();
    private const double CircleBezierK = 0.5522847498307936;

    public static PdfDocument RenderJson(string jsonSpec)
    {
        var spec = JsonSerializer.Deserialize(jsonSpec, PdfXLayoutJsonContext.Default.DocumentSpec)
            ?? throw new InvalidDataException("Invalid DocumentSpec JSON.");
        return Render(spec);
    }

    public static PdfDocument Render(DocumentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var doc = PdfDocument.Create();
        doc.SetMetadata(new PdfMetadata
        {
            Title = spec.Title,
            Author = spec.Author,
            Creator = "PdfX.Layout 0.9",
            Producer = "PdfX NetWasm Engine"
        });

        double pageW = spec.PageWidth > 100 ? spec.PageWidth : 595.28;
        double pageH = spec.PageHeight > 100 ? spec.PageHeight : 841.89;
        double margin = Math.Clamp(spec.Margin, 18, 120);
        double contentW = pageW - (margin * 2);
        double topStart = pageH - margin - (string.IsNullOrWhiteSpace(spec.HeaderText) ? 0 : 18);
        double bottomLimit = margin + (string.IsNullOrWhiteSpace(spec.FooterText) ? 0 : 20);
        var accent = ParseHexRgb(spec.AccentHex);

        var state = new RenderState(
            doc,
            pageW,
            pageH,
            margin,
            contentW,
            topStart,
            bottomLimit,
            accent,
            spec.EnablePdfUaTagging ? new PdfUaTagContext(doc) : null);

        state.NewPage();
        double y = topStart;

        foreach (var block in spec.Blocks)
        {
            RenderBlock(state, block, margin, contentW, ref y, state.Tagging?.RootDocument, allowPageBreak: true);
        }

        // Stamp headers & footers with accurate total page count and flush streams
        int totalPages = state.PageBuffers.Count;
        for (int i = 0; i < totalPages; i++)
        {
            var sb = state.PageBuffers[i];
            if (!string.IsNullOrWhiteSpace(spec.HeaderText))
            {
                string hdr = spec.HeaderText
                    .Replace("{{page}}", (i + 1).ToString(CultureInfo.InvariantCulture))
                    .Replace("{{pages}}", totalPages.ToString(CultureInfo.InvariantCulture));
                state.Tagging?.BeginArtifact(sb);
                DrawText(sb, "/F2", 8.5, margin, pageH - margin + 6, hdr, (0.45, 0.50, 0.58));
                sb.AppendLine($"q 0.86 0.88 0.92 RG 0.5 w {F(margin)} {F(pageH - margin + 1)} m {F(pageW - margin)} {F(pageH - margin + 1)} l S Q");
                state.Tagging?.EndMarkedContent(sb);
            }
            if (!string.IsNullOrWhiteSpace(spec.FooterText))
            {
                string ftr = spec.FooterText
                    .Replace("{{page}}", (i + 1).ToString(CultureInfo.InvariantCulture))
                    .Replace("{{pages}}", totalPages.ToString(CultureInfo.InvariantCulture));
                state.Tagging?.BeginArtifact(sb);
                sb.AppendLine($"q 0.86 0.88 0.92 RG 0.5 w {F(margin)} {F(margin - 4)} m {F(pageW - margin)} {F(margin - 4)} l S Q");
                DrawText(sb, "/F1", 8.5, margin, margin - 16, ftr, (0.45, 0.50, 0.58));
                state.Tagging?.EndMarkedContent(sb);
            }
            doc.SetPageContentBytes(i, Encoding.Latin1.GetBytes(sb.ToString()), compress: true);
        }

        state.Tagging?.FinalizeDocument(spec, totalPages);

        return doc;
    }

    private static void RenderBlock(
        RenderState state,
        LayoutBlock block,
        double originX,
        double boxWidth,
        ref double y,
        StructNode? parentStruct,
        bool allowPageBreak)
    {
        var tagging = state.Tagging;
        var accent = state.Accent;

        switch (block.Type.ToLowerInvariant())
        {
            case "heading":
            {
                double fs = block.FontSize > 0 ? block.FontSize : 18;
                var lines = WrapText(block.Text ?? "", boxWidth, fs);
                double lineH = fs * 1.3;
                if (allowPageBreak) state.EnsureSpace(lines.Count * lineH + 6, ref y);
                var color = string.IsNullOrWhiteSpace(block.ColorHex) ? accent : ParseHexRgb(block.ColorHex);

                var sb = state.Current;
                if (tagging is not null && parentStruct is not null)
                    tagging.BeginLeaf(sb, state.CurrentPageIndex, "H1", parentStruct);

                foreach (var line in lines)
                {
                    y -= lineH;
                    DrawText(sb, "/F2", fs, originX, y, line, color);
                }

                if (tagging is not null && parentStruct is not null)
                    tagging.EndMarkedContent(sb);

                y -= block.SpaceAfter;
                break;
            }

            case "subheading":
            {
                double fs = block.FontSize > 0 ? block.FontSize : 12.5;
                var lines = WrapText(block.Text ?? "", boxWidth, fs);
                double lineH = fs * 1.35;
                if (allowPageBreak) state.EnsureSpace(lines.Count * lineH + 4, ref y);
                var color = string.IsNullOrWhiteSpace(block.ColorHex) ? (0.12, 0.16, 0.24) : ParseHexRgb(block.ColorHex);

                var sb = state.Current;
                if (tagging is not null && parentStruct is not null)
                    tagging.BeginLeaf(sb, state.CurrentPageIndex, "H2", parentStruct);

                foreach (var line in lines)
                {
                    y -= lineH;
                    DrawText(sb, "/F2", fs, originX, y, line, color);
                }

                if (tagging is not null && parentStruct is not null)
                    tagging.EndMarkedContent(sb);

                y -= block.SpaceAfter;
                break;
            }

            case "paragraph":
            {
                double fs = block.FontSize > 0 ? block.FontSize : 10.5;
                var lines = WrapText(block.Text ?? "", boxWidth, fs);
                double lineH = fs * 1.45;
                string font = block.Bold ? "/F2" : "/F1";
                var color = string.IsNullOrWhiteSpace(block.ColorHex) ? (0.15, 0.18, 0.22) : ParseHexRgb(block.ColorHex);

                StructNode? pNode = (tagging is not null && parentStruct is not null)
                    ? tagging.CreateContainer("P", parentStruct)
                    : null;

                int openTagPage = -1;
                foreach (var line in lines)
                {
                    if (allowPageBreak && y - lineH < state.BottomLimit)
                    {
                        if (openTagPage >= 0)
                        {
                            tagging!.EndMarkedContent(state.PageBuffers[openTagPage]);
                            openTagPage = -1;
                        }
                        state.NewPage();
                        y = state.TopStart;
                    }

                    if (pNode is not null && openTagPage != state.CurrentPageIndex)
                    {
                        tagging!.BeginSegment(state.Current, state.CurrentPageIndex, "P", pNode);
                        openTagPage = state.CurrentPageIndex;
                    }

                    y -= lineH;
                    DrawText(state.Current, font, fs, originX, y, line, color);
                }

                if (openTagPage >= 0)
                    tagging!.EndMarkedContent(state.PageBuffers[openTagPage]);

                y -= block.SpaceAfter;
                break;
            }

            case "callout":
            {
                double fs = block.FontSize > 0 ? block.FontSize : 10;
                var lines = WrapText(block.Text ?? "", Math.Max(20, boxWidth - 24), fs);
                double lineH = fs * 1.45;
                double boxH = lines.Count * lineH + 16;
                if (allowPageBreak) state.EnsureSpace(boxH, ref y);
                double boxBottom = y - boxH;
                var sb = state.Current;

                // Soft fill + accent left stripe (decorative artifact)
                tagging?.BeginArtifact(sb);
                sb.AppendLine($"q 0.94 0.96 0.99 rg {F(originX)} {F(boxBottom)} {F(boxWidth)} {F(boxH)} re f Q");
                sb.AppendLine($"q {F(accent.R)} {F(accent.G)} {F(accent.B)} rg {F(originX)} {F(boxBottom)} 3.5 {F(boxH)} re f Q");
                tagging?.EndMarkedContent(sb);

                if (tagging is not null && parentStruct is not null)
                    tagging.BeginLeaf(sb, state.CurrentPageIndex, "P", parentStruct);

                double ty = y - 8;
                foreach (var line in lines)
                {
                    ty -= lineH;
                    DrawText(sb, "/F1", fs, originX + 12, ty + 3, line, (0.12, 0.16, 0.24));
                }

                if (tagging is not null && parentStruct is not null)
                    tagging.EndMarkedContent(sb);

                y = boxBottom - block.SpaceAfter;
                break;
            }

            case "divider":
            {
                if (allowPageBreak) state.EnsureSpace(10, ref y);
                y -= 4;
                var sb = state.Current;
                tagging?.BeginArtifact(sb);
                sb.AppendLine($"q 0.82 0.85 0.90 RG 0.75 w {F(originX)} {F(y)} m {F(originX + boxWidth)} {F(y)} l S Q");
                tagging?.EndMarkedContent(sb);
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
                int cols = boxWidth >= 220 ? 2 : 1;
                double colW = boxWidth / cols;
                double rowH = 26;

                StructNode? kvContainer = (tagging is not null && parentStruct is not null)
                    ? tagging.CreateContainer("Part", parentStruct)
                    : null;

                for (int i = 0; i < block.Items.Count; i += cols)
                {
                    if (allowPageBreak) state.EnsureSpace(rowH, ref y);
                    var sb = state.Current;
                    for (int c = 0; c < cols && i + c < block.Items.Count; c++)
                    {
                        var kv = block.Items[i + c];
                        double x = originX + c * colW;
                        if (tagging is not null && kvContainer is not null)
                            tagging.BeginLeaf(sb, state.CurrentPageIndex, "P", kvContainer);

                        DrawText(sb, "/F2", 8.5, x, y - 10, kv.Key.ToUpperInvariant(), (0.42, 0.46, 0.54));
                        DrawText(sb, "/F1", 10.5, x, y - 22, kv.Value, (0.09, 0.12, 0.18));

                        if (tagging is not null && kvContainer is not null)
                            tagging.EndMarkedContent(sb);
                    }
                    y -= rowH;
                }
                y -= block.SpaceAfter;
                break;
            }

            case "table":
            {
                if (block.Columns is null || block.Columns.Count == 0) break;
                var colWidths = ComputeColumnWidths(block.Columns.Count, block.ColumnWeights, boxWidth);
                double headerH = 24;
                double rowH = 21;

                StructNode? tableNode = (tagging is not null && parentStruct is not null)
                    ? tagging.CreateContainer("Table", parentStruct)
                    : null;

                void DrawTableHeader(ref double curY, bool isRepeated)
                {
                    double rectY = curY - headerH;
                    var sb = state.Current;

                    tagging?.BeginArtifact(sb);
                    sb.AppendLine($"q {F(accent.R)} {F(accent.G)} {F(accent.B)} rg {F(originX)} {F(rectY)} {F(boxWidth)} {F(headerH)} re f Q");
                    tagging?.EndMarkedContent(sb);

                    StructNode? trNode = (!isRepeated && tagging is not null && tableNode is not null)
                        ? tagging.CreateContainer("TR", tableNode)
                        : null;

                    double cx = originX;
                    for (int c = 0; c < block.Columns.Count; c++)
                    {
                        if (isRepeated && tagging is not null)
                            tagging.BeginArtifact(sb);
                        else if (tagging is not null && trNode is not null)
                            tagging.BeginLeaf(sb, state.CurrentPageIndex, "TH", trNode);

                        DrawText(sb, "/F2", 9.5, cx + 6, rectY + 8, TruncateToWidth(block.Columns[c], Math.Max(8, colWidths[c] - 12), 9.5), (1, 1, 1));

                        if ((isRepeated && tagging is not null) || (tagging is not null && trNode is not null))
                            tagging!.EndMarkedContent(sb);

                        cx += colWidths[c];
                    }
                    curY = rectY;
                }

                if (allowPageBreak) state.EnsureSpace(headerH + rowH, ref y);
                DrawTableHeader(ref y, isRepeated: false);

                var rows = block.Rows ?? [];
                for (int r = 0; r < rows.Count; r++)
                {
                    if (allowPageBreak && y - rowH < state.BottomLimit)
                    {
                        state.NewPage();
                        y = state.TopStart;
                        if (block.RepeatHeaderOnPageBreak)
                            DrawTableHeader(ref y, isRepeated: true);
                    }

                    double rectY = y - rowH;
                    var sb = state.Current;

                    tagging?.BeginArtifact(sb);
                    if (r % 2 == 1)
                        sb.AppendLine($"q 0.96 0.97 0.98 rg {F(originX)} {F(rectY)} {F(boxWidth)} {F(rowH)} re f Q");
                    sb.AppendLine($"q 0.88 0.90 0.93 RG 0.5 w {F(originX)} {F(rectY)} m {F(originX + boxWidth)} {F(rectY)} l S Q");
                    tagging?.EndMarkedContent(sb);

                    StructNode? trNode = (tagging is not null && tableNode is not null)
                        ? tagging.CreateContainer("TR", tableNode)
                        : null;

                    double cx = originX;
                    var row = rows[r];
                    for (int c = 0; c < block.Columns.Count; c++)
                    {
                        string cell = c < row.Count ? row[c] : "";
                        if (tagging is not null && trNode is not null)
                            tagging.BeginLeaf(sb, state.CurrentPageIndex, "TD", trNode);

                        DrawText(sb, "/F1", 9.2, cx + 6, rectY + 6.5, TruncateToWidth(cell, Math.Max(8, colWidths[c] - 12), 9.2), (0.14, 0.17, 0.22));

                        if (tagging is not null && trNode is not null)
                            tagging.EndMarkedContent(sb);

                        cx += colWidths[c];
                    }
                    y = rectY;
                }
                y -= block.SpaceAfter;
                break;
            }

            case "image":
            {
                if (string.IsNullOrWhiteSpace(block.ImageBase64)) break;
                byte[] imgBytes = Convert.FromBase64String(block.ImageBase64);
                if (imgBytes.Length == 0) break;

                string resName = $"Im{++state.NextImageCounter}";
                EmbeddedImage embedded = EmbedImageByFormat(state.Doc, imgBytes, block.ImageFormat, resName);

                var (drawW, drawH) = ComputeImageDrawSize(embedded.Width, embedded.Height, block.ImageWidth, block.ImageHeight, boxWidth, state.TopStart - state.BottomLimit);
                if (allowPageBreak) state.EnsureSpace(drawH, ref y);

                RegisterPageXObject(state.Doc, state.CurrentPageIndex, embedded.ResourceName, embedded.XObjectRef);
                double imgBottom = y - drawH;
                var sb = state.Current;

                if (tagging is not null && parentStruct is not null)
                    tagging.BeginLeaf(sb, state.CurrentPageIndex, "Figure", parentStruct, block.AltText);

                sb.AppendLine($"q {F(drawW)} 0 0 {F(drawH)} {F(originX)} {F(imgBottom)} cm /{embedded.ResourceName} Do Q");

                if (tagging is not null && parentStruct is not null)
                    tagging.EndMarkedContent(sb);

                y = imgBottom - block.SpaceAfter;
                break;
            }

            case "vector":
            {
                double boxH = block.Height > 0 ? block.Height : 60;
                if (allowPageBreak) state.EnsureSpace(boxH, ref y);

                double boxBottom = y - boxH;
                var sb = state.Current;
                bool hasAlt = !string.IsNullOrWhiteSpace(block.AltText);

                if (tagging is not null && parentStruct is not null)
                {
                    if (hasAlt)
                        tagging.BeginLeaf(sb, state.CurrentPageIndex, "Figure", parentStruct, block.AltText);
                    else
                        tagging.BeginArtifact(sb);
                }

                if (block.VectorItems is not null)
                {
                    foreach (var item in block.VectorItems)
                        DrawVectorPrimitive(sb, item, originX, boxBottom);
                }

                if (tagging is not null && parentStruct is not null)
                    tagging.EndMarkedContent(sb);

                y = boxBottom - block.SpaceAfter;
                break;
            }

            case "columns":
            {
                if (block.ColumnCells is null || block.ColumnCells.Count == 0) break;
                int colCount = Math.Clamp(block.ColumnsCount > 0 ? block.ColumnsCount : block.ColumnCells.Count, 1, 3);
                double gap = block.ColumnGap >= 0 ? block.ColumnGap : 16;
                double colW = (boxWidth - gap * (colCount - 1)) / colCount;
                if (colW <= 10) colW = boxWidth;

                int activeCols = Math.Min(colCount, block.ColumnCells.Count);
                double maxEstH = 0;
                for (int c = 0; c < activeCols; c++)
                    maxEstH = Math.Max(maxEstH, EstimateBlocksHeight(block.ColumnCells[c].Blocks, colW));

                if (allowPageBreak && maxEstH > 0 && maxEstH <= (state.TopStart - state.BottomLimit))
                    state.EnsureSpace(maxEstH, ref y);

                StructNode? columnsNode = (tagging is not null && parentStruct is not null)
                    ? tagging.CreateContainer("Part", parentStruct)
                    : null;

                int startPage = state.CurrentPageIndex;
                double startY = y;
                double lowestY = startY;

                for (int c = 0; c < activeCols; c++)
                {
                    state.CurrentPageIndex = startPage;
                    double colX = originX + c * (colW + gap);
                    double colY = startY;

                    StructNode? slotNode = (tagging is not null && columnsNode is not null)
                        ? tagging.CreateContainer("Part", columnsNode)
                        : null;

                    foreach (var childBlock in block.ColumnCells[c].Blocks)
                    {
                        RenderBlock(state, childBlock, colX, colW, ref colY, slotNode, allowPageBreak: false);
                    }

                    if (colY < lowestY)
                        lowestY = colY;
                }

                state.CurrentPageIndex = startPage;
                y = lowestY - block.SpaceAfter;
                break;
            }
        }
    }

    private static EmbeddedImage EmbedImageByFormat(PdfDocument doc, byte[] imageBytes, string? format, string resourceName)
    {
        string fmt = (format ?? "").Trim().ToLowerInvariant();
        if (fmt is "jpeg" or "jpg")
            return ImageEncoder.EmbedJpeg(doc, imageBytes, resourceName);
        if (fmt == "png")
            return ImageEncoder.EmbedPng(doc, imageBytes, resourceName);

        // Auto-detect by signature when format is omitted
        if (imageBytes.Length >= 8 &&
            imageBytes[0] == 0x89 && imageBytes[1] == 0x50 && imageBytes[2] == 0x4E && imageBytes[3] == 0x47)
            return ImageEncoder.EmbedPng(doc, imageBytes, resourceName);

        if (imageBytes.Length >= 2 && imageBytes[0] == 0xFF && imageBytes[1] == 0xD8)
            return ImageEncoder.EmbedJpeg(doc, imageBytes, resourceName);

        throw new NotSupportedException($"Unsupported image format '{format}'. Supported formats: 'png', 'jpeg'.");
    }

    private static (double Width, double Height) ComputeImageDrawSize(
        int pixelW,
        int pixelH,
        double reqW,
        double reqH,
        double maxWidth,
        double maxHeight)
    {
        double aspect = pixelH > 0 ? (double)pixelW / pixelH : 1.0;
        double w, h;

        if (reqW > 0 && reqH > 0)
        {
            w = reqW;
            h = reqH;
        }
        else if (reqW > 0)
        {
            w = reqW;
            h = w / aspect;
        }
        else if (reqH > 0)
        {
            h = reqH;
            w = h * aspect;
        }
        else
        {
            w = pixelW;
            h = pixelH;
        }

        if (w > maxWidth && maxWidth > 0)
        {
            double scale = maxWidth / w;
            w = maxWidth;
            h *= scale;
        }
        if (h > maxHeight && maxHeight > 0)
        {
            double scale = maxHeight / h;
            h = maxHeight;
            w *= scale;
        }

        return (Math.Max(1, w), Math.Max(1, h));
    }

    private static void RegisterPageXObject(PdfDocument doc, int pageIndex, string resourceName, PdfIndirectRef xObjectRef)
    {
        var pageRefs = doc.GetPageRefs();
        var pageRef = pageRefs[pageIndex];
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;

        var resources = doc.Resolve(pageDict["Resources"]) as PdfDictionary;
        if (resources is null)
        {
            resources = new PdfDictionary();
            pageDict["Resources"] = resources;
        }

        var xobjects = doc.Resolve(resources["XObject"]) as PdfDictionary;
        if (xobjects is null)
        {
            xobjects = new PdfDictionary();
            resources["XObject"] = xobjects;
        }

        xobjects[resourceName] = xObjectRef;
        doc.MarkDirty(pageRef);
        if (pageDict["Resources"] is PdfIndirectRef resRef) doc.MarkDirty(resRef);
        if (resources["XObject"] is PdfIndirectRef xobjRef) doc.MarkDirty(xobjRef);
    }

    private static void DrawVectorPrimitive(StringBuilder sb, VectorPrimitive item, double originX, double originY)
    {
        string kind = (item.Kind ?? "rect").Trim().ToLowerInvariant();
        bool hasFill = !string.IsNullOrWhiteSpace(item.FillHex);
        bool hasStroke = !string.IsNullOrWhiteSpace(item.StrokeHex);
        double lw = item.LineWidth > 0 ? item.LineWidth : 1.0;

        switch (kind)
        {
            case "rect":
            {
                if (!hasFill && !hasStroke) hasStroke = true;
                var fill = hasFill ? ParseHexRgb(item.FillHex) : default;
                var stroke = hasStroke ? ParseHexRgb(item.StrokeHex ?? "#262E38") : default;
                double rx = originX + item.X;
                double ry = originY + item.Y;
                string op = (hasFill && hasStroke) ? "B" : (hasFill ? "f" : "S");

                sb.Append("q ");
                if (hasFill) sb.Append($"{F(fill.R)} {F(fill.G)} {F(fill.B)} rg ");
                if (hasStroke) sb.Append($"{F(stroke.R)} {F(stroke.G)} {F(stroke.B)} RG {F(lw)} w ");
                sb.AppendLine($"{F(rx)} {F(ry)} {F(item.Width)} {F(item.Height)} re {op} Q");
                break;
            }

            case "line":
            {
                var stroke = ParseHexRgb(!string.IsNullOrWhiteSpace(item.StrokeHex) ? item.StrokeHex : (item.FillHex ?? "#262E38"));
                double x1 = originX + item.X;
                double y1 = originY + item.Y;
                double x2 = originX + item.X2;
                double y2 = originY + item.Y2;
                sb.AppendLine($"q {F(stroke.R)} {F(stroke.G)} {F(stroke.B)} RG {F(lw)} w {F(x1)} {F(y1)} m {F(x2)} {F(y2)} l S Q");
                break;
            }

            case "circle":
            {
                if (item.Radius <= 0) break;
                if (!hasFill && !hasStroke) hasStroke = true;
                var fill = hasFill ? ParseHexRgb(item.FillHex) : default;
                var stroke = hasStroke ? ParseHexRgb(item.StrokeHex ?? "#262E38") : default;
                double cx = originX + item.X;
                double cy = originY + item.Y;
                double r = item.Radius;
                double k = r * CircleBezierK;
                string op = (hasFill && hasStroke) ? "B" : (hasFill ? "f" : "S");

                sb.Append("q ");
                if (hasFill) sb.Append($"{F(fill.R)} {F(fill.G)} {F(fill.B)} rg ");
                if (hasStroke) sb.Append($"{F(stroke.R)} {F(stroke.G)} {F(stroke.B)} RG {F(lw)} w ");
                sb.Append($"{F(cx + r)} {F(cy)} m ");
                sb.Append($"{F(cx + r)} {F(cy + k)} {F(cx + k)} {F(cy + r)} {F(cx)} {F(cy + r)} c ");
                sb.Append($"{F(cx - k)} {F(cy + r)} {F(cx - r)} {F(cy + k)} {F(cx - r)} {F(cy)} c ");
                sb.Append($"{F(cx - r)} {F(cy - k)} {F(cx - k)} {F(cy - r)} {F(cx)} {F(cy - r)} c ");
                sb.Append($"{F(cx + k)} {F(cy - r)} {F(cx + r)} {F(cy - k)} {F(cx + r)} {F(cy)} c ");
                sb.AppendLine($"h {op} Q");
                break;
            }
        }
    }

    private static double EstimateBlocksHeight(List<LayoutBlock> blocks, double width)
    {
        double total = 0;
        foreach (var b in blocks)
        {
            switch (b.Type.ToLowerInvariant())
            {
                case "heading":
                {
                    double fs = b.FontSize > 0 ? b.FontSize : 18;
                    total += WrapText(b.Text ?? "", width, fs).Count * (fs * 1.3) + b.SpaceAfter;
                    break;
                }
                case "subheading":
                {
                    double fs = b.FontSize > 0 ? b.FontSize : 12.5;
                    total += WrapText(b.Text ?? "", width, fs).Count * (fs * 1.35) + b.SpaceAfter;
                    break;
                }
                case "paragraph":
                {
                    double fs = b.FontSize > 0 ? b.FontSize : 10.5;
                    total += WrapText(b.Text ?? "", width, fs).Count * (fs * 1.45) + b.SpaceAfter;
                    break;
                }
                case "callout":
                {
                    double fs = b.FontSize > 0 ? b.FontSize : 10;
                    total += WrapText(b.Text ?? "", Math.Max(20, width - 24), fs).Count * (fs * 1.45) + 16 + b.SpaceAfter;
                    break;
                }
                case "divider":
                    total += 4 + b.SpaceAfter;
                    break;
                case "spacer":
                    total += Math.Max(4, b.SpaceAfter);
                    break;
                case "keyvalues":
                {
                    int count = b.Items?.Count ?? 0;
                    int cols = width >= 220 ? 2 : 1;
                    int rows = (count + cols - 1) / cols;
                    total += rows * 26 + b.SpaceAfter;
                    break;
                }
                case "table":
                {
                    int rows = b.Rows?.Count ?? 0;
                    total += 24 + rows * 21 + b.SpaceAfter;
                    break;
                }
                case "image":
                    total += (b.ImageHeight > 0 ? b.ImageHeight : 80) + b.SpaceAfter;
                    break;
                case "vector":
                    total += (b.Height > 0 ? b.Height : 60) + b.SpaceAfter;
                    break;
            }
        }
        return total;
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

    private static string EscapeXml(string s) =>
        s.Replace("&", "&amp;")
         .Replace("<", "&lt;")
         .Replace(">", "&gt;")
         .Replace("\"", "&quot;")
         .Replace("'", "&apos;");

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private sealed class RenderState
    {
        public PdfDocument Doc { get; }
        public double PageW { get; }
        public double PageH { get; }
        public double Margin { get; }
        public double ContentW { get; }
        public double TopStart { get; }
        public double BottomLimit { get; }
        public (double R, double G, double B) Accent { get; }
        public PdfUaTagContext? Tagging { get; }
        public List<StringBuilder> PageBuffers { get; } = [];
        public int CurrentPageIndex { get; set; } = -1;
        public int NextImageCounter { get; set; }

        public StringBuilder Current => PageBuffers[CurrentPageIndex];

        public RenderState(
            PdfDocument doc,
            double pageW,
            double pageH,
            double margin,
            double contentW,
            double topStart,
            double bottomLimit,
            (double R, double G, double B) accent,
            PdfUaTagContext? tagging)
        {
            Doc = doc;
            PageW = pageW;
            PageH = pageH;
            Margin = margin;
            ContentW = contentW;
            TopStart = topStart;
            BottomLimit = bottomLimit;
            Accent = accent;
            Tagging = tagging;
        }

        public void NewPage()
        {
            Doc.AddBlankPage(PageW, PageH);
            PageBuffers.Add(new StringBuilder(2048));
            CurrentPageIndex = PageBuffers.Count - 1;
        }

        public void EnsureSpace(double neededHeight, ref double y)
        {
            if (y - neededHeight < BottomLimit)
            {
                NewPage();
                y = TopStart;
            }
        }
    }

    private sealed class StructNode
    {
        public PdfIndirectRef Ref { get; }
        public PdfDictionary Dict { get; }
        public PdfArray Kids { get; }

        public StructNode(PdfIndirectRef elemRef, PdfDictionary dict, PdfArray kids)
        {
            Ref = elemRef;
            Dict = dict;
            Kids = kids;
        }
    }

    private sealed class PdfUaTagContext
    {
        private readonly PdfDocument _doc;
        private readonly PdfDictionary _structTreeRoot;
        private readonly PdfIndirectRef _structTreeRootRef;
        private readonly Dictionary<int, List<PdfIndirectRef>> _pageParentElems = [];

        public StructNode RootDocument { get; }

        public PdfUaTagContext(PdfDocument doc)
        {
            _doc = doc;
            _structTreeRoot = new PdfDictionary();
            _structTreeRoot.SetName("Type", "StructTreeRoot");
            _structTreeRootRef = _doc.AddObject(_structTreeRoot);

            var docKids = new PdfArray();
            var docElem = new PdfDictionary();
            docElem.SetName("Type", "StructElem");
            docElem.SetName("S", "Document");
            docElem["P"] = _structTreeRootRef;
            docElem["K"] = docKids;
            var docElemRef = _doc.AddObject(docElem);

            _structTreeRoot["K"] = docElemRef;
            RootDocument = new StructNode(docElemRef, docElem, docKids);
        }

        public StructNode CreateContainer(string role, StructNode parent, string? altText = null)
        {
            var kids = new PdfArray();
            var dict = new PdfDictionary();
            dict.SetName("Type", "StructElem");
            dict.SetName("S", role);
            dict["P"] = parent.Ref;
            dict["K"] = kids;
            if (!string.IsNullOrWhiteSpace(altText))
                dict.SetString("Alt", altText);

            var elemRef = _doc.AddObject(dict);
            parent.Kids.Add(elemRef);
            return new StructNode(elemRef, dict, kids);
        }

        public void BeginLeaf(StringBuilder sb, int pageIndex, string role, StructNode parent, string? altText = null)
        {
            var pageRef = _doc.GetPageRefs()[pageIndex];
            var list = GetOrCreatePageParentList(pageIndex);
            int mcid = list.Count;

            var dict = new PdfDictionary();
            dict.SetName("Type", "StructElem");
            dict.SetName("S", role);
            dict["P"] = parent.Ref;
            dict["Pg"] = pageRef;
            dict["K"] = new PdfInt(mcid);
            if (!string.IsNullOrWhiteSpace(altText))
                dict.SetString("Alt", altText);

            var elemRef = _doc.AddObject(dict);
            parent.Kids.Add(elemRef);
            list.Add(elemRef);

            sb.AppendLine($"/{role} << /MCID {mcid} >> BDC");
        }

        public void BeginSegment(StringBuilder sb, int pageIndex, string role, StructNode elem)
        {
            var pageRef = _doc.GetPageRefs()[pageIndex];
            var list = GetOrCreatePageParentList(pageIndex);
            int mcid = list.Count;
            list.Add(elem.Ref);

            if (!elem.Dict.ContainsKey("Pg"))
            {
                elem.Dict["Pg"] = pageRef;
                elem.Kids.Add(new PdfInt(mcid));
            }
            else if (elem.Dict["Pg"] is PdfIndirectRef existingPg && existingPg.Equals(pageRef))
            {
                elem.Kids.Add(new PdfInt(mcid));
            }
            else
            {
                var mcr = new PdfDictionary();
                mcr.SetName("Type", "MCR");
                mcr["Pg"] = pageRef;
                mcr.SetInt("MCID", mcid);
                elem.Kids.Add(mcr);
            }

            sb.AppendLine($"/{role} << /MCID {mcid} >> BDC");
        }

        public void BeginArtifact(StringBuilder sb) => sb.AppendLine("/Artifact BMC");

        public void EndMarkedContent(StringBuilder sb) => sb.AppendLine("EMC");

        public void FinalizeDocument(DocumentSpec spec, int totalPages)
        {
            var catalog = _doc.Catalog;
            if (catalog is null) return;

            string lang = string.IsNullOrWhiteSpace(spec.Language) ? "en-US" : spec.Language.Trim();
            string title = string.IsNullOrWhiteSpace(spec.Title) ? "Untitled Document" : spec.Title;
            string author = spec.Author ?? "";

            // 1. Catalog /Lang, /MarkInfo, /ViewerPreferences
            catalog.SetString("Lang", lang);

            var markInfo = new PdfDictionary();
            markInfo["Marked"] = PdfBool.True;
            catalog["MarkInfo"] = markInfo;

            var viewerPrefs = new PdfDictionary();
            viewerPrefs["DisplayDocTitle"] = PdfBool.True;
            catalog["ViewerPreferences"] = viewerPrefs;

            // 2. XMP /Metadata packet with pdfuaid:part=1 and dc:title
            string xmp = BuildPdfUaXmpPacket(title, author);
            var metaDict = new PdfDictionary();
            metaDict.SetName("Type", "Metadata");
            metaDict.SetName("Subtype", "XML");
            byte[] xmpBytes = Encoding.UTF8.GetBytes(xmp);
            var metaStream = new PdfStream(metaDict, xmpBytes);
            metaStream.SetUncompressedBytes(xmpBytes, compress: false);
            catalog["Metadata"] = _doc.AddObject(metaStream);

            // 3. Build /ParentTree number tree and tag every page with /Tabs /S and /StructParents
            var pageRefs = _doc.GetPageRefs();
            var nums = new PdfArray();
            for (int i = 0; i < totalPages && i < pageRefs.Count; i++)
            {
                var pageRef = pageRefs[i];
                if (_doc.Resolve(pageRef) is PdfDictionary pageDict)
                {
                    pageDict.SetName("Tabs", "S");
                    pageDict.SetInt("StructParents", i);
                    _doc.MarkDirty(pageRef);
                }

                var pageParents = new PdfArray();
                if (_pageParentElems.TryGetValue(i, out var refs))
                {
                    foreach (var elemRef in refs)
                        pageParents.Add(elemRef);
                }

                nums.Add(new PdfInt(i));
                nums.Add(_doc.AddObject(pageParents));
            }

            var parentTree = new PdfDictionary();
            parentTree["Nums"] = nums;
            var parentTreeRef = _doc.AddObject(parentTree);

            _structTreeRoot["ParentTree"] = parentTreeRef;
            _structTreeRoot.SetInt("ParentTreeNextKey", totalPages);
            catalog["StructTreeRoot"] = _structTreeRootRef;
            _doc.MarkDirty(_doc.CatalogRef);
        }

        private List<PdfIndirectRef> GetOrCreatePageParentList(int pageIndex)
        {
            if (!_pageParentElems.TryGetValue(pageIndex, out var list))
            {
                list = [];
                _pageParentElems[pageIndex] = list;
            }
            return list;
        }

        private static string BuildPdfUaXmpPacket(string title, string author)
        {
            var sb = new StringBuilder(768);
            sb.Append("<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n");
            sb.Append("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">\n");
            sb.Append("  <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n");
            sb.Append("    <rdf:Description rdf:about=\"\"\n");
            sb.Append("      xmlns:pdfuaid=\"http://www.aiim.org/pdfua/ns/id/\"\n");
            sb.Append("      xmlns:dc=\"http://purl.org/dc/elements/1.1/\"\n");
            sb.Append("      xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\"\n");
            sb.Append("      xmlns:pdf=\"http://ns.adobe.com/pdf/1.3/\">\n");
            sb.Append("      <pdfuaid:part>1</pdfuaid:part>\n");
            sb.Append($"      <dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">{EscapeXml(title)}</rdf:li></rdf:Alt></dc:title>\n");
            if (!string.IsNullOrWhiteSpace(author))
                sb.Append($"      <dc:creator><rdf:Seq><rdf:li>{EscapeXml(author)}</rdf:li></rdf:Seq></dc:creator>\n");
            sb.Append("      <xmp:CreatorTool>PdfX.Layout 0.9</xmp:CreatorTool>\n");
            sb.Append("      <pdf:Producer>PdfX NetWasm Engine</pdf:Producer>\n");
            sb.Append("    </rdf:Description>\n");
            sb.Append("  </rdf:RDF>\n");
            sb.Append("</x:xmpmeta>\n");
            sb.Append("<?xpacket end=\"w\"?>");
            return sb.ToString();
        }
    }
}
