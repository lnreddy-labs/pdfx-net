using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

namespace PdfX.Tests;

/// <summary>
/// CI-enforced integrity checks for the ISO 32000-2 / ISO 19005-2 conformance map at
/// <c>docs/conformance/iso-32000-2.md</c>. Fails the test suite if a clause is marked <c>Done</c>
/// without naming a real test, if any referenced test does not exist in <c>PdfX.Tests</c>,
/// if clause IDs are duplicated or out of order, or if the summary counts drift.
/// </summary>
public sealed partial class ConformanceMapTests
{
    private static readonly HashSet<string> ValidStatuses = new(StringComparer.Ordinal)
    {
        "Done",
        "Partial",
        "Not Started",
        "N/A"
    };

    private static readonly HashSet<string> EmptyTestSentinels = new(StringComparer.OrdinalIgnoreCase)
    {
        "",
        "-",
        "—",
        "–",
        "none",
        "n/a"
    };

    [Fact]
    public void ConformanceMap_HasAtLeast100Clauses_AndNoDuplicateClauseIds()
    {
        var map = LoadConformanceMap();

        Assert.True(
            map.Clauses.Count >= 100,
            $"Expected at least 100 ISO 32000-2 / ISO 19005-2 clauses in {map.RelativePath}, found {map.Clauses.Count}.");

        var duplicates = map.Clauses
            .GroupBy(c => c.ClauseId, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => $"'{g.Key}' on lines {string.Join(", ", g.Select(x => x.LineNumber))}")
            .ToList();

        Assert.True(
            duplicates.Count == 0,
            $"Duplicate clause ID(s) found in {map.RelativePath}:\n  - {string.Join("\n  - ", duplicates)}");
    }

    [Fact]
    public void ConformanceMap_ClauseIds_AreValidAndLogicallySorted()
    {
        var map = LoadConformanceMap();
        var invalid = new List<string>();
        var parsedKeys = new List<(ClauseRow Row, ClauseSortKey Key)>(map.Clauses.Count);

        foreach (var row in map.Clauses)
        {
            if (TryParseClauseSortKey(row.ClauseId, out var key))
                parsedKeys.Add((row, key));
            else
                invalid.Add($"Line {row.LineNumber}: unrecognized clause ID '{row.ClauseId}'");
        }

        Assert.True(
            invalid.Count == 0,
            $"Unrecognized clause ID format(s) in {map.RelativePath}:\n  - {string.Join("\n  - ", invalid)}");

        var outOfOrder = new List<string>();
        for (int i = 1; i < parsedKeys.Count; i++)
        {
            var prev = parsedKeys[i - 1];
            var curr = parsedKeys[i];
            if (prev.Key.CompareTo(curr.Key) >= 0)
            {
                outOfOrder.Add(
                    $"Line {curr.Row.LineNumber}: '{curr.Row.ClauseId}' must come after '{prev.Row.ClauseId}' (line {prev.Row.LineNumber})");
            }
        }

        Assert.True(
            outOfOrder.Count == 0,
            $"Clause IDs in {map.RelativePath} are not strictly sorted in logical ISO order:\n  - {string.Join("\n  - ", outOfOrder)}");
    }

    [Fact]
    public void ConformanceMap_AllRows_HaveValidStatus()
    {
        var map = LoadConformanceMap();
        var invalid = map.Clauses
            .Where(c => !ValidStatuses.Contains(c.Status))
            .Select(c => $"Line {c.LineNumber} ({c.ClauseId}): invalid status '{c.Status}' (allowed: {string.Join(", ", ValidStatuses)})")
            .ToList();

        Assert.True(
            invalid.Count == 0,
            $"Invalid status value(s) in {map.RelativePath}:\n  - {string.Join("\n  - ", invalid)}");
    }

    [Fact]
    public void ConformanceMap_DoneClauses_MustNameAtLeastOneTest()
    {
        var map = LoadConformanceMap();
        var missingTests = map.Clauses
            .Where(c => string.Equals(c.Status, "Done", StringComparison.Ordinal) && c.Tests.Count == 0)
            .Select(c => $"Line {c.LineNumber} ({c.ClauseId} - {c.Title}): marked Done with no test reference (raw Tests cell: '{c.RawTestsCell}')")
            .ToList();

        Assert.True(
            missingTests.Count == 0,
            $"Clause(s) marked 'Done' without naming at least one real test in {map.RelativePath}:\n  - {string.Join("\n  - ", missingTests)}");
    }

    [Fact]
    public void ConformanceMap_AllReferencedTests_ExistInTestAssembly()
    {
        var map = LoadConformanceMap();
        var discoveredTests = DiscoverAllXunitTests();

        Assert.True(
            discoveredTests.Count > 0,
            "Reflection discovered zero [Fact]/[Theory] tests in PdfX.Tests assembly.");

        var failures = new List<string>();
        foreach (var row in map.Clauses)
        {
            foreach (string testRef in row.Tests)
            {
                if (!TestReferenceFormatRegex().IsMatch(testRef))
                {
                    failures.Add(
                        $"Line {row.LineNumber} ({row.ClauseId}): malformed test reference '{testRef}' (expected 'ClassName.MethodName')");
                    continue;
                }

                if (testRef.StartsWith($"{nameof(ConformanceMapTests)}.", StringComparison.Ordinal))
                {
                    failures.Add(
                        $"Line {row.LineNumber} ({row.ClauseId}): '{testRef}' cannot self-reference {nameof(ConformanceMapTests)} as feature proof");
                    continue;
                }

                if (!discoveredTests.Contains(testRef))
                {
                    failures.Add(
                        $"Line {row.LineNumber} ({row.ClauseId}, status={row.Status}): test '{testRef}' does not exist as a [Fact]/[Theory] method in PdfX.Tests");
                }
            }
        }

        Assert.True(
            failures.Count == 0,
            $"Broken or non-existent test reference(s) in {map.RelativePath}:\n  - {string.Join("\n  - ", failures)}");
    }

    [Fact]
    public void ConformanceMap_SummaryCounts_MatchActualParsedRows()
    {
        var map = LoadConformanceMap();

        int actualDone = map.Clauses.Count(c => c.Status == "Done");
        int actualPartial = map.Clauses.Count(c => c.Status == "Partial");
        int actualNotStarted = map.Clauses.Count(c => c.Status == "Not Started");
        int actualNa = map.Clauses.Count(c => c.Status == "N/A");
        int actualTotal = map.Clauses.Count;

        var expectedByKey = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["Done"] = actualDone,
            ["Partial"] = actualPartial,
            ["Not Started"] = actualNotStarted,
            ["N/A"] = actualNa,
            ["Total"] = actualTotal
        };

        var mismatches = new List<string>();
        foreach (var (key, actual) in expectedByKey)
        {
            if (!map.SummaryCounts.TryGetValue(key, out int declared))
            {
                mismatches.Add($"Summary table is missing required row '{key}' (actual={actual})");
            }
            else if (declared != actual)
            {
                mismatches.Add($"Summary '{key}' declares {declared}, but document actually contains {actual}");
            }
        }

        Assert.True(
            mismatches.Count == 0,
            $"Summary counts in {map.RelativePath} do not match parsed clause rows:\n  - {string.Join("\n  - ", mismatches)}\n" +
            $"Actual counts: Done={actualDone}, Partial={actualPartial}, Not Started={actualNotStarted}, N/A={actualNa}, Total={actualTotal}");
    }

    // -------------------------------------------------------------------------
    // Parsing & Discovery Helpers
    // -------------------------------------------------------------------------

    private sealed record ClauseRow(
        int LineNumber,
        string ClauseId,
        string Title,
        string Status,
        string RawTestsCell,
        IReadOnlyList<string> Tests,
        string Notes);

    private sealed record ParsedConformanceMap(
        string RelativePath,
        IReadOnlyDictionary<string, int> SummaryCounts,
        IReadOnlyList<ClauseRow> Clauses);

    private static ParsedConformanceMap LoadConformanceMap()
    {
        string repoRoot = FindRepoRoot();
        string relativePath = Path.Combine("docs", "conformance", "iso-32000-2.md");
        string fullPath = Path.Combine(repoRoot, relativePath);

        Assert.True(File.Exists(fullPath), $"Conformance map file not found at '{fullPath}'.");

        string[] lines = File.ReadAllLines(fullPath);
        var summaryCounts = ParseSummaryTable(lines, relativePath);
        var clauses = ParseClauseRows(lines);

        return new ParsedConformanceMap(relativePath.Replace('\\', '/'), summaryCounts, clauses);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PdfX.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException(
            $"Could not locate repository root containing 'PdfX.slnx' starting from '{AppContext.BaseDirectory}'.");
    }

    private static Dictionary<string, int> ParseSummaryTable(string[] lines, string relativePath)
    {
        const string startMarker = "<!-- CONFORMANCE_SUMMARY_START -->";
        const string endMarker = "<!-- CONFORMANCE_SUMMARY_END -->";

        int startIdx = -1;
        int endIdx = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed == startMarker && startIdx < 0) startIdx = i;
            else if (trimmed == endMarker && startIdx >= 0) { endIdx = i; break; }
        }

        Assert.True(
            startIdx >= 0 && endIdx > startIdx,
            $"Could not locate {startMarker} ... {endMarker} block in {relativePath}.");

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = startIdx + 1; i < endIdx; i++)
        {
            var cells = SplitMarkdownRow(lines[i]);
            if (cells is null || cells.Count < 2) continue;

            string label = StripMarkdownFormatting(cells[0]);
            string valueText = StripMarkdownFormatting(cells[1]);

            if (label.Equals("Status", StringComparison.OrdinalIgnoreCase) || IsSeparatorRow(cells))
                continue;

            if (int.TryParse(valueText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count))
                counts[label] = count;
        }

        return counts;
    }

    private static List<ClauseRow> ParseClauseRows(string[] lines)
    {
        var rows = new List<ClauseRow>();
        bool inClauseTable = false;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            var cells = SplitMarkdownRow(line);
            if (cells is null)
            {
                inClauseTable = false;
                continue;
            }

            if (cells.Count == 5 &&
                StripMarkdownFormatting(cells[0]).Equals("Clause", StringComparison.OrdinalIgnoreCase) &&
                StripMarkdownFormatting(cells[2]).Equals("Status", StringComparison.OrdinalIgnoreCase) &&
                StripMarkdownFormatting(cells[3]).Equals("Tests", StringComparison.OrdinalIgnoreCase))
            {
                inClauseTable = true;
                continue;
            }

            if (!inClauseTable)
                continue;

            if (IsSeparatorRow(cells))
                continue;

            Assert.True(
                cells.Count == 5,
                $"Line {i + 1}: expected 5 columns in clause table row, found {cells.Count}: {line}");

            string clauseId = StripMarkdownFormatting(cells[0]);
            string title = cells[1].Trim();
            string status = StripMarkdownFormatting(cells[2]);
            string rawTests = cells[3].Trim();
            string notes = cells[4].Trim();

            var tests = ParseTestReferences(rawTests);
            rows.Add(new ClauseRow(i + 1, clauseId, title, status, rawTests, tests, notes));
        }

        return rows;
    }

    private static List<string> ParseTestReferences(string rawTestsCell)
    {
        string trimmed = rawTestsCell.Trim();
        if (EmptyTestSentinels.Contains(trimmed))
            return [];

        var results = new List<string>();
        foreach (string part in trimmed.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            string cleaned = part.Trim().Trim('`').Trim();
            if (EmptyTestSentinels.Contains(cleaned))
                continue;
            results.Add(cleaned);
        }
        return results;
    }

    private static List<string>? SplitMarkdownRow(string line)
    {
        string trimmed = line.Trim();
        if (!trimmed.StartsWith('|') || !trimmed.EndsWith('|') || trimmed.Length < 2)
            return null;

        string inner = trimmed[1..^1];
        var cells = new List<string>();
        var current = new System.Text.StringBuilder();
        for (int i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '\\' && i + 1 < inner.Length && inner[i + 1] == '|')
            {
                current.Append('|');
                i++;
                continue;
            }
            if (inner[i] == '|')
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }
            current.Append(inner[i]);
        }
        cells.Add(current.ToString().Trim());
        return cells;
    }

    private static bool IsSeparatorRow(List<string> cells) =>
        cells.All(c =>
        {
            string s = c.Trim();
            if (s.Length == 0) return false;
            foreach (char ch in s)
            {
                if (ch != '-' && ch != ':' && ch != ' ')
                    return false;
            }
            return s.Contains('-');
        });

    private static string StripMarkdownFormatting(string value) =>
        value.Trim().Trim('*').Trim('`').Trim();

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "xUnit test discovery runs on full net10.0 runtime, not trimmed AOT.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "xUnit test discovery runs on full net10.0 runtime, not trimmed AOT.")]
    private static HashSet<string> DiscoverAllXunitTests()
    {
        var assembly = typeof(ConformanceMapTests).Assembly;
        var discovered = new HashSet<string>(StringComparer.Ordinal);

        foreach (var type in assembly.GetTypes())
        {
            if (!type.IsClass || type.IsAbstract)
                continue;

            var methods = type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);

            foreach (var method in methods)
            {
                // In xUnit 2.x, [Theory] derives from FactAttribute, so checking FactAttribute covers both [Fact] and [Theory].
                if (method.GetCustomAttributes(typeof(FactAttribute), inherit: true).Length > 0)
                {
                    discovered.Add($"{type.Name}.{method.Name}");
                }
            }
        }

        return discovered;
    }

    private readonly record struct ClauseSortKey(int Group, string Prefix, int[] Segments) : IComparable<ClauseSortKey>
    {
        public int CompareTo(ClauseSortKey other)
        {
            int cmp = Group.CompareTo(other.Group);
            if (cmp != 0) return cmp;

            cmp = StringComparer.Ordinal.Compare(Prefix, other.Prefix);
            if (cmp != 0) return cmp;

            int minLen = Math.Min(Segments.Length, other.Segments.Length);
            for (int i = 0; i < minLen; i++)
            {
                cmp = Segments[i].CompareTo(other.Segments[i]);
                if (cmp != 0) return cmp;
            }

            return Segments.Length.CompareTo(other.Segments.Length);
        }
    }

    private static bool TryParseClauseSortKey(string clauseId, out ClauseSortKey key)
    {
        // Group 0: ISO 32000-2 numeric clauses, e.g. "7.2.2", "12.5.6.19"
        var numericMatch = Iso32000NumericClauseRegex().Match(clauseId);
        if (numericMatch.Success)
        {
            int[] segs = ParseNumericSegments(clauseId);
            key = new ClauseSortKey(Group: 0, Prefix: "", Segments: segs);
            return true;
        }

        // Group 1: ISO 32000-2 Annexes, e.g. "Annex A", "Annex D.2"
        var annexMatch = Iso32000AnnexClauseRegex().Match(clauseId);
        if (annexMatch.Success)
        {
            string letter = annexMatch.Groups[1].Value;
            int[] segs = annexMatch.Groups[2].Success ? ParseNumericSegments(annexMatch.Groups[2].Value) : [];
            key = new ClauseSortKey(Group: 1, Prefix: letter, Segments: segs);
            return true;
        }

        // Group 2: ISO 19005-2 PDF/A-2b clauses, e.g. "ISO 19005-2 6.1.2"
        var pdfaMatch = Iso19005ClauseRegex().Match(clauseId);
        if (pdfaMatch.Success)
        {
            int[] segs = ParseNumericSegments(pdfaMatch.Groups[1].Value);
            key = new ClauseSortKey(Group: 2, Prefix: "ISO 19005-2", Segments: segs);
            return true;
        }

        key = default;
        return false;
    }

    private static int[] ParseNumericSegments(string dotted) =>
        dotted.Split('.').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();

    [GeneratedRegex(@"^\d+(?:\.\d+)*$")]
    private static partial Regex Iso32000NumericClauseRegex();

    [GeneratedRegex(@"^Annex ([A-Z])(?:\.(\d+(?:\.\d+)*))?$")]
    private static partial Regex Iso32000AnnexClauseRegex();

    [GeneratedRegex(@"^ISO 19005-2 (\d+(?:\.\d+)*)$")]
    private static partial Regex Iso19005ClauseRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex TestReferenceFormatRegex();
}
