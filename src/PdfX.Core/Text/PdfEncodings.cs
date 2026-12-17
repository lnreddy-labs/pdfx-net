using System.Globalization;
using System.Text;

namespace PdfX.Core.Text;

/// <summary>
/// Built-in PDF simple-font encodings (WinAnsiEncoding, MacRomanEncoding, StandardEncoding)
/// and Adobe Glyph List (AGL) / <c>uniXXXX</c> / <c>uXXXXX</c> glyph-name-to-Unicode mapping.
/// Reflection-free and AOT-compatible.
/// </summary>
public static class PdfEncodings
{
    private static readonly char[] WinAnsiTable = BuildWinAnsiTable();
    private static readonly char[] MacRomanTable = BuildMacRomanTable();
    private static readonly char[] StandardTable = BuildStandardTable();
    private static readonly Dictionary<string, string> AglMap = BuildAglMap();

    public static char[] GetBaseEncodingTable(string? encodingName) => encodingName switch
    {
        "MacRomanEncoding" => (char[])MacRomanTable.Clone(),
        "StandardEncoding" => (char[])StandardTable.Clone(),
        "WinAnsiEncoding" => (char[])WinAnsiTable.Clone(),
        _ => (char[])WinAnsiTable.Clone()
    };

    public static string DecodeByte(byte code, string[]? differencesTable, char[] baseTable)
    {
        if (differencesTable is not null && differencesTable[code] is string diff && diff.Length > 0)
            return diff;

        char ch = baseTable[code];
        return ch == '\0' ? ((char)code).ToString() : ch.ToString();
    }

    /// <summary>
    /// Resolves an Adobe Glyph List (AGL) glyph name, <c>uniXXXX</c> (including multi-unit ligatures),
    /// or <c>uXXXXX</c> glyph name to its Unicode string.
    /// </summary>
    public static string? GlyphNameToUnicode(string? glyphName)
    {
        if (string.IsNullOrEmpty(glyphName) || glyphName == ".notdef")
            return null;

        // 1. Direct lookup in AGL table
        if (AglMap.TryGetValue(glyphName, out string? direct))
            return direct;

        // 2. Strip variant suffix after '.' (e.g., "A.sc", "fi.liga")
        int dotIdx = glyphName.IndexOf('.');
        string core = dotIdx > 0 ? glyphName[..dotIdx] : glyphName;
        if (dotIdx > 0 && AglMap.TryGetValue(core, out string? stripped))
            return stripped;

        // 3. Split ligature components separated by '_' (e.g., "f_i", "T_h")
        if (core.Contains('_'))
        {
            var parts = core.Split('_', StringSplitOptions.RemoveEmptyEntries);
            var sb = new StringBuilder(parts.Length);
            bool any = false;
            foreach (var part in parts)
            {
                string? resolved = ResolveSingleGlyphComponent(part);
                if (resolved is not null)
                {
                    sb.Append(resolved);
                    any = true;
                }
            }
            if (any) return sb.ToString();
        }

        return ResolveSingleGlyphComponent(core);
    }

    private static string? ResolveSingleGlyphComponent(string name)
    {
        if (AglMap.TryGetValue(name, out string? mapped))
            return mapped;

        // Single ASCII letter or digit
        if (name.Length == 1 && name[0] >= 0x20 && name[0] <= 0x7E)
            return name;

        // uniXXXX or uniXXXXYYYY... (multiple 4-hex-digit uppercase/lowercase BMP code units)
        if (name.StartsWith("uni", StringComparison.Ordinal) && name.Length >= 7 && (name.Length - 3) % 4 == 0)
        {
            var sb = new StringBuilder((name.Length - 3) / 4);
            bool valid = true;
            for (int i = 3; i < name.Length; i += 4)
            {
                if (!ushort.TryParse(name.AsSpan(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort cu))
                {
                    valid = false;
                    break;
                }
                sb.Append((char)cu);
            }
            if (valid && sb.Length > 0)
                return sb.ToString();
        }

        // uXXXX, uXXXXX, uXXXXXX (4 to 6 hex digits scalar Unicode code point)
        if (name.Length is >= 5 and <= 7 && name[0] == 'u')
        {
            if (int.TryParse(name.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int cp)
                && cp >= 0 && cp <= 0x10FFFF && !(cp >= 0xD800 && cp <= 0xDFFF))
            {
                return char.ConvertFromUtf32(cp);
            }
        }

        return null;
    }

    private static char[] BuildWinAnsiTable()
    {
        var t = new char[256];
        for (int i = 0; i < 256; i++)
            t[i] = (char)i;

        // PDF Annex D.2 WinAnsiEncoding (Windows-1252) 0x80..0x9F overrides
        t[0x80] = '\u20AC'; // Euro
        t[0x81] = '\u0081';
        t[0x82] = '\u201A'; // quotesinglbase
        t[0x83] = '\u0192'; // florin
        t[0x84] = '\u201E'; // quotedblbase
        t[0x85] = '\u2026'; // ellipsis
        t[0x86] = '\u2020'; // dagger
        t[0x87] = '\u2021'; // daggerdbl
        t[0x88] = '\u02C6'; // circumflex
        t[0x89] = '\u2030'; // perthousand
        t[0x8A] = '\u0160'; // Scaron
        t[0x8B] = '\u2039'; // guilsinglleft
        t[0x8C] = '\u0152'; // OE
        t[0x8D] = '\u008D';
        t[0x8E] = '\u017D'; // Zcaron
        t[0x8F] = '\u008F';
        t[0x90] = '\u0090';
        t[0x91] = '\u2018'; // quoteleft
        t[0x92] = '\u2019'; // quoteright
        t[0x93] = '\u201C'; // quotedblleft
        t[0x94] = '\u201D'; // quotedblright
        t[0x95] = '\u2022'; // bullet
        t[0x96] = '\u2013'; // endash
        t[0x97] = '\u2014'; // emdash
        t[0x98] = '\u02DC'; // tilde
        t[0x99] = '\u2122'; // trademark
        t[0x9A] = '\u0161'; // scaron
        t[0x9B] = '\u203A'; // guilsinglright
        t[0x9C] = '\u0153'; // oe
        t[0x9D] = '\u009D';
        t[0x9E] = '\u017E'; // zcaron
        t[0x9F] = '\u0178'; // Ydieresis
        return t;
    }

    private static char[] BuildMacRomanTable()
    {
        var t = new char[256];
        for (int i = 0; i < 128; i++)
            t[i] = (char)i;

        // PDF Annex D.2 MacRomanEncoding 0x80..0xFF
        ReadOnlySpan<char> hi =
        [
            '\u00C4', '\u00C5', '\u00C7', '\u00C9', '\u00D1', '\u00D6', '\u00DC', '\u00E1', // 80-87
            '\u00E0', '\u00E2', '\u00E4', '\u00E3', '\u00E5', '\u00E7', '\u00E9', '\u00E8', // 88-8F
            '\u00EA', '\u00EB', '\u00ED', '\u00EC', '\u00EE', '\u00EF', '\u00F1', '\u00F3', // 90-97
            '\u00F2', '\u00F4', '\u00F6', '\u00F5', '\u00FA', '\u00F9', '\u00FB', '\u00FC', // 98-9F
            '\u2020', '\u00B0', '\u00A2', '\u00A3', '\u00A7', '\u2022', '\u00B6', '\u00DF', // A0-A7
            '\u00AE', '\u00A9', '\u2122', '\u00B4', '\u00A8', '\u2260', '\u00C6', '\u00D8', // A8-AF
            '\u221E', '\u00B1', '\u2264', '\u2265', '\u00A5', '\u00B5', '\u2202', '\u2211', // B0-B7
            '\u220F', '\u03C0', '\u222B', '\u00AA', '\u00BA', '\u03A9', '\u00E6', '\u00F8', // B8-BF
            '\u00BF', '\u00A1', '\u00AC', '\u221A', '\u0192', '\u2248', '\u2206', '\u00AB', // C0-C7
            '\u00BB', '\u2026', '\u00A0', '\u00C0', '\u00C3', '\u00D5', '\u0152', '\u0153', // C8-CF
            '\u2013', '\u2014', '\u201C', '\u201D', '\u2018', '\u2019', '\u00F7', '\u25CA', // D0-D7
            '\u00FF', '\u0178', '\u2044', '\u20AC', '\u2039', '\u203A', '\uFB01', '\uFB02', // D8-DF
            '\u2021', '\u00B7', '\u201A', '\u201E', '\u2030', '\u00C2', '\u00CA', '\u00C1', // E0-E7
            '\u00CB', '\u00C8', '\u00CD', '\u00CE', '\u00CF', '\u00CC', '\u00D3', '\u00D4', // E8-EF
            '\uF8FF', '\u00D2', '\u00DA', '\u00DB', '\u00D9', '\u0131', '\u02C6', '\u02DC', // F0-F7
            '\u00AF', '\u02D8', '\u02D9', '\u02DA', '\u00B8', '\u02DD', '\u02DB', '\u02C7', // F8-FF
        ];
        hi.CopyTo(t.AsSpan(128));
        return t;
    }

    private static char[] BuildStandardTable()
    {
        var t = new char[256];
        for (int i = 0; i < 128; i++)
            t[i] = (char)i;

        // Adobe StandardEncoding differences in 0x20..0x7F and 0xA0..0xFF
        t[0x27] = '\u2019'; // quoteright
        t[0x60] = '\u2018'; // quoteleft

        t[0xA1] = '\u00A1'; // exclamdown
        t[0xA2] = '\u00A2'; // cent
        t[0xA3] = '\u00A3'; // sterling
        t[0xA4] = '\u2044'; // fraction
        t[0xA5] = '\u00A5'; // yen
        t[0xA6] = '\u0192'; // florin
        t[0xA7] = '\u00A7'; // section
        t[0xA8] = '\u00A4'; // currency
        t[0xA9] = '\u0027'; // quotesingle
        t[0xAA] = '\u201C'; // quotedblleft
        t[0xAB] = '\u00AB'; // guillemotleft
        t[0xAC] = '\u2039'; // guilsinglleft
        t[0xAD] = '\u203A'; // guilsinglright
        t[0xAE] = '\uFB01'; // fi
        t[0xAF] = '\uFB02'; // fl
        t[0xB1] = '\u2013'; // endash
        t[0xB2] = '\u2020'; // dagger
        t[0xB3] = '\u2021'; // daggerdbl
        t[0xB4] = '\u00B7'; // periodcentered
        t[0xB6] = '\u00B6'; // paragraph
        t[0xB7] = '\u2022'; // bullet
        t[0xB8] = '\u201A'; // quotesinglbase
        t[0xB9] = '\u201E'; // quotedblbase
        t[0xBA] = '\u201D'; // quotedblright
        t[0xBB] = '\u00BB'; // guillemotright
        t[0xBC] = '\u2026'; // ellipsis
        t[0xBD] = '\u2030'; // perthousand
        t[0xBF] = '\u00BF'; // questiondown
        t[0xC1] = '\u0060'; // grave
        t[0xC2] = '\u00B4'; // acute
        t[0xC3] = '\u02C6'; // circumflex
        t[0xC4] = '\u02DC'; // tilde
        t[0xC5] = '\u00AF'; // macron
        t[0xC6] = '\u02D8'; // breve
        t[0xC7] = '\u02D9'; // dotaccent
        t[0xC8] = '\u00A8'; // dieresis
        t[0xCA] = '\u02DA'; // ring
        t[0xCB] = '\u00B8'; // cedilla
        t[0xCD] = '\u02DD'; // hungarumlaut
        t[0xCE] = '\u02DB'; // ogonek
        t[0xCF] = '\u02C7'; // caron
        t[0xD0] = '\u2014'; // emdash
        t[0xE1] = '\u00C6'; // AE
        t[0xE3] = '\u00AA'; // ordfeminine
        t[0xE8] = '\u0141'; // Lslash
        t[0xE9] = '\u00D8'; // Oslash
        t[0xEA] = '\u0152'; // OE
        t[0xEB] = '\u00BA'; // ordmasculine
        t[0xF1] = '\u00E6'; // ae
        t[0xF5] = '\u0131'; // dotlessi
        t[0xF8] = '\u0142'; // lslash
        t[0xF9] = '\u00F8'; // oslash
        t[0xFA] = '\u0153'; // oe
        t[0xFB] = '\u00DF'; // germandbls
        return t;
    }

    private static Dictionary<string, string> BuildAglMap() => new(StringComparer.Ordinal)
    {
        // ASCII punctuation & symbols
        ["space"] = " ",
        ["nbspace"] = "\u00A0",
        ["nonbreakingspace"] = "\u00A0",
        ["exclam"] = "!",
        ["quotedbl"] = "\"",
        ["numbersign"] = "#",
        ["dollar"] = "$",
        ["percent"] = "%",
        ["ampersand"] = "&",
        ["quotesingle"] = "'",
        ["parenleft"] = "(",
        ["parenright"] = ")",
        ["asterisk"] = "*",
        ["plus"] = "+",
        ["comma"] = ",",
        ["hyphen"] = "-",
        ["sfthyphen"] = "\u00AD",
        ["softhyphen"] = "\u00AD",
        ["period"] = ".",
        ["slash"] = "/",
        ["zero"] = "0",
        ["one"] = "1",
        ["two"] = "2",
        ["three"] = "3",
        ["four"] = "4",
        ["five"] = "5",
        ["six"] = "6",
        ["seven"] = "7",
        ["eight"] = "8",
        ["nine"] = "9",
        ["colon"] = ":",
        ["semicolon"] = ";",
        ["less"] = "<",
        ["equal"] = "=",
        ["greater"] = ">",
        ["question"] = "?",
        ["at"] = "@",
        ["bracketleft"] = "[",
        ["backslash"] = "\\",
        ["bracketright"] = "]",
        ["asciicircum"] = "^",
        ["underscore"] = "_",
        ["grave"] = "`",
        ["braceleft"] = "{",
        ["bar"] = "|",
        ["braceright"] = "}",
        ["asciitilde"] = "~",

        // Common typography, currency, math & Latin-1 / WinAnsi / MacRoman
        ["Euro"] = "\u20AC",
        ["exclamdown"] = "\u00A1",
        ["cent"] = "\u00A2",
        ["sterling"] = "\u00A3",
        ["currency"] = "\u00A4",
        ["yen"] = "\u00A5",
        ["brokenbar"] = "\u00A6",
        ["section"] = "\u00A7",
        ["dieresis"] = "\u00A8",
        ["copyright"] = "\u00A9",
        ["ordfeminine"] = "\u00AA",
        ["guillemotleft"] = "\u00AB",
        ["logicalnot"] = "\u00AC",
        ["registered"] = "\u00AE",
        ["macron"] = "\u00AF",
        ["degree"] = "\u00B0",
        ["plusminus"] = "\u00B1",
        ["twosuperior"] = "\u00B2",
        ["threesuperior"] = "\u00B3",
        ["acute"] = "\u00B4",
        ["mu"] = "\u00B5",
        ["paragraph"] = "\u00B6",
        ["periodcentered"] = "\u00B7",
        ["cedilla"] = "\u00B8",
        ["onesuperior"] = "\u00B9",
        ["ordmasculine"] = "\u00BA",
        ["guillemotright"] = "\u00BB",
        ["onequarter"] = "\u00BC",
        ["onehalf"] = "\u00BD",
        ["threequarters"] = "\u00BE",
        ["questiondown"] = "\u00BF",

        // Uppercase Latin-1 accented
        ["Agrave"] = "\u00C0",
        ["Aacute"] = "\u00C1",
        ["Acircumflex"] = "\u00C2",
        ["Atilde"] = "\u00C3",
        ["Adieresis"] = "\u00C4",
        ["Aring"] = "\u00C5",
        ["AE"] = "\u00C6",
        ["Ccedilla"] = "\u00C7",
        ["Egrave"] = "\u00C8",
        ["Eacute"] = "\u00C9",
        ["Ecircumflex"] = "\u00CA",
        ["Edieresis"] = "\u00CB",
        ["Igrave"] = "\u00CC",
        ["Iacute"] = "\u00CD",
        ["Icircumflex"] = "\u00CE",
        ["Idieresis"] = "\u00CF",
        ["Eth"] = "\u00D0",
        ["Ntilde"] = "\u00D1",
        ["Ograve"] = "\u00D2",
        ["Oacute"] = "\u00D3",
        ["Ocircumflex"] = "\u00D4",
        ["Otilde"] = "\u00D5",
        ["Odieresis"] = "\u00D6",
        ["multiply"] = "\u00D7",
        ["Oslash"] = "\u00D8",
        ["Ugrave"] = "\u00D9",
        ["Uacute"] = "\u00DA",
        ["Ucircumflex"] = "\u00DB",
        ["Udieresis"] = "\u00DC",
        ["Yacute"] = "\u00DD",
        ["Thorn"] = "\u00DE",
        ["germandbls"] = "\u00DF",

        // Lowercase Latin-1 accented
        ["agrave"] = "\u00E0",
        ["aacute"] = "\u00E1",
        ["acircumflex"] = "\u00E2",
        ["atilde"] = "\u00E3",
        ["adieresis"] = "\u00E4",
        ["aring"] = "\u00E5",
        ["ae"] = "\u00E6",
        ["ccedilla"] = "\u00E7",
        ["egrave"] = "\u00E8",
        ["eacute"] = "\u00E9",
        ["ecircumflex"] = "\u00EA",
        ["edieresis"] = "\u00EB",
        ["igrave"] = "\u00EC",
        ["iacute"] = "\u00ED",
        ["icircumflex"] = "\u00EE",
        ["idieresis"] = "\u00EF",
        ["eth"] = "\u00F0",
        ["ntilde"] = "\u00F1",
        ["ograve"] = "\u00F2",
        ["oacute"] = "\u00F3",
        ["ocircumflex"] = "\u00F4",
        ["otilde"] = "\u00F5",
        ["odieresis"] = "\u00F6",
        ["divide"] = "\u00F7",
        ["oslash"] = "\u00F8",
        ["ugrave"] = "\u00F9",
        ["uacute"] = "\u00FA",
        ["ucircumflex"] = "\u00FB",
        ["udieresis"] = "\u00FC",
        ["yacute"] = "\u00FD",
        ["thorn"] = "\u00FE",
        ["ydieresis"] = "\u00FF",

        // Latin Extended & punctuation
        ["dotlessi"] = "\u0131",
        ["Lslash"] = "\u0141",
        ["lslash"] = "\u0142",
        ["OE"] = "\u0152",
        ["oe"] = "\u0153",
        ["Scaron"] = "\u0160",
        ["scaron"] = "\u0161",
        ["Ydieresis"] = "\u0178",
        ["Zcaron"] = "\u017D",
        ["zcaron"] = "\u017E",
        ["florin"] = "\u0192",
        ["circumflex"] = "\u02C6",
        ["caron"] = "\u02C7",
        ["breve"] = "\u02D8",
        ["dotaccent"] = "\u02D9",
        ["ring"] = "\u02DA",
        ["ogonek"] = "\u02DB",
        ["tilde"] = "\u02DC",
        ["hungarumlaut"] = "\u02DD",

        // Punctuation & typographic quotes/dashes
        ["endash"] = "\u2013",
        ["emdash"] = "\u2014",
        ["quoteleft"] = "\u2018",
        ["quoteright"] = "\u2019",
        ["quotesinglbase"] = "\u201A",
        ["quotedblleft"] = "\u201C",
        ["quotedblright"] = "\u201D",
        ["quotedblbase"] = "\u201E",
        ["dagger"] = "\u2020",
        ["daggerdbl"] = "\u2021",
        ["bullet"] = "\u2022",
        ["ellipsis"] = "\u2026",
        ["perthousand"] = "\u2030",
        ["guilsinglleft"] = "\u2039",
        ["guilsinglright"] = "\u203A",
        ["fraction"] = "\u2044",
        ["trademark"] = "\u2122",
        ["minus"] = "\u2212",
        ["infinity"] = "\u221E",
        ["lessequal"] = "\u2264",
        ["greaterequal"] = "\u2265",
        ["notequal"] = "\u2260",
        ["approxequal"] = "\u2248",
        ["partialdiff"] = "\u2202",
        ["summation"] = "\u2211",
        ["product"] = "\u220F",
        ["radical"] = "\u221A",
        ["integral"] = "\u222B",
        ["Omega"] = "\u03A9",
        ["pi"] = "\u03C0",
        ["Delta"] = "\u2206",
        ["lozenge"] = "\u25CA",

        // Standard ligatures
        ["fi"] = "fi",
        ["fl"] = "fl",
        ["ff"] = "ff",
        ["ffi"] = "ffi",
        ["ffl"] = "ffl"
    };
}
