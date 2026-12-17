namespace PdfX.Core.Text;

/// <summary>
/// Built-in AFM glyph width tables (in 1/1000 em units, indexed by ASCII/WinAnsi code 0..255)
/// for the PDF Standard-14 fonts (Helvetica, Times, Courier families).
/// Used when a non-embedded Standard-14 font omits a <c>/Widths</c> array.
/// </summary>
public static class Standard14Widths
{
    private static readonly int[] HelveticaWidths = BuildHelveticaWidths();
    private static readonly int[] HelveticaBoldWidths = BuildHelveticaBoldWidths();
    private static readonly int[] TimesRomanWidths = BuildTimesRomanWidths();
    private static readonly int[] TimesBoldWidths = BuildTimesBoldWidths();
    private static readonly int[] TimesItalicWidths = BuildTimesItalicWidths();
    private static readonly int[] TimesBoldItalicWidths = BuildTimesBoldItalicWidths();
    private static readonly int[] CourierWidths = BuildCourierWidths();

    public static bool IsStandard14(string? baseFont)
    {
        if (string.IsNullOrEmpty(baseFont)) return false;
        return baseFont is
            "Courier" or "Courier-Bold" or "Courier-Oblique" or "Courier-BoldOblique" or
            "Helvetica" or "Helvetica-Bold" or "Helvetica-Oblique" or "Helvetica-BoldOblique" or
            "Times-Roman" or "Times-Bold" or "Times-Italic" or "Times-BoldItalic" or
            "Symbol" or "ZapfDingbats";
    }

    public static int[]? GetWidthsForBaseFont(string? baseFont)
    {
        if (string.IsNullOrEmpty(baseFont)) return null;

        // Strip subset prefix like "ABCDEF+" if present
        string name = baseFont;
        if (name.Length > 7 && name[6] == '+')
            name = name[7..];

        return name switch
        {
            "Helvetica" or "Helvetica-Oblique" or "Arial" or "ArialMT" or "Arial-ItalicMT" => HelveticaWidths,
            "Helvetica-Bold" or "Helvetica-BoldOblique" or "Arial-BoldMT" or "Arial,Bold" or "Arial-BoldItalicMT" => HelveticaBoldWidths,
            "Times-Roman" or "TimesNewRoman" or "TimesNewRomanPSMT" => TimesRomanWidths,
            "Times-Bold" or "TimesNewRomanPS-BoldMT" or "TimesNewRoman,Bold" => TimesBoldWidths,
            "Times-Italic" or "TimesNewRomanPS-ItalicMT" or "TimesNewRoman,Italic" => TimesItalicWidths,
            "Times-BoldItalic" or "TimesNewRomanPS-BoldItalicMT" or "TimesNewRoman,BoldItalic" => TimesBoldItalicWidths,
            "Courier" or "Courier-Bold" or "Courier-Oblique" or "Courier-BoldOblique" or "CourierNew" or "CourierNewPSMT" => CourierWidths,
            _ => null
        };
    }

    private static int[] BuildCourierWidths()
    {
        var w = new int[256];
        Array.Fill(w, 600);
        return w;
    }

    private static int[] BuildHelveticaWidths()
    {
        var w = new int[256];
        Array.Fill(w, 556);
        // Official Adobe Helvetica AFM widths for ASCII 0x20..0x7E
        ReadOnlySpan<int> ascii =
        [
            278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278, // 20-2F
            556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556, // 30-3F
            1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778, // 40-4F
            667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556, // 50-5F
            333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556, // 60-6F
            556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584       // 70-7E
        ];
        ascii.CopyTo(w.AsSpan(0x20));
        w[0xA0] = 278; // nbspace
        w[0x80] = 556; // Euro
        w[0x95] = 350; // bullet
        w[0x96] = 556; // endash
        w[0x97] = 1000; // emdash
        return w;
    }

    private static int[] BuildHelveticaBoldWidths()
    {
        var w = new int[256];
        Array.Fill(w, 611);
        // Official Adobe Helvetica-Bold AFM widths for ASCII 0x20..0x7E
        ReadOnlySpan<int> ascii =
        [
            278, 333, 474, 556, 556, 889, 722, 238, 333, 333, 389, 584, 278, 333, 278, 278, // 20-2F
            556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 333, 333, 584, 584, 584, 611, // 30-3F
            975, 722, 722, 722, 722, 667, 611, 778, 722, 278, 556, 722, 611, 833, 722, 778, // 40-4F
            667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 333, 278, 333, 584, 556, // 50-5F
            333, 556, 611, 556, 611, 556, 333, 611, 611, 278, 278, 556, 278, 889, 611, 611, // 60-6F
            611, 611, 389, 556, 333, 611, 556, 778, 556, 556, 500, 389, 280, 389, 584       // 70-7E
        ];
        ascii.CopyTo(w.AsSpan(0x20));
        w[0xA0] = 278;
        w[0x80] = 556;
        w[0x95] = 350;
        w[0x96] = 556;
        w[0x97] = 1000;
        return w;
    }

    private static int[] BuildTimesRomanWidths()
    {
        var w = new int[256];
        Array.Fill(w, 500);
        // Official Adobe Times-Roman AFM widths for ASCII 0x20..0x7E
        ReadOnlySpan<int> ascii =
        [
            250, 333, 408, 500, 500, 833, 778, 180, 333, 333, 500, 564, 250, 333, 250, 278, // 20-2F
            500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 278, 278, 564, 564, 564, 444, // 30-3F
            921, 722, 667, 667, 722, 611, 556, 722, 722, 333, 389, 722, 611, 889, 722, 722, // 40-4F
            556, 722, 667, 556, 611, 722, 722, 944, 722, 722, 611, 333, 278, 333, 469, 500, // 50-5F
            333, 444, 500, 444, 500, 444, 333, 500, 500, 278, 278, 500, 278, 778, 500, 500, // 60-6F
            500, 500, 333, 389, 278, 500, 500, 722, 500, 500, 444, 480, 200, 480, 541       // 70-7E
        ];
        ascii.CopyTo(w.AsSpan(0x20));
        w[0xA0] = 250;
        w[0x80] = 500;
        w[0x95] = 350;
        w[0x96] = 500;
        w[0x97] = 1000;
        return w;
    }

    private static int[] BuildTimesBoldWidths()
    {
        var w = new int[256];
        Array.Fill(w, 500);
        // Official Adobe Times-Bold AFM widths for ASCII 0x20..0x7E
        ReadOnlySpan<int> ascii =
        [
            250, 333, 555, 500, 500, 1000, 833, 278, 333, 333, 500, 570, 250, 333, 250, 278, // 20-2F
            500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 333, 333, 570, 570, 570, 500, // 30-3F
            930, 722, 667, 722, 722, 667, 611, 778, 778, 389, 500, 778, 667, 944, 722, 778, // 40-4F
            611, 778, 722, 556, 667, 722, 722, 1000, 722, 722, 667, 333, 278, 333, 581, 500, // 50-5F
            333, 500, 556, 444, 556, 444, 333, 500, 556, 278, 333, 556, 278, 833, 556, 500, // 60-6F
            556, 556, 444, 389, 333, 556, 500, 722, 500, 500, 444, 394, 220, 394, 520       // 70-7E
        ];
        ascii.CopyTo(w.AsSpan(0x20));
        w[0xA0] = 250;
        w[0x80] = 500;
        w[0x95] = 350;
        w[0x96] = 500;
        w[0x97] = 1000;
        return w;
    }

    private static int[] BuildTimesItalicWidths()
    {
        var w = new int[256];
        Array.Fill(w, 500);
        // Official Adobe Times-Italic AFM widths for ASCII 0x20..0x7E
        ReadOnlySpan<int> ascii =
        [
            250, 333, 420, 500, 500, 833, 778, 214, 333, 333, 500, 675, 250, 333, 250, 278, // 20-2F
            500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 333, 333, 675, 675, 675, 500, // 30-3F
            920, 611, 611, 667, 722, 611, 611, 722, 722, 333, 444, 667, 556, 833, 667, 722, // 40-4F
            611, 722, 611, 500, 556, 722, 611, 833, 611, 556, 556, 389, 278, 389, 422, 500, // 50-5F
            333, 500, 500, 444, 500, 444, 278, 500, 500, 278, 278, 444, 278, 722, 500, 500, // 60-6F
            500, 500, 389, 389, 278, 500, 444, 667, 444, 444, 389, 400, 275, 400, 541       // 70-7E
        ];
        ascii.CopyTo(w.AsSpan(0x20));
        w[0xA0] = 250;
        return w;
    }

    private static int[] BuildTimesBoldItalicWidths()
    {
        var w = new int[256];
        Array.Fill(w, 500);
        // Official Adobe Times-BoldItalic AFM widths for ASCII 0x20..0x7E
        ReadOnlySpan<int> ascii =
        [
            250, 389, 555, 500, 500, 833, 778, 278, 333, 333, 500, 570, 250, 333, 250, 278, // 20-2F
            500, 500, 500, 500, 500, 500, 500, 500, 500, 500, 333, 333, 570, 570, 570, 500, // 30-3F
            832, 667, 667, 667, 722, 667, 667, 722, 778, 389, 500, 667, 611, 889, 722, 722, // 40-4F
            611, 722, 667, 556, 611, 722, 667, 889, 667, 611, 611, 333, 278, 333, 570, 500, // 50-5F
            333, 500, 500, 444, 500, 444, 333, 500, 556, 278, 278, 500, 278, 778, 556, 500, // 60-6F
            500, 500, 389, 389, 278, 556, 444, 667, 500, 444, 389, 348, 220, 348, 570       // 70-7E
        ];
        ascii.CopyTo(w.AsSpan(0x20));
        w[0xA0] = 250;
        return w;
    }
}
