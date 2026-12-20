/**
 * Live SDK Code Generator for PdfX Studio.
 * Produces copy-ready C# (PdfX.Core / PdfX.Layout), JavaScript (@pdfx/wasm),
 * and CLI (pdfx) snippets populated with the user's current workbench settings.
 */

function escapeCsString(val) {
  return String(val ?? "")
    .replace(/\\/g, "\\\\")
    .replace(/"/g, '\\"')
    .replace(/\r/g, "\\r")
    .replace(/\n/g, "\\n");
}

function escapeJsString(val) {
  return String(val ?? "")
    .replace(/\\/g, "\\\\")
    .replace(/"/g, '\\"')
    .replace(/\r/g, "\\r")
    .replace(/\n/g, "\\n");
}

function escapeShellSingle(val) {
  return `'${String(val ?? "").replace(/'/g, "'\\''")}'`;
}

function safeFileName(name, fallback = "document.pdf") {
  const clean = String(name || fallback).trim();
  return clean || fallback;
}

function withSuffix(name, suffix) {
  const base = safeFileName(name);
  return base.replace(/\.pdf$/i, "") + suffix + ".pdf";
}

function fmtNum(n) {
  const v = Number(n);
  return Number.isFinite(v) ? Number(v.toFixed(2)) : 0;
}

function buildRedactSnippets(state) {
  const input = safeFileName(state.fileName, "document.pdf");
  const output = withSuffix(input, "-redacted");
  const patterns = (state.redact?.patterns || []).filter(Boolean);
  const regions = state.redact?.regions || [];
  const scrubMetadata = state.redact?.scrubMetadata ?? true;
  const scrubAnnotations = state.redact?.scrubAnnotations ?? true;
  const scrubFormFields = state.redact?.scrubFormFields ?? true;
  const scrubOutlines = state.redact?.scrubOutlines ?? true;
  const applyRedactAnnotations = state.redact?.applyRedactAnnotations ?? true;

  const csPatterns = patterns.length
    ? patterns.map((p) => `        @"${String(p).replace(/"/g, '""')}"`).join(",\n")
    : '        @"\\b\\d{3}-\\d{2}-\\d{4}\\b"';

  const csRegionsBlock = regions.length
    ? `\n    Regions =\n    {\n${regions
        .map(
          (r) =>
            `        new RedactionBox(${r.pageIndex}, ${fmtNum(r.x)}, ${fmtNum(r.y)}, ${fmtNum(r.width)}, ${fmtNum(r.height)})`
        )
        .join(",\n")}\n    },`
    : "";

  const csharp = `using PdfX.Core.Document;
using PdfX.Core.Redaction;

using var doc = PdfDocument.Open("${escapeCsString(input)}");

// 1. Audit for fake redactions (dark rectangles covering surviving text)
var audit = PdfRedactor.AuditFakeRedactions(doc);
Console.WriteLine($"Leaks found: {audit.Findings.Count}");

// 2. Permanently excise matching glyph sub-runs & staged regions
var report = PdfRedactor.Redact(doc, new RedactionOptions
{
    Patterns =
    {
${csPatterns}
    },${csRegionsBlock}
    ScrubMetadata = ${scrubMetadata},
    ScrubAnnotations = ${scrubAnnotations},
    ScrubFormFields = ${scrubFormFields},
    ScrubOutlines = ${scrubOutlines},
    ApplyRedactAnnotations = ${applyRedactAnnotations},
    DrawBlackoutBar = true,
    ReplacementLabel = "[REDACTED]"
});

File.WriteAllBytes("${escapeCsString(output)}", doc.ToArray());
Console.WriteLine($"Excised {report.TextRunsRemoved} runs ({report.SubRunsSplit} sub-runs split, {report.RegionsExcised} regions).");`;

  const jsPatterns = JSON.stringify(
    patterns.length ? patterns : ["\\b\\d{3}-\\d{2}-\\d{4}\\b"],
    null,
    2
  ).replace(/\n/g, "\n  ");

  const jsRegionsLine = regions.length
    ? `\n  regions: ${JSON.stringify(
        regions.map((r) => ({
          pageIndex: r.pageIndex,
          x: fmtNum(r.x),
          y: fmtNum(r.y),
          width: fmtNum(r.width),
          height: fmtNum(r.height),
        })),
        null,
        2
      ).replace(/\n/g, "\n  ")},`
    : "";

  const js = `import { PdfXClient } from "@pdfx/wasm";

const client = await PdfXClient.create();

// 1. Audit for fake redactions locally in WebAssembly
const audit = await client.auditFakeRedactions(pdfBytes);
console.log("Fake-redaction leaks:", audit.findings.length);

// 2. Excise text patterns${regions.length ? ` + ${regions.length} drawn region box(es)` : ""} and scrub surfaces
const result = await client.redact(pdfBytes, {
  patterns: ${jsPatterns},${jsRegionsLine}
  scrubMetadata: ${scrubMetadata},
  scrubAnnotations: ${scrubAnnotations},
  scrubFormFields: ${scrubFormFields},
  scrubOutlines: ${scrubOutlines},
  applyRedactAnnotations: ${applyRedactAnnotations},
  drawBlackoutBar: true,
  replacementLabel: "[REDACTED]",
});

console.log(\`Excised \${result.textRunsRemoved} runs (\${result.subRunsSplit} sub-runs split)\`);
// result.pdfBytes is a clean Uint8Array ready for download or preview`;

  const cliPats = (patterns.length ? patterns : ["\\b\\d{3}-\\d{2}-\\d{4}\\b"])
    .map(escapeShellSingle)
    .join(" ");

  const cliRegionNote = regions.length
    ? `\n# Note: Coordinate-based RedactionBox regions (${regions.length} staged) are supported\n# via PdfX.Core (C#) and @pdfx/wasm (JS) RedactionOptions.Regions.`
    : "";

  const cli = `# 1. Audit for fake redactions (dark rectangles painted over surviving text)
pdfx audit-redactions ${escapeShellSingle(input)} --root ./work

# 2. Permanently excise matching text runs from content streams
pdfx redact ${escapeShellSingle(input)} ${escapeShellSingle(output)} ${cliPats} --root ./work${cliRegionNote}`;

  return {
    title: "Redact & Audit",
    subtitle: regions.length
      ? `${patterns.length} pattern(s) + ${regions.length} drawn region box(es)`
      : `${patterns.length} regex pattern(s) · glyph-level excision`,
    csharp,
    js,
    cli,
  };
}

function buildOptimizeSnippets(state) {
  const input = safeFileName(state.fileName, "document.pdf");
  const output = withSuffix(input, "-optimized");
  const useObjectStreams = state.optimize?.useObjectStreams ?? true;
  const useXRefStream = state.optimize?.useXRefStream ?? true;

  const csharp = `using PdfX.Core.Document;
using PdfX.Core.IO;

using var doc = PdfDocument.Open("${escapeCsString(input)}");
byte[] optimized = doc.ToArray(new PdfSaveOptions
{
    UseObjectStreams = ${useObjectStreams},
    UseXRefStream = ${useXRefStream},
    GarbageCollectUnusedObjects = true,
    CompressStreams = true,
    Deterministic = true
});

File.WriteAllBytes("${escapeCsString(output)}", optimized);`;

  const js = `import { PdfXClient } from "@pdfx/wasm";

const client = await PdfXClient.create();
const res = await client.optimizePdf(pdfBytes, {
  useObjectStreams: ${useObjectStreams},
  useXRefStream: ${useXRefStream},
});

console.log(\`Saved \${res.savedBytes} bytes (\${res.savingsPercent}%)\`);
// res.pdfBytes contains the optimized PDF`;

  const flags = [
    useObjectStreams ? "--objstm" : "--no-objstm",
    useXRefStream ? "--xref-stream" : "--no-xref-stream",
  ].join(" ");

  const cli = `# Optimize with Flate object streams (/ObjStm), /XRef stream, and GC
pdfx optimize ${escapeShellSingle(input)} ${escapeShellSingle(output)} ${flags} --root ./work`;

  return {
    title: "Optimize (/ObjStm)",
    subtitle: `ObjStm: ${useObjectStreams ? "on" : "off"} · XRef stream: ${useXRefStream ? "on" : "off"}`,
    csharp,
    js,
    cli,
  };
}

function buildVaultSnippets(state) {
  const input = safeFileName(state.fileName, "document.pdf");
  const encrypted = withSuffix(input, "-aes256");
  const unlocked = withSuffix(input, "-unlocked");
  const userPwd = state.vault?.userPassword || "pdfx-vault-256";
  const ownerPwd = state.vault?.ownerPassword || "";
  const encryptMetadata = state.vault?.encryptMetadata ?? true;

  const csharp = `using PdfX.Core.Document;
using PdfX.Core.IO;
using PdfX.Core.Security;

// 1. Encrypt to ISO 32000-2 AES-256 (V=5, R=6)
using (var doc = PdfDocument.Open("${escapeCsString(input)}"))
{
    PdfSecurityHandler.EncryptDocumentAes256(
        doc,
        userPassword: "${escapeCsString(userPwd)}",
        ownerPassword: "${escapeCsString(ownerPwd)}",
        encryptMetadata: ${encryptMetadata});
    File.WriteAllBytes("${escapeCsString(encrypted)}", doc.ToArray(new PdfSaveOptions { Version = doc.Version }));
}

// 2. Unlock an encrypted PDF (RC4, AES-128, AES-256 R5 & R6)
using (var locked = PdfDocument.Open("${escapeCsString(encrypted)}"))
{
    if (!PdfSecurityHandler.TryUnlock(locked, "${escapeCsString(userPwd)}"))
        throw new UnauthorizedAccessException("Incorrect PDF password.");
    File.WriteAllBytes("${escapeCsString(unlocked)}", locked.ToArray());
}`;

  const js = `import { PdfXClient } from "@pdfx/wasm";

const client = await PdfXClient.create();

// 1. Encrypt to AES-256 R6 locally in the browser
const enc = await client.encryptAes256(pdfBytes, {
  userPassword: "${escapeJsString(userPwd)}",
  ownerPassword: "${escapeJsString(ownerPwd)}",
  encryptMetadata: ${encryptMetadata},
});
console.log("Cipher:", enc.security.cipherName);

// 2. Unlock back in-browser
const unlocked = await client.unlockPdf(enc.pdfBytes, "${escapeJsString(userPwd)}");
console.log("Unlocked pages:", unlocked.pageCount);`;

  const metaFlag = encryptMetadata ? "" : " --no-encrypt-metadata";
  const ownerFlag = ownerPwd ? " --owner-pass-env PDFX_OWNER_PASS" : "";
  const cli = `# 1. Encrypt to AES-256 R6 (passwords passed via environment variables)
export PDFX_USER_PASS=${escapeShellSingle(userPwd)}${ownerPwd ? `\nexport PDFX_OWNER_PASS=${escapeShellSingle(ownerPwd)}` : ""}
pdfx encrypt ${escapeShellSingle(input)} ${escapeShellSingle(encrypted)} \\
  --algorithm aes256 --user-pass-env PDFX_USER_PASS${ownerFlag}${metaFlag} --root ./work

# 2. Unlock encrypted PDF
pdfx unlock ${escapeShellSingle(encrypted)} ${escapeShellSingle(unlocked)} \\
  --password-env PDFX_USER_PASS --root ./work`;

  return {
    title: "AES-256 R6 Vault",
    subtitle: `ISO 32000-2 V=5 R=6 · EncryptMetadata=${encryptMetadata}`,
    csharp,
    js,
    cli,
  };
}

function buildSignSnippets(state) {
  const input = safeFileName(state.fileName, "document.pdf");
  const signed = withSuffix(input, "-signed");
  const signerName = state.sign?.signerName || "Lead Architect";
  const reason = state.sign?.reason || "Approved release";

  const csharp = `using PdfX.Core.Document;
using PdfX.Core.Security;

// 1. Inspect signatures, /ByteRange coverage & PAdES /DSS LTV store
byte[] rawBytes = File.ReadAllBytes("${escapeCsString(input)}");
var report = PdfSignatureVerifier.Verify(rawBytes);
Console.WriteLine($"Signatures: {report.TotalSignatures}, /DSS present: {report.Dss?.HasDss}");

// 2. Prepare external /ByteRange digest (incremental save)
using var doc = PdfDocument.Open(rawBytes);
var pkg = PdfExternalSignature.PrepareForExternalSigning(doc, new PdfSignaturePrepareOptions
{
    SignerName = "${escapeCsString(signerName)}",
    Reason = "${escapeCsString(reason)}",
    Location = "Client-Side Zero-Upload Worker",
    Incremental = true
});
Console.WriteLine($"SHA-256 Digest: {pkg.Sha256DigestHex}");
// Embed detached CMS/PKCS#7 bytes from HSM/KMS:
// byte[] signedPdf = PdfExternalSignature.EmbedDetachedCmsSignature(pkg.PreparedPdfBytes, derCmsBytes);`;

  const js = `import { PdfXClient } from "@pdfx/wasm";

const client = await PdfXClient.create();

// 1. Inspect signatures & /DSS LTV store in WebAssembly
const report = await client.inspectSignaturesAndDss(pdfBytes);
console.log("Signatures:", report.totalSignatures, "DSS:", report.dss);

// 2. Prepare external /ByteRange signature digest
const prepared = await client.prepareExternalSign(
  pdfBytes,
  "${escapeJsString(signerName)}",
  "${escapeJsString(reason)}",
  "Browser Wasm Worker"
);
console.log("ByteRange:", prepared.byteRange, "SHA-256:", prepared.sha256DigestHex);`;

  const cli = `# 1. Inspect signatures & /DSS store
pdfx verify-signatures ${escapeShellSingle(input)} --root ./work

# 2. Sign locally with a PFX certificate (password from environment variable)
pdfx sign ${escapeShellSingle(input)} ${escapeShellSingle(signed)} \\
  --pfx cert.pfx --password-env PFX_PASS \\
  --signer ${escapeShellSingle(signerName)} \\
  --reason ${escapeShellSingle(reason)} --root ./work`;

  return {
    title: "Signatures & PAdES /DSS",
    subtitle: `Signer: ${signerName}`,
    csharp,
    js,
    cli,
  };
}

function buildComplianceSnippets(state) {
  const input = safeFileName(state.fileName, "document.pdf");
  const output = withSuffix(input, "-pdfa2b");
  const title = state.compliance?.title?.trim() || "";
  const author = state.compliance?.author?.trim() || "";

  const csOptLines = [];
  if (title) csOptLines.push(`    Title = "${escapeCsString(title)}"`);
  if (author) csOptLines.push(`    Author = "${escapeCsString(author)}"`);
  const csOpts = csOptLines.length
    ? `new PdfA2bOptions\n{\n${csOptLines.join(",\n")}\n}`
    : "new PdfA2bOptions()";

  const csharp = `using PdfX.Core.Document;
using PdfX.Core.Security;

using var doc = PdfDocument.Open("${escapeCsString(input)}");

// 1. Validate PDF/A-2b (ISO 19005-2) & PDF/UA-1 (ISO 14289-1)
var pdfA = PdfA2bValidator.Validate(doc);
var pdfUa = PdfUa1Validator.Validate(doc);
Console.WriteLine($"PDF/A-2b: {pdfA.IsCompliant} ({pdfA.Violations.Count} findings)");
Console.WriteLine($"PDF/UA-1: {pdfUa.IsCompliant} ({pdfUa.Violations.Count} findings)");

// 2. Apply PDF/A-2b profile (sRGB ICC OutputIntent + synchronized XMP & /Info)
PdfA2bProfile.Apply(doc, ${csOpts});
byte[] archivalBytes = doc.ToArray();
File.WriteAllBytes("${escapeCsString(output)}", archivalBytes);`;

  const jsOptsObj = {};
  if (title) jsOptsObj.title = title;
  if (author) jsOptsObj.author = author;
  const jsOptsStr = Object.keys(jsOptsObj).length ? JSON.stringify(jsOptsObj, null, 2) : "{}";

  const js = `import { PdfXClient } from "@pdfx/wasm";

const client = await PdfXClient.create();

// 1. Validate PDF/A-2b & PDF/UA-1 locally in WebAssembly
const compliance = await client.validateCompliance(pdfBytes);
console.log("PDF/A-2b compliant:", compliance.pdfA2b.isCompliant, "errors:", compliance.pdfA2b.errorCount);
console.log("PDF/UA-1 compliant:", compliance.pdfUa1.isCompliant, "errors:", compliance.pdfUa1.errorCount);

// 2. Apply PDF/A-2b profile (sRGB ICC v2 + XMP metadata)
const applied = await client.applyPdfA2b(pdfBytes, ${jsOptsStr});
console.log("Post-apply PDF/A-2b compliant:", applied.validation.isCompliant);
// applied.pdfBytes contains the archival PDF`;

  const cli = `# Inspect structural metadata & font embedding status via CLI
pdfx inspect ${escapeShellSingle(input)} --root ./work

# Tip: For automated PDF/A-2b profile stamping & PDF/UA-1 validation,
# use PdfA2bProfile.Apply() / PdfA2bValidator / PdfUa1Validator in PdfX.Core
# or client.validateCompliance() / client.applyPdfA2b() in @pdfx/wasm.`;

  return {
    title: "Compliance (PDF/A-2b & PDF/UA-1)",
    subtitle: "ISO 19005-2 archival & ISO 14289-1 accessibility checks",
    csharp,
    js,
    cli,
  };
}

function buildInspectSnippets(state) {
  const input = safeFileName(state.fileName, "document.pdf");

  const csharp = `using PdfX.Core.Document;
using PdfX.Core.Fonts;
using PdfX.Core.Forms;
using PdfX.Core.Security;

using var doc = PdfDocument.Open("${escapeCsString(input)}");
var metadata = doc.GetMetadata();
var security = PdfSecurityHandler.InspectSecurity(doc);
var fonts = PdfFontAuditor.AuditFonts(doc);
var fields = PdfAcroForm.ListFields(doc);

Console.WriteLine($"PDF {doc.Version} · {doc.PageCount} pages · Cipher: {security.CipherName}");
Console.WriteLine($"Fonts: {fonts.Count}, Bookmarks: {doc.ListBookmarkTitles().Count}, Forms: {fields.Count}");`;

  const js = `import { PdfXClient } from "@pdfx/wasm";

const client = await PdfXClient.create();
const info = await client.inspect(pdfBytes);

console.log(\`PDF \${info.version} · \${info.pageCount} page(s) · \${info.objectCount} objects\`);
console.log("Security:", info.security.cipherName);
console.log("Fonts:", info.fonts.map(f => \`\${f.baseFont} (\${f.status})\`));`;

  const cli = `# Structural inspection (version, pages, security, fonts, bookmarks, forms)
pdfx inspect ${escapeShellSingle(input)} --root ./work`;

  return {
    title: "Inspect",
    subtitle: "Security, fonts, bookmarks, layers, attachments & AcroForms",
    csharp,
    js,
    cli,
  };
}

function buildLayoutSnippets(state) {
  const title = state.layout?.title || "Compiled Document";
  const blockCount = state.layout?.blockCount ?? 0;

  const csharp = `using PdfX.Layout.Engine;

// Compile a declarative DocumentSpec JSON (${blockCount} block(s): "${escapeCsString(title)}")
string specJson = File.ReadAllText("spec.json");
using var doc = LayoutEngine.RenderJson(specJson);
File.WriteAllBytes("composed.pdf", doc.ToArray());`;

  const js = `import { PdfXClient } from "@pdfx/wasm";

const client = await PdfXClient.create();
const spec = {
  title: "${escapeJsString(title)}",
  headerText: "ZERO-UPLOAD COMPOSED",
  footerText: "Page {{page}} of {{pages}}",
  blocks: [
    { type: "heading", text: "${escapeJsString(title)}" },
    // ... ${blockCount} block(s) from the Layout JSON editor
  ],
};

const pdfBytes = await client.renderLayout(spec);`;

  const cli = `# Compile a declarative DocumentSpec JSON into a multi-page PDF
pdfx compose spec.json composed.pdf --root ./work`;

  return {
    title: "Declarative Layout",
    subtitle: `"${title}" (${blockCount} block(s))`,
    csharp,
    js,
    cli,
  };
}

function buildMergeSnippets(state) {
  const input = safeFileName(state.fileName, "document.pdf");
  const output = withSuffix(input, "-organized");
  const plan = state.merge?.plan || [];
  const bookmarks = state.merge?.bookmarks ?? true;
  const forms = state.merge?.forms ?? true;
  const layers = state.merge?.layers ?? true;
  const attachments = state.merge?.attachments ?? true;

  const samplePlan = plan.length
    ? plan
    : [
        { pageIndex: 0, rotateDegrees: 0 },
      ];

  const indicesStr = samplePlan.map((p) => p.pageIndex).join(", ");
  const hasRotations = samplePlan.some((p) => (p.rotateDegrees || 0) !== 0);

  const csharp = `using PdfX.Core.Document;

// 1. Reorder, duplicate, remove & rotate pages visually
using var src = PdfDocument.Open("${escapeCsString(input)}");
int[] indices = [${indicesStr}];
using var organized = PdfPageOperations.ExtractPages(src, indices);
${hasRotations ? `// Apply per-page rotation deltas from your visual organizer plan\n${samplePlan
    .map((p, idx) =>
      p.rotateDegrees
        ? `PdfPageOperations.RotatePage(organized, ${idx}, ${p.rotateDegrees});`
        : null
    )
    .filter(Boolean)
    .join("\n")}\n` : ""}File.WriteAllBytes("${escapeCsString(output)}", organized.ToArray());

// 2. Lossless multi-file merge (preserving bookmarks, forms, layers, attachments)
using var merged = PdfPageOperations.Merge([docA, docB], new MergeOptions
{
    CreateDocumentBookmarks = ${bookmarks},
    PreserveSourceBookmarks = ${bookmarks},
    PreserveAcroForms = ${forms},
    PreserveLayers = ${layers},
    PreserveAttachments = ${attachments}
});`;

  const js = `import { PdfXClient } from "@pdfx/wasm";

const client = await PdfXClient.create();

// 1. Apply visual page organizer plan (reorder / duplicate / delete / per-page rotate)
const organizedBytes = await client.organizePages(pdfBytes, ${JSON.stringify(samplePlan, null, 2)});

// 2. Lossless multi-file merge
const mergedBytes = await client.merge([pdfA, pdfB], {
  createDocumentBookmarks: ${bookmarks},
  preserveSourceBookmarks: ${bookmarks},
  preserveAcroForms: ${forms},
  preserveLayers: ${layers},
  preserveAttachments: ${attachments},
});`;

  const cli = `# Batch lossless merge or page operations via --script
cat <<'EOF' > batch.json
{
  "steps": [
    {
      "tool": "pdf_merge",
      "args": {
        "inputs": ["first.pdf", "second.pdf"],
        "output": "merged.pdf",
        "preserveAcroForms": ${forms},
        "preserveLayers": ${layers}
      }
    }
  ]
}
EOF
pdfx --script batch.json --root ./work`;

  return {
    title: "Merge & Organize",
    subtitle: `${samplePlan.length} page(s) in current visual plan`,
    csharp,
    js,
    cli,
  };
}

function buildStampSnippets(state) {
  const input = safeFileName(state.fileName, "document.pdf");
  const output = withSuffix(input, "-stamped");
  const watermark = state.stamp?.watermarkText ?? "CONFIDENTIAL";
  const header = state.stamp?.headerText ?? "";
  const batesPrefix = state.stamp?.batesPrefix ?? "DISC-";
  const batesStart = state.stamp?.batesStart ?? 1001;
  const incremental = state.stamp?.incremental ?? true;

  const csharp = `using PdfX.Core.Document;
using PdfX.Core.IO;

using var doc = PdfDocument.Open("${escapeCsString(input)}");
PdfPageOperations.ApplyStamp(doc, new StampOptions
{
    WatermarkText = "${escapeCsString(watermark)}",
    HeaderText = "${escapeCsString(header)}",
    BatesPrefix = "${escapeCsString(batesPrefix)}",
    BatesStart = ${batesStart},
    AngleDegrees = 35,
    FontSize = 44
});

var save = doc.SaveDetailed(new PdfSaveOptions { Incremental = ${incremental} });
File.WriteAllBytes("${escapeCsString(output)}", save.Bytes);
Console.WriteLine($"Incremental: {save.UsedIncrementalSave}, preserved {save.PreservedOriginalBytes} original bytes.");`;

  const js = `import { PdfXClient } from "@pdfx/wasm";

const client = await PdfXClient.create();
const res = await client.stampDetailed(pdfBytes, {
  watermarkText: "${escapeJsString(watermark)}",
  headerText: "${escapeJsString(header)}",
  batesPrefix: "${escapeJsString(batesPrefix)}",
  batesStart: ${batesStart},
  angleDegrees: 35,
  fontSize: 44,
  incremental: ${incremental},
});

console.log(\`Incremental save: \${res.usedIncrementalSave} (+\${res.appendedBytes} B)\`);`;

  const wmFlag = watermark ? ` --watermark ${escapeShellSingle(watermark)}` : "";
  const batesFlag = batesPrefix ? ` --bates ${escapeShellSingle(batesPrefix)}` : "";
  const incFlag = incremental ? "" : " --full-rewrite";
  const cli = `# Apply watermark & Bates numbering${incremental ? " (byte-preserving incremental save)" : " (full rewrite)"}
pdfx stamp ${escapeShellSingle(input)} ${escapeShellSingle(output)}${wmFlag}${batesFlag}${incFlag} --root ./work`;

  return {
    title: "Stamp & Bates",
    subtitle: `${incremental ? "Incremental save" : "Full rewrite"} · Bates ${batesPrefix || "(none)"}`,
    csharp,
    js,
    cli,
  };
}

function buildFormsSnippets(state) {
  const input = safeFileName(state.fileName, "form.pdf");
  const flatten = state.forms?.flatten ?? true;
  const output = withSuffix(input, flatten ? "-flattened" : "-filled");
  const values = state.forms?.values && Object.keys(state.forms.values).length
    ? state.forms.values
    : { ApplicantName: "Jordan Vance", Department: "Architecture" };

  const csDict = Object.entries(values)
    .map(([k, v]) => `    ["${escapeCsString(k)}"] = "${escapeCsString(v)}"`)
    .join(",\n");

  const csharp = `using PdfX.Core.Document;
using PdfX.Core.Forms;

using var doc = PdfDocument.Open("${escapeCsString(input)}");
var fields = PdfAcroForm.ListFields(doc);

var values = new Dictionary<string, string>
{
${csDict}
};

PdfAcroForm.FillFields(doc, values, flatten: ${flatten});
File.WriteAllBytes("${escapeCsString(output)}", doc.ToArray());`;

  const js = `import { PdfXClient } from "@pdfx/wasm";

const client = await PdfXClient.create();
const filledBytes = await client.fillForms(
  pdfBytes,
  ${JSON.stringify(values, null, 2)},
  ${flatten} // flatten into static page content
);`;

  const cli = `# Inspect AcroForm field names first
pdfx inspect ${escapeShellSingle(input)} --root ./work

# Fill & ${flatten ? "flatten" : "save"} fields via --script batch runner
cat <<'EOF' > fill.json
{
  "steps": [
    {
      "tool": "pdf_fill_forms",
      "args": {
        "input": "${escapeJsString(input)}",
        "output": "${escapeJsString(output)}",
        "values": ${JSON.stringify(values)},
        "flatten": ${flatten}
      }
    }
  ]
}
EOF
pdfx --script fill.json --root ./work`;

  return {
    title: "AcroForm Fill & Flatten",
    subtitle: `${Object.keys(values).length} field(s) · flatten=${flatten}`,
    csharp,
    js,
    cli,
  };
}

/**
 * Generates live C#, JavaScript (@pdfx/wasm), and CLI (pdfx) snippets for the active tab.
 * @param {string} tabId
 * @param {object} state
 * @returns {{ title: string, subtitle: string, csharp: string, js: string, cli: string }}
 */
export function generateCodeSnippets(tabId, state = {}) {
  switch (tabId) {
    case "redact":
      return buildRedactSnippets(state);
    case "optimize":
      return buildOptimizeSnippets(state);
    case "vault":
      return buildVaultSnippets(state);
    case "sign":
      return buildSignSnippets(state);
    case "compliance":
      return buildComplianceSnippets(state);
    case "inspect":
      return buildInspectSnippets(state);
    case "layout":
      return buildLayoutSnippets(state);
    case "merge":
      return buildMergeSnippets(state);
    case "stamp":
      return buildStampSnippets(state);
    case "forms":
      return buildFormsSnippets(state);
    default:
      return buildInspectSnippets(state);
  }
}
