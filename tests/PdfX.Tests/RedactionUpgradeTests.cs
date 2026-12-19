using System.Text;
using PdfX.Core.Document;
using PdfX.Core.Forms;
using PdfX.Core.Redaction;
using PdfX.Core.Syntax;
using Xunit;

namespace PdfX.Tests;

public sealed class RedactionUpgradeTests
{
    [Fact]
    public void SubRunRedaction_TjMidSentence_PreservesPrefixAndSuffix_AndExcisesOnlyPiiBytes()
    {
        // Case 1: Empty ReplacementLabel -> single clean TJ array preserving prefix/suffix with exact displacement
        using (var doc = PdfDocument.Create())
        {
            doc.AddBlankPage();
            string stream = "BT /F1 12 Tf 72 700 Td (Name: Alice, SSN: 123-45-6789, OK) Tj ET";
            doc.SetPageContentBytes(0, Encoding.Latin1.GetBytes(stream), compress: false);

            var origRuns = doc.ExtractPageTextRuns(0);
            Assert.Single(origRuns);
            double fullLineWidth = origRuns[0].Width;

            var report = PdfRedactor.Redact(doc, new RedactionOptions
            {
                Patterns = [@"\b\d{3}-\d{2}-\d{4}\b"],
                ReplacementLabel = "",
                DrawBlackoutBar = true,
                ScrubMetadata = true
            });

            Assert.Equal(1, report.TextRunsRemoved);
            Assert.Equal(1, report.SubRunsSplit);

            byte[] saved = doc.ToArray();
            using var reopened = PdfDocument.Open(saved);
            string rawAfter = Encoding.Latin1.GetString(reopened.GetPageContentBytes(0));

            Assert.DoesNotContain("123-45-6789", rawAfter);
            Assert.DoesNotContain("123-45", rawAfter);
            Assert.DoesNotContain("6789", rawAfter);
            Assert.Contains("[(Name: Alice, SSN: ) -5670 (, OK)] TJ", rawAfter);

            string extracted = reopened.ExtractPageText(0);
            Assert.Contains("Name: Alice, SSN: ", extracted);
            Assert.Contains(", OK", extracted);
            Assert.DoesNotContain("123-45-6789", extracted);

            // Blackout bar must cover only the SSN (~68pt), not the whole line (~197pt)
            var interpreted = PdfX.Core.Text.PdfTextInterpreter.InterpretPage(reopened, 0);
            Assert.Single(interpreted.DarkRects);
            Assert.InRange(interpreted.DarkRects[0].Width, 60.0, 75.0);
            Assert.True(interpreted.DarkRects[0].Width < fullLineWidth * 0.5);

            var audit = PdfRedactor.AuditFakeRedactions(reopened);
            Assert.False(audit.HasVulnerabilities);
            Assert.Empty(audit.Findings);
        }

        // Case 2: Non-empty ReplacementLabel -> preserves prefix/suffix at exact original suffix X and passes audit
        using (var doc2 = PdfDocument.Create())
        {
            doc2.AddBlankPage();
            // Fixed-width Courier 10pt (6pt/char) to verify exact suffix X coordinate
            string stream = "BT /F3 10 Tf 72 700 Td (SSN: 123-45-6789 OK) Tj ET";
            doc2.SetPageContentBytes(0, Encoding.Latin1.GetBytes(stream), compress: false);
            // "SSN: " = 5 chars (30pt), "123-45-6789" = 11 chars (66pt) -> " OK" starts at 72 + 96 = 168.0pt

            var report = PdfRedactor.Redact(doc2, new RedactionOptions
            {
                Patterns = [@"\b\d{3}-\d{2}-\d{4}\b"],
                ReplacementLabel = "[REDACTED]",
                DrawBlackoutBar = true
            });

            Assert.Equal(1, report.TextRunsRemoved);
            Assert.Equal(1, report.SubRunsSplit);

            using var reopened2 = PdfDocument.Open(doc2.ToArray());
            string rawAfter2 = Encoding.Latin1.GetString(reopened2.GetPageContentBytes(0));
            Assert.DoesNotContain("123-45-6789", rawAfter2);
            Assert.Contains("[REDACTED]", rawAfter2);

            var runs2 = reopened2.ExtractPageTextRuns(0);
            Assert.Equal(3, runs2.Count);
            Assert.Equal("SSN: ", runs2[0].Text);
            Assert.Equal(72.0, runs2[0].X, precision: 2);
            Assert.Equal("[REDACTED]", runs2[1].Text);
            Assert.Equal(" OK", runs2[2].Text);
            Assert.Equal(168.0, runs2[2].X, precision: 2);

            var audit2 = PdfRedactor.AuditFakeRedactions(reopened2);
            Assert.False(audit2.HasVulnerabilities);
        }
    }

    [Fact]
    public void SubRunRedaction_TjKerningArray_MatchesAcrossKerningSplits_AndPreservesSurroundingText()
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage();
        string stream = """
            BT
            /F1 12 Tf
            72 700 Td
            [(User: ) (123-) -20 (45-6789) ( done)] TJ
            0 -20 Td
            [(Al) -15 (ice: ) (987-) -25 (65-4321) ( o) 10 (k)] TJ
            ET
            """;
        doc.SetPageContentBytes(0, Encoding.Latin1.GetBytes(stream), compress: false);

        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = [@"\b\d{3}-\d{2}-\d{4}\b"],
            ReplacementLabel = "",
            DrawBlackoutBar = true
        });

        Assert.Equal(2, report.TextRunsRemoved);
        Assert.Equal(2, report.SubRunsSplit);

        using var reopened = PdfDocument.Open(doc.ToArray());
        string rawAfter = Encoding.Latin1.GetString(reopened.GetPageContentBytes(0));

        // Zero surviving PII fragments
        Assert.DoesNotContain("123-", rawAfter);
        Assert.DoesNotContain("45-6789", rawAfter);
        Assert.DoesNotContain("987-", rawAfter);
        Assert.DoesNotContain("65-4321", rawAfter);

        // Surrounding text & original kerning numbers preserved, gap displacement includes internal kerning
        Assert.Contains("[(User: ) -5690 ( done)] TJ", rawAfter);
        Assert.Contains("[(Al) -15 (ice: ) -5695 ( o) 10 (k)] TJ", rawAfter);

        string extracted = reopened.ExtractPageText(0);
        Assert.Contains("User: ", extracted);
        Assert.Contains(" done", extracted);
        Assert.Contains("Alice: ", extracted);
        Assert.Contains(" ok", extracted);
        Assert.DoesNotContain("123-45-6789", extracted);
        Assert.DoesNotContain("987-65-4321", extracted);

        var audit = PdfRedactor.AuditFakeRedactions(reopened);
        Assert.False(audit.HasVulnerabilities);
        Assert.Empty(audit.Findings);
    }

    [Fact]
    public void SubRunRedaction_Type0CidFont_PreservesOriginalCidBytesForPrefixAndSuffix()
    {
        const string fullLine = "ID: 123-45-6789 [OK]";
        // Prefix "ID: " = indices 0..3 -> CIDs 0001..0004
        // PII    "123-45-6789" = indices 4..14 -> CIDs 0005..000F
        // Suffix " [OK]" = indices 15..19 -> CIDs 0010..0014

        // Test 1: ReplacementLabel = "" -> single clean TJ array with exact CID hex slices
        using (var doc = PdfDocument.Create())
        {
            var pageRef = doc.AddBlankPage();
            var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;
            string hexPayload = AttachMappedType0Font(doc, pageDict, "F0", fullLine, defaultWidth: 600);

            string stream = $"BT /F0 12 Tf 72 700 Td <{hexPayload}> Tj ET";
            doc.SetPageContentBytes(0, Encoding.ASCII.GetBytes(stream), compress: false);

            Assert.Equal(fullLine, doc.ExtractPageText(0));

            var report = PdfRedactor.Redact(doc, new RedactionOptions
            {
                Patterns = [@"\b\d{3}-\d{2}-\d{4}\b"],
                ReplacementLabel = "",
                DrawBlackoutBar = true
            });

            Assert.Equal(1, report.TextRunsRemoved);
            Assert.Equal(1, report.SubRunsSplit);

            using var reopened = PdfDocument.Open(doc.ToArray());
            string rawAfter = Encoding.Latin1.GetString(reopened.GetPageContentBytes(0));

            // Exact original CID bytes for prefix and suffix preserved; 11 * 600 = 6600 displacement
            Assert.Contains("[<0001000200030004> -6600 <00100011001200130014>] TJ", rawAfter);

            // Excised CID bytes must be completely absent
            Assert.DoesNotContain("0005", rawAfter);
            Assert.DoesNotContain("000A", rawAfter);
            Assert.DoesNotContain("000F", rawAfter);

            string extracted = reopened.ExtractPageText(0);
            Assert.Contains("ID: ", extracted);
            Assert.Contains(" [OK]", extracted);
            Assert.DoesNotContain("123-45-6789", extracted);

            var audit = PdfRedactor.AuditFakeRedactions(reopened);
            Assert.False(audit.HasVulnerabilities);
        }

        // Test 2: ReplacementLabel = "[REDACTED]" -> safely switches to Helvetica around the gap, preserves CIDs
        using (var doc2 = PdfDocument.Create())
        {
            var pageRef = doc2.AddBlankPage();
            var pageDict = (PdfDictionary)doc2.Resolve(pageRef)!;
            string hexPayload = AttachMappedType0Font(doc2, pageDict, "F0", fullLine, defaultWidth: 600);

            string stream = $"BT /F0 12 Tf 72 700 Td <{hexPayload}> Tj ET";
            doc2.SetPageContentBytes(0, Encoding.ASCII.GetBytes(stream), compress: false);

            var report = PdfRedactor.Redact(doc2, new RedactionOptions
            {
                Patterns = [@"\b\d{3}-\d{2}-\d{4}\b"],
                ReplacementLabel = "[REDACTED]",
                DrawBlackoutBar = true
            });

            Assert.Equal(1, report.TextRunsRemoved);
            Assert.Equal(1, report.SubRunsSplit);

            using var reopened2 = PdfDocument.Open(doc2.ToArray());
            string rawAfter2 = Encoding.Latin1.GetString(reopened2.GetPageContentBytes(0));

            Assert.Contains("<0001000200030004>", rawAfter2);
            Assert.Contains("<00100011001200130014>", rawAfter2);
            Assert.Contains("/F1 12 Tf ([REDACTED]) Tj /F0 12 Tf", rawAfter2);
            Assert.DoesNotContain("0005", rawAfter2);
            Assert.DoesNotContain("000F", rawAfter2);

            string extracted2 = reopened2.ExtractPageText(0);
            Assert.Contains("ID: ", extracted2);
            Assert.Contains("[REDACTED]", extracted2);
            Assert.Contains(" [OK]", extracted2);
            Assert.DoesNotContain("123-45-6789", extracted2);

            var audit2 = PdfRedactor.AuditFakeRedactions(reopened2);
            Assert.False(audit2.HasVulnerabilities);
        }
    }

    [Fact]
    public void SubRunRedaction_QuoteAndDoubleQuoteOperators_PreserveLineAdvanceAndSurroundingText()
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage();
        string stream = """
            BT
            /F3 12 Tf
            16 TL
            72 700 Td
            (Header Line) Tj
            (PrefixA 123-45-6789 SuffixA) '
            2 1 (PrefixB 987-65-4321 SuffixB) "
            (Footer Line) '
            ET
            """;
        doc.SetPageContentBytes(0, Encoding.Latin1.GetBytes(stream), compress: false);

        var origRuns = doc.ExtractPageTextRuns(0);
        Assert.Equal(4, origRuns.Count);

        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = [@"\b\d{3}-\d{2}-\d{4}\b"],
            ReplacementLabel = "",
            DrawBlackoutBar = true
        });

        Assert.Equal(2, report.TextRunsRemoved);
        Assert.Equal(2, report.SubRunsSplit);

        using var reopened = PdfDocument.Open(doc.ToArray());
        string rawAfter = Encoding.Latin1.GetString(reopened.GetPageContentBytes(0));

        // Zero surviving PII
        Assert.DoesNotContain("123-45-6789", rawAfter);
        Assert.DoesNotContain("987-65-4321", rawAfter);

        // Line positioning and spacing state operators preserved for ' and "
        Assert.Contains("T*", rawAfter);
        Assert.Contains("2 Tw 1 Tc T*", rawAfter);
        // Line 2 (Courier 12pt, Tc=0): 11 chars * 600 = -6600
        Assert.Contains("[(PrefixA ) -6600 ( SuffixA)] TJ", rawAfter);
        // Line 3 (Courier 12pt, Tc=1): 11 chars * ((0.6*12 + 1) / 12 * 1000) = -7516.667
        Assert.Contains("[(PrefixB ) -7516.667 ( SuffixB)] TJ", rawAfter);

        var afterRuns = reopened.ExtractPageTextRuns(0);
        Assert.Equal(4, afterRuns.Count);
        for (int i = 0; i < 4; i++)
            Assert.Equal(origRuns[i].Y, afterRuns[i].Y, precision: 2);

        string extracted = reopened.ExtractPageText(0);
        Assert.Contains("Header Line", extracted);
        Assert.Contains("PrefixA ", extracted);
        Assert.Contains(" SuffixA", extracted);
        Assert.Contains("PrefixB ", extracted);
        Assert.Contains(" SuffixB", extracted);
        Assert.Contains("Footer Line", extracted);
        Assert.DoesNotContain("123-45-6789", extracted);
        Assert.DoesNotContain("987-65-4321", extracted);

        var audit = PdfRedactor.AuditFakeRedactions(reopened);
        Assert.False(audit.HasVulnerabilities);
    }

    [Fact]
    public void SubRunRedaction_RegionBox_ExcisesOnlyOverlappingGlyphs()
    {
        using var doc = PdfDocument.Create();
        doc.AddBlankPage();
        // Courier 10pt = exact 6pt per glyph:
        // "Keep: " = [72..108], "SECRET_KEY" = [108..168], " Done" = [168..198]
        string stream = "BT /F3 10 Tf 72 700 Td (Keep: SECRET_KEY Done) Tj ET";
        doc.SetPageContentBytes(0, Encoding.Latin1.GetBytes(stream), compress: false);

        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Regions = [new RedactionBox(PageIndex: 0, X: 108.5, Y: 695, Width: 59.0, Height: 18)],
            ReplacementLabel = "",
            DrawBlackoutBar = true
        });

        Assert.Equal(1, report.TextRunsRemoved);
        Assert.Equal(1, report.SubRunsSplit);
        Assert.Equal(1, report.RegionsExcised);

        using var reopened = PdfDocument.Open(doc.ToArray());
        string rawAfter = Encoding.Latin1.GetString(reopened.GetPageContentBytes(0));

        Assert.DoesNotContain("SECRET_KEY", rawAfter);
        Assert.DoesNotContain("SECRET", rawAfter);
        Assert.Contains("[(Keep: ) -6000 ( Done)] TJ", rawAfter);

        string extracted = reopened.ExtractPageText(0);
        Assert.Contains("Keep: ", extracted);
        Assert.Contains(" Done", extracted);
        Assert.DoesNotContain("SECRET_KEY", extracted);

        var audit = PdfRedactor.AuditFakeRedactions(reopened);
        Assert.False(audit.HasVulnerabilities);
    }

    [Fact]
    public void ScrubAnnotations_RedactsContentsTitleSubjectAndUri()
    {
        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;

        var noteAnnot = new PdfDictionary();
        noteAnnot.SetName("Type", "Annot");
        noteAnnot.SetName("Subtype", "Text");
        noteAnnot["Rect"] = new PdfArray(new PdfReal(72), new PdfReal(700), new PdfReal(92), new PdfReal(720));
        noteAnnot.SetString("Contents", "Reviewer saw SSN 123-45-6789 here");
        noteAnnot.SetString("T", "Reviewer 123-45-6789");
        noteAnnot.SetString("Subj", "PII Alert 123-45-6789");
        noteAnnot.SetString("RC", "<body><p>123-45-6789</p></body>");
        noteAnnot.SetString("NM", "annot-123-45-6789");

        var uriAction = new PdfDictionary();
        uriAction.SetName("S", "URI");
        uriAction.SetString("URI", "https://portal.example.com/lookup?ssn=123-45-6789");
        var linkAnnot = new PdfDictionary();
        linkAnnot.SetName("Type", "Annot");
        linkAnnot.SetName("Subtype", "Link");
        linkAnnot["Rect"] = new PdfArray(new PdfReal(72), new PdfReal(660), new PdfReal(220), new PdfReal(680));
        linkAnnot["A"] = doc.AddObject(uriAction);

        var cleanAnnot = new PdfDictionary();
        cleanAnnot.SetName("Type", "Annot");
        cleanAnnot.SetName("Subtype", "Text");
        cleanAnnot["Rect"] = new PdfArray(new PdfReal(72), new PdfReal(620), new PdfReal(92), new PdfReal(640));
        cleanAnnot.SetString("Contents", "Public general remark");

        pageDict["Annots"] = new PdfArray(
            doc.AddObject(noteAnnot),
            doc.AddObject(linkAnnot),
            doc.AddObject(cleanAnnot));

        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = [@"\b\d{3}-\d{2}-\d{4}\b"],
            ScrubAnnotations = true,
            ReplacementLabel = "[REDACTED]",
            ScrubMetadata = true
        });

        Assert.Equal(2, report.AnnotationsScrubbed);

        byte[] saved = doc.ToArray();
        AssertNoRawPiiInDocument(saved, "123-45-6789");

        using var reopened = PdfDocument.Open(saved);
        var p0 = (PdfDictionary)reopened.Resolve(reopened.GetPageRefs()[0])!;
        var annots = (PdfArray)reopened.Resolve(p0["Annots"])!;
        Assert.Equal(3, annots.Count);

        var n0 = (PdfDictionary)reopened.Resolve(annots[0])!;
        Assert.Equal("Reviewer saw SSN [REDACTED] here", n0.GetString("Contents"));
        Assert.Equal("Reviewer [REDACTED]", n0.GetString("T"));
        Assert.Equal("PII Alert [REDACTED]", n0.GetString("Subj"));
        Assert.Equal("<body><p>[REDACTED]</p></body>", n0.GetString("RC"));
        Assert.Equal("annot-[REDACTED]", n0.GetString("NM"));

        var l1 = (PdfDictionary)reopened.Resolve(annots[1])!;
        var act1 = (PdfDictionary)reopened.Resolve(l1["A"])!;
        Assert.Equal("https://portal.example.com/lookup?ssn=[REDACTED]", act1.GetString("URI"));

        var c2 = (PdfDictionary)reopened.Resolve(annots[2])!;
        Assert.Equal("Public general remark", c2.GetString("Contents"));
    }

    [Fact]
    public void ScrubFormFields_RedactsFieldValueAndClearsStaleAppearanceStream()
    {
        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();

        PdfAcroForm.AddTextField(doc, 0, "TaxpayerSsn", 72, 700, 200, 22, "123-45-6789");
        PdfAcroForm.AddTextField(doc, 0, "Department", 72, 660, 200, 22, "Engineering");

        // Fill fields (flatten: false) so PdfAcroForm creates real /AP /N appearance streams containing the values
        PdfAcroForm.FillFields(doc, new Dictionary<string, string>
        {
            ["TaxpayerSsn"] = "123-45-6789",
            ["Department"] = "Engineering"
        }, flatten: false);

        // Also populate /DV and /TU on TaxpayerSsn and create a nested /Kids field with /AP
        var acro = (PdfDictionary)doc.Resolve(doc.Catalog!["AcroForm"])!;
        var fields = (PdfArray)doc.Resolve(acro["Fields"])!;
        var ssnField = (PdfDictionary)doc.Resolve(fields[0])!;
        ssnField.SetString("DV", "Default 123-45-6789");
        ssnField.SetString("TU", "Enter SSN like 123-45-6789");
        Assert.NotNull(ssnField["AP"]);

        var childWidget = new PdfDictionary();
        childWidget.SetName("Type", "Annot");
        childWidget.SetName("Subtype", "Widget");
        childWidget.SetName("FT", "Tx");
        childWidget.SetString("T", "Email");
        childWidget.SetString("V", "alice.secret@example.com");
        childWidget["Rect"] = new PdfArray(new PdfReal(72), new PdfReal(620), new PdfReal(272), new PdfReal(642));
        childWidget["P"] = pageRef;
        var staleApStream = new PdfStream(new PdfDictionary(), Array.Empty<byte>());
        staleApStream.Dictionary.SetName("Type", "XObject");
        staleApStream.Dictionary.SetName("Subtype", "Form");
        staleApStream.SetUncompressedBytes(Encoding.Latin1.GetBytes("BT /F1 10 Tf (alice.secret@example.com) Tj ET"), compress: false);
        var childAp = new PdfDictionary();
        childAp["N"] = doc.AddObject(staleApStream);
        childWidget["AP"] = childAp;

        var parentGroup = new PdfDictionary();
        parentGroup.SetString("T", "Contact");
        parentGroup["Kids"] = new PdfArray(doc.AddObject(childWidget));
        fields.Add(doc.AddObject(parentGroup));

        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = [@"\b\d{3}-\d{2}-\d{4}\b", @"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}"],
            ScrubFormFields = true,
            ReplacementLabel = "[REDACTED]",
            ScrubMetadata = true
        });

        Assert.Equal(2, report.FormFieldsScrubbed);

        byte[] saved = doc.ToArray();
        AssertNoRawPiiInDocument(saved, "123-45-6789");
        AssertNoRawPiiInDocument(saved, "alice.secret@example.com");

        using var reopened = PdfDocument.Open(saved);
        var reopenedAcro = (PdfDictionary)reopened.Resolve(reopened.Catalog!["AcroForm"])!;
        var reopenedFields = (PdfArray)reopened.Resolve(reopenedAcro["Fields"])!;

        var reopenedSsn = (PdfDictionary)reopened.Resolve(reopenedFields[0])!;
        Assert.Equal("[REDACTED]", reopenedSsn.GetString("V"));
        Assert.Equal("Default [REDACTED]", reopenedSsn.GetString("DV"));
        Assert.Equal("Enter SSN like [REDACTED]", reopenedSsn.GetString("TU"));
        Assert.Null(reopenedSsn["AP"]); // Stale appearance stream cleared!

        var reopenedDept = (PdfDictionary)reopened.Resolve(reopenedFields[1])!;
        Assert.Equal("Engineering", reopenedDept.GetString("V"));
        Assert.NotNull(reopenedDept["AP"]); // Unrelated clean field appearance untouched!

        var reopenedParent = (PdfDictionary)reopened.Resolve(reopenedFields[2])!;
        var reopenedKids = (PdfArray)reopened.Resolve(reopenedParent["Kids"])!;
        var reopenedChild = (PdfDictionary)reopened.Resolve(reopenedKids[0])!;
        Assert.Equal("[REDACTED]", reopenedChild.GetString("V"));
        Assert.Null(reopenedChild["AP"]); // Stale child appearance stream cleared!
    }

    [Fact]
    public void ScrubOutlines_RecursivelyRedactsNestedBookmarkTitles()
    {
        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();

        var child1 = new PdfDictionary();
        child1.SetString("Title", "Section 1.1 - Patient SSN 123-45-6789");
        child1["Dest"] = new PdfArray(pageRef, new PdfName("Fit"));
        var child1Ref = doc.AddObject(child1);

        var child2 = new PdfDictionary();
        child2.SetString("Title", "Section 1.2 - Email bob.pii@example.com");
        child2["Dest"] = new PdfArray(pageRef, new PdfName("Fit"));
        var child2Ref = doc.AddObject(child2);

        child1["Next"] = child2Ref;
        child2["Prev"] = child1Ref;

        var top1 = new PdfDictionary();
        top1.SetString("Title", "Chapter 1: Public Overview");
        top1["Dest"] = new PdfArray(pageRef, new PdfName("Fit"));
        top1["First"] = child1Ref;
        top1["Last"] = child2Ref;
        top1.SetInt("Count", 2);
        var top1Ref = doc.AddObject(top1);

        child1["Parent"] = top1Ref;
        child2["Parent"] = top1Ref;

        var top2 = new PdfDictionary();
        top2.SetString("Title", "Chapter 2: Case 987-65-4321 Summary");
        top2["Dest"] = new PdfArray(pageRef, new PdfName("Fit"));
        var top2Ref = doc.AddObject(top2);

        top1["Next"] = top2Ref;
        top2["Prev"] = top1Ref;

        var outlinesRoot = new PdfDictionary();
        outlinesRoot.SetName("Type", "Outlines");
        outlinesRoot["First"] = top1Ref;
        outlinesRoot["Last"] = top2Ref;
        outlinesRoot.SetInt("Count", 4);
        var outlinesRef = doc.AddObject(outlinesRoot);

        top1["Parent"] = outlinesRef;
        top2["Parent"] = outlinesRef;
        doc.Catalog!["Outlines"] = outlinesRef;

        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            Patterns = [@"\b\d{3}-\d{2}-\d{4}\b", @"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}"],
            ScrubOutlines = true,
            ReplacementLabel = "[REDACTED]",
            ScrubMetadata = true
        });

        Assert.Equal(3, report.OutlinesScrubbed);

        byte[] saved = doc.ToArray();
        AssertNoRawPiiInDocument(saved, "123-45-6789");
        AssertNoRawPiiInDocument(saved, "bob.pii@example.com");
        AssertNoRawPiiInDocument(saved, "987-65-4321");

        using var reopened = PdfDocument.Open(saved);
        var titles = reopened.ListBookmarkTitles();
        Assert.Equal(
        [
            "Chapter 1: Public Overview",
            "  Section 1.1 - Patient SSN [REDACTED]",
            "  Section 1.2 - Email [REDACTED]",
            "Chapter 2: Case [REDACTED] Summary"
        ], titles);
    }

    [Fact]
    public void ScrubPagePieceInfo_RemovesPageLevelPieceInfo()
    {
        using var doc = PdfDocument.Create();
        var p0Ref = doc.AddBlankPage();
        var p1Ref = doc.AddBlankPage();
        var p0 = (PdfDictionary)doc.Resolve(p0Ref)!;
        var p1 = (PdfDictionary)doc.Resolve(p1Ref)!;

        var appData0 = new PdfDictionary();
        appData0.SetString("Private", "SECRET-PAGE0-APP-STATE");
        var piece0 = new PdfDictionary();
        piece0["Illustrator"] = appData0;
        p0["PieceInfo"] = doc.AddObject(piece0);

        var appData1 = new PdfDictionary();
        appData1.SetString("Private", "SECRET-PAGE1-APP-STATE");
        var piece1 = new PdfDictionary();
        piece1["InDesign"] = appData1;
        p1["PieceInfo"] = piece1;

        var catalogPiece = new PdfDictionary();
        catalogPiece.SetString("Private", "SECRET-CATALOG-PIECE");
        doc.Catalog!["PieceInfo"] = catalogPiece;

        // Default ScrubPagePieceInfo = false must leave page /PieceInfo intact
        var noopReport = PdfRedactor.Redact(doc, new RedactionOptions
        {
            ScrubMetadata = false,
            ScrubPagePieceInfo = false
        });
        Assert.Equal(0, noopReport.PagePieceInfosScrubbed);
        Assert.NotNull(p0["PieceInfo"]);
        Assert.NotNull(p1["PieceInfo"]);

        // Now scrub page /PieceInfo + Catalog metadata
        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            ScrubMetadata = true,
            ScrubPagePieceInfo = true
        });
        Assert.Equal(2, report.PagePieceInfosScrubbed);

        byte[] saved = doc.ToArray();
        AssertNoRawPiiInDocument(saved, "SECRET-PAGE0-APP-STATE");
        AssertNoRawPiiInDocument(saved, "SECRET-PAGE1-APP-STATE");
        AssertNoRawPiiInDocument(saved, "SECRET-CATALOG-PIECE");

        using var reopened = PdfDocument.Open(saved);
        var rp0 = (PdfDictionary)reopened.Resolve(reopened.GetPageRefs()[0])!;
        var rp1 = (PdfDictionary)reopened.Resolve(reopened.GetPageRefs()[1])!;
        Assert.Null(rp0["PieceInfo"]);
        Assert.Null(rp1["PieceInfo"]);
        Assert.Null(reopened.Catalog!["PieceInfo"]);
    }

    [Fact]
    public void ApplyRedactAnnotations_WithRectAndQuadPoints_ExcisesTextAndRemovesRedactAnnot()
    {
        using var doc = PdfDocument.Create();
        var pageRef = doc.AddBlankPage();
        var pageDict = (PdfDictionary)doc.Resolve(pageRef)!;

        // Courier 10pt -> exact 6pt per char:
        // Line 1 (y=700): "PublicA "=[72..120], "SECRET1"=[120..162], " PublicB"=[162..210]
        // Line 2 (y=670): "KeepX "=[72..108],   "HIDDEN2"=[108..150], " KeepY"=[150..186]
        // Line 3 (y=640): "KeepZ "=[72..108],   "HIDDEN3"=[108..150], " KeepW"=[150..186]
        string stream = """
            BT
            /F3 10 Tf
            72 700 Td (PublicA SECRET1 PublicB) Tj
            0 -30 Td (KeepX HIDDEN2 KeepY) Tj
            0 -30 Td (KeepZ HIDDEN3 KeepW) Tj
            ET
            """;
        doc.SetPageContentBytes(0, Encoding.Latin1.GetBytes(stream), compress: false);

        // /Redact annotation #1 using /Rect fallback and black /IC [0 0 0]
        var redactRectAnnot = new PdfDictionary();
        redactRectAnnot.SetName("Type", "Annot");
        redactRectAnnot.SetName("Subtype", "Redact");
        redactRectAnnot["Rect"] = new PdfArray(new PdfReal(120.5), new PdfReal(695), new PdfReal(161.5), new PdfReal(712));
        redactRectAnnot["IC"] = new PdfArray(new PdfReal(0), new PdfReal(0), new PdfReal(0));

        // /Redact annotation #2 using multi-quad /QuadPoints (2 quads = 16 numbers) and custom red /IC [0.8 0 0]
        var redactQuadAnnot = new PdfDictionary();
        redactQuadAnnot.SetName("Type", "Annot");
        redactQuadAnnot.SetName("Subtype", "Redact");
        redactQuadAnnot["Rect"] = new PdfArray(new PdfReal(108), new PdfReal(635), new PdfReal(150), new PdfReal(682));
        redactQuadAnnot["QuadPoints"] = new PdfArray(
            // Quad 1 covering HIDDEN2 on line 2
            new PdfReal(108.5), new PdfReal(682), new PdfReal(149.5), new PdfReal(682),
            new PdfReal(108.5), new PdfReal(665), new PdfReal(149.5), new PdfReal(665),
            // Quad 2 covering HIDDEN3 on line 3
            new PdfReal(108.5), new PdfReal(652), new PdfReal(149.5), new PdfReal(652),
            new PdfReal(108.5), new PdfReal(635), new PdfReal(149.5), new PdfReal(635));
        redactQuadAnnot["IC"] = new PdfArray(new PdfReal(0.8), new PdfReal(0), new PdfReal(0));

        // Non-redact annotation must remain untouched
        var textAnnot = new PdfDictionary();
        textAnnot.SetName("Type", "Annot");
        textAnnot.SetName("Subtype", "Text");
        textAnnot["Rect"] = new PdfArray(new PdfReal(400), new PdfReal(700), new PdfReal(420), new PdfReal(720));
        textAnnot.SetString("Contents", "Preserved Note");

        pageDict["Annots"] = new PdfArray(
            doc.AddObject(redactRectAnnot),
            doc.AddObject(redactQuadAnnot),
            doc.AddObject(textAnnot));

        var report = PdfRedactor.Redact(doc, new RedactionOptions
        {
            ApplyRedactAnnotations = true,
            ReplacementLabel = "",
            DrawBlackoutBar = true,
            ScrubMetadata = true
        });

        Assert.Equal(2, report.RedactAnnotationsApplied);
        Assert.Equal(3, report.RegionsExcised);
        Assert.Equal(3, report.TextRunsRemoved);
        Assert.Equal(3, report.SubRunsSplit);

        byte[] saved = doc.ToArray();
        AssertNoRawPiiInDocument(saved, "SECRET1");
        AssertNoRawPiiInDocument(saved, "HIDDEN2");
        AssertNoRawPiiInDocument(saved, "HIDDEN3");

        using var reopened = PdfDocument.Open(saved);
        string rawAfter = Encoding.Latin1.GetString(reopened.GetPageContentBytes(0));

        // Interior colors from /IC applied cleanly
        Assert.Contains("0 0 0 rg", rawAfter);
        Assert.Contains("0.8 0 0 rg", rawAfter);

        // Both /Redact annotations removed; /Text annotation preserved
        var rp0 = (PdfDictionary)reopened.Resolve(reopened.GetPageRefs()[0])!;
        var remainingAnnots = (PdfArray)reopened.Resolve(rp0["Annots"])!;
        Assert.Single(remainingAnnots.Items);
        var preserved = (PdfDictionary)reopened.Resolve(remainingAnnots[0])!;
        Assert.Equal("Text", preserved.GetName("Subtype"));
        Assert.Equal("Preserved Note", preserved.GetString("Contents"));

        // Surrounding text preserved; excised text completely gone
        string extracted = reopened.ExtractPageText(0);
        Assert.Contains("PublicA ", extracted);
        Assert.Contains(" PublicB", extracted);
        Assert.Contains("KeepX ", extracted);
        Assert.Contains(" KeepY", extracted);
        Assert.Contains("KeepZ ", extracted);
        Assert.Contains(" KeepW", extracted);
        Assert.DoesNotContain("SECRET1", extracted);
        Assert.DoesNotContain("HIDDEN2", extracted);
        Assert.DoesNotContain("HIDDEN3", extracted);

        // Fake-redaction audit reports zero vulnerabilities
        var audit = PdfRedactor.AuditFakeRedactions(reopened);
        Assert.False(audit.HasVulnerabilities);
        Assert.Empty(audit.Findings);
    }

    private static string AttachMappedType0Font(
        PdfDocument doc,
        PdfDictionary pageDict,
        string alias,
        string characters,
        double defaultWidth)
    {
        var resources = (PdfDictionary)doc.Resolve(pageDict["Resources"])!;
        var fonts = (PdfDictionary)doc.Resolve(resources["Font"])!;

        var cmapSb = new StringBuilder();
        cmapSb.AppendLine("/CIDInit /ProcSet findresource begin 12 dict begin begincmap");
        cmapSb.AppendLine("1 begincodespacerange <0000> <FFFF> endcodespacerange");
        cmapSb.AppendLine($"{characters.Length} beginbfchar");
        var hexSb = new StringBuilder();
        for (int i = 0; i < characters.Length; i++)
        {
            int cid = i + 1;
            cmapSb.AppendLine($"<{cid:X4}> <{(int)characters[i]:X4}>");
            hexSb.Append($"{cid:X4}");
        }
        cmapSb.AppendLine("endbfchar endcmap");

        var cidFont = new PdfDictionary();
        cidFont.SetName("Type", "Font");
        cidFont.SetName("Subtype", "CIDFontType2");
        cidFont.SetName("BaseFont", "ABCDEF+SubRunCID");
        cidFont.SetReal("DW", defaultWidth);
        var cidSystemInfo = new PdfDictionary();
        cidSystemInfo.SetString("Registry", "Adobe");
        cidSystemInfo.SetString("Ordering", "Identity");
        cidSystemInfo.SetInt("Supplement", 0);
        cidFont["CIDSystemInfo"] = cidSystemInfo;
        var cidFontRef = doc.AddObject(cidFont);

        var toUniStream = new PdfStream(new PdfDictionary(), Array.Empty<byte>());
        toUniStream.SetUncompressedBytes(Encoding.ASCII.GetBytes(cmapSb.ToString()), compress: false);
        var toUniRef = doc.AddObject(toUniStream);

        var type0 = new PdfDictionary();
        type0.SetName("Type", "Font");
        type0.SetName("Subtype", "Type0");
        type0.SetName("BaseFont", "ABCDEF+SubRunCID");
        type0.SetName("Encoding", "Identity-H");
        type0["DescendantFonts"] = new PdfArray(cidFontRef);
        type0["ToUnicode"] = toUniRef;

        fonts[alias] = doc.AddObject(type0);
        return hexSb.ToString();
    }

    private static void AssertNoRawPiiInDocument(byte[] pdfBytes, string forbiddenText)
    {
        string rawPdf = Encoding.Latin1.GetString(pdfBytes);
        Assert.DoesNotContain(forbiddenText, rawPdf, StringComparison.OrdinalIgnoreCase);

        using var doc = PdfDocument.Open(pdfBytes);
        foreach (var obj in doc.Objects.Values)
        {
            if (obj is PdfStream stm)
            {
                byte[] decoded = stm.GetDecodedBytes();
                string decodedText = Encoding.Latin1.GetString(decoded);
                Assert.DoesNotContain(forbiddenText, decodedText, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
