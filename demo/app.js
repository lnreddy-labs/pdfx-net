import { PdfXBridge } from "./engine/pdfx-bridge.js";

const bridge = new PdfXBridge();
let activePdfBytes = null;
let activeFileName = "document.pdf";
let activeBlobUrl = null;
let discoveredFields = [];
let lastOptimizedBytes = null;
let lastOptimizedName = "document-optimized.pdf";
let lastVaultEncryptedBytes = null;
let lastVaultEncryptedName = "document-aes256.pdf";
let lastVaultUnlockedBytes = null;
let lastVaultUnlockedName = "document-unlocked.pdf";

function escapeHtml(str) {
  return String(str ?? "")
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;");
}

function formatBytes(n) {
  if (n < 1024) return `${n} B`;
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
  return `${(n / (1024 * 1024)).toFixed(2)} MB`;
}

function triggerDownload(bytes, fileName) {
  if (!bytes) return;
  const url = URL.createObjectURL(new Blob([bytes], { type: "application/pdf" }));
  const a = document.createElement("a");
  a.href = url;
  a.download = fileName;
  a.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

// Named Undo / Redo History (survives downloads/saves)
const historyStack = [];
let historyIndex = -1;

const TEMPLATES = {
  invoice: {
    title: "INV-2026-1042 — Cloud Architecture Services",
    author: "PdfX Studio",
    headerText: "PDFX ENTERPRISE BILLING  |  ZERO-UPLOAD GENERATED",
    footerText: "Generated locally in browser  •  Page {{page}} of {{pages}}",
    accentHex: "#2563EB",
    blocks: [
      { type: "heading", text: "INVOICE #INV-2026-1042" },
      { type: "callout", text: "Zero-Upload Guarantee: Compiled deterministically inside a local Web Worker without contacting any backend." },
      {
        type: "keyvalues",
        items: [
          { key: "Billed To", value: "Acme Global Financial Corp." },
          { key: "Invoice Date", value: "December 15, 2026" },
          { key: "Payment Terms", value: "Net 30 Days" },
          { key: "Contract Reference", value: "MSA-2026-NETWASM" },
        ],
      },
      { type: "divider" },
      {
        type: "table",
        columns: ["SKU", "Deliverable Description", "Qty", "Unit Price", "Total"],
        columnWeights: [1.0, 2.8, 0.6, 1.0, 1.0],
        repeatHeaderOnPageBreak: true,
        rows: [
          ["PX-CORE", "PdfX.Core Binary Parser + Incremental Save License", "1", "$2,400.00", "$2,400.00"],
          ["PX-AUDIT", "True PII Redactor + Fake-Redaction Security Auditor", "1", "$1,800.00", "$1,800.00"],
          ["PX-LAYOUT", "Declarative Multi-Page Layout Engine (NuGet + npm)", "1", "$1,200.00", "$1,200.00"],
          ["PX-CLI", "NativeAOT CLI + --compact Sandboxed MCP Server", "1", "$950.00", "$950.00"],
          ["", "TOTAL DUE (USD)", "", "", "$6,350.00"],
        ],
      },
    ],
  },
  sla: {
    title: "Multi-Page Enterprise SLA Audit",
    author: "Platform Engineering",
    headerText: "QUARTERLY DOCUMENT PIPELINE AUDIT — CONFIDENTIAL",
    footerText: "PdfX Auto-Paginating Table Demo  |  Page {{page}} of {{pages}}",
    accentHex: "#0F766E",
    blocks: [
      { type: "heading", text: "Document Processing Pipeline SLA Report" },
      { type: "paragraph", text: "Demonstrates automatic multi-page flow and repeating table headers across 40 line items compiled in milliseconds." },
      {
        type: "table",
        columns: ["Batch ID", "Workflow Stage", "Files", "P95 Latency", "SLA Status"],
        columnWeights: [1.1, 2.5, 0.7, 1.0, 0.9],
        repeatHeaderOnPageBreak: true,
        rows: Array.from({ length: 40 }, (_, i) => [
          `BATCH-${String(i + 1).padStart(3, "0")}`,
          i % 2 === 0 ? "NAS -> S3 -> Textract IDP -> X9 Settlement" : "Zero-Upload Client Redaction & Archival",
          String(120 + i * 7),
          `${18 + (i % 9) * 3} ms`,
          "PASS (99.98%)",
        ]),
      },
    ],
  },
  pii: {
    title: "Confidential HR Verification Packet",
    author: "HR Operations (Internal Only)",
    headerText: "RESTRICTED — CONTAINS PII",
    footerText: "Page {{page}} of {{pages}}",
    accentHex: "#B91C1C",
    blocks: [
      { type: "heading", text: "Employee Background & Payroll Verification" },
      { type: "callout", text: "Run the True PII Redactor to permanently excise the SSN, email, credit card, and PAN values below from the PDF byte stream." },
      { type: "paragraph", text: "Employee Name: Jordan Vance (Public Directory Record)" },
      { type: "paragraph", text: "Taxpayer SSN: 123-45-6789" },
      { type: "paragraph", text: "Corporate Email: jordan.vance@confidential-corp.com" },
      { type: "paragraph", text: "Corporate Card Reference: 4532-8910-2234-9901" },
      { type: "paragraph", text: "Indian PAN Identifier: ABCDE1234F" },
      { type: "paragraph", text: "Department Clearance: Engineering Architecture (Public Non-PII Line)" },
    ],
  },
};

const $ = (id) => document.getElementById(id);

function updateUndoButtons() {
  const undoBtn = $("btnUndo");
  const redoBtn = $("btnRedo");
  undoBtn.disabled = historyIndex <= 0;
  redoBtn.disabled = historyIndex >= historyStack.length - 1;
  undoBtn.textContent = "↶ Undo";
  redoBtn.textContent = "↷ Redo";
  undoBtn.title = historyIndex > 0 ? `Undo: ${historyStack[historyIndex].label}` : "Nothing to undo";
  redoBtn.title = historyIndex < historyStack.length - 1 ? `Redo: ${historyStack[historyIndex + 1].label}` : "Nothing to redo";
}

function renderActivePdf(bytes, fileName) {
  activePdfBytes = bytes;
  activeFileName = fileName;
  $("activeFileName").textContent = fileName;
  $("activeFileMeta").textContent = `${(bytes.length / 1024).toFixed(1)} KB`;
  $("btnDownloadActive").disabled = false;
  $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;

  if (activeBlobUrl) URL.revokeObjectURL(activeBlobUrl);
  const blob = new Blob([bytes], { type: "application/pdf" });
  activeBlobUrl = URL.createObjectURL(blob);
  const frame = $("pdfPreviewFrame");
  frame.src = activeBlobUrl;
  frame.style.display = "block";
  $("previewEmpty").style.display = "none";
  $("previewStats").textContent = `${fileName} (${(bytes.length / 1024).toFixed(1)} KB)`;
}

function commitPdfChange(bytes, fileName, actionLabel) {
  // Trim redo branch
  historyStack.splice(historyIndex + 1);
  historyStack.push({ bytes, fileName, label: actionLabel });
  if (historyStack.length > 20) historyStack.shift();
  historyIndex = historyStack.length - 1;
  renderActivePdf(bytes, fileName);
  updateUndoButtons();
}

function parsePageRanges(str, maxPages) {
  if (!str.trim()) return [];
  const out = [];
  for (const part of str.split(",")) {
    const p = part.trim();
    if (p.includes("-")) {
      const [a, b] = p.split("-").map(x => parseInt(x.trim(), 10));
      if (!isNaN(a) && !isNaN(b)) {
        for (let i = Math.min(a, b); i <= Math.max(a, b); i++)
          if (i >= 1 && i <= maxPages) out.push(i - 1);
      }
    } else {
      const n = parseInt(p, 10);
      if (!isNaN(n) && n >= 1 && n <= maxPages) out.push(n - 1);
    }
  }
  return out;
}

function switchTab(tabId) {
  document.querySelectorAll(".nav-btn").forEach(b => b.classList.toggle("active", b.dataset.tab === tabId));
  document.querySelectorAll(".tab-pane").forEach(p => p.classList.toggle("active", p.id === `tab-${tabId}`));
}

async function runFakeRedactionAudit() {
  if (!activePdfBytes) return;
  const audit = await bridge.auditFakeRedactions(activePdfBytes);
  $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
  const box = $("auditReportBox");
  box.classList.remove("hidden", "alert-danger", "alert-ok");

  if (audit.hasVulnerabilities) {
    box.classList.add("alert-danger");
    box.textContent = [
      `🚨 FAKE REDACTION VULNERABILITY DETECTED (${audit.findings.length} leaks across ${audit.darkRectanglesInspected} black boxes)`,
      "Text below is visually hidden under opaque black rectangles, but STILL EXTRACTABLE from the PDF byte stream:",
      "",
      ...audit.findings.map((f, i) => `  ${i + 1}. [Page ${f.pageIndex + 1}] LEAKED: "${f.leakedText}"`),
    ].join("\n");
  } else {
    box.classList.add("alert-ok");
    box.textContent = `✅ PASS: 0 fake-redaction leaks detected across ${audit.pagesScanned} page(s) (${audit.darkRectanglesInspected} dark rectangles inspected).`;
  }
}

async function runInspect() {
  if (!activePdfBytes) return;
  const info = await bridge.inspect(activePdfBytes);
  $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
  $("inspectOutput").textContent = JSON.stringify(info, null, 2);

  const sec = info.security || {};
  const fonts = info.fonts || [];
  const cards = $("inspectVisualCards");
  cards.innerHTML = `
    <div class="audit-card">
      <h4>Document &amp; Save Integrity</h4>
      <ul>
        <li>PDF Version: <strong>${info.version}</strong> (${info.pageCount} page(s), ${info.objectCount} objs)</li>
        <li>Incremental Save Ready: <strong>${info.canIncrementalSave ? "Yes (/Prev XRef)" : "Full Rewrite"}</strong></li>
        <li>Title: <strong>${info.metadata?.title || "(none)"}</strong></li>
        <li>Author: <strong>${info.metadata?.author || "(scrubbed/none)"}</strong></li>
      </ul>
    </div>
    <div class="audit-card">
      <h4>Security &amp; Permissions</h4>
      <ul>
        <li>Cipher: <strong>${sec.cipherName || "Unencrypted"}</strong></li>
        <li>Encrypted: <strong>${sec.isEncrypted ? `Yes (V=${sec.version}, R=${sec.revision})` : "No"}</strong></li>
        <li>Print / Copy / Forms: <strong>${sec.permissions?.canPrint ? "Y" : "N"} / ${sec.permissions?.canCopy ? "Y" : "N"} / ${sec.permissions?.canFillForms ? "Y" : "N"}</strong></li>
      </ul>
    </div>
    <div class="audit-card">
      <h4>Font-Embedding Audit (${fonts.length})</h4>
      <ul>
        ${fonts.length ? fonts.map(fn => `<li><strong>${fn.baseFont}</strong> — ${fn.status}</li>`).join("") : "<li>No fonts referenced</li>"}
      </ul>
    </div>
    <div class="audit-card">
      <h4>Preserved Structures</h4>
      <ul>
        <li>Bookmarks: <strong>${(info.bookmarks || []).length}</strong> ${info.bookmarks?.length ? `(${info.bookmarks.slice(0, 3).join(", ")})` : ""}</li>
        <li>OCG Layers: <strong>${(info.layers || []).length}</strong> ${info.layers?.length ? `(${info.layers.join(", ")})` : ""}</li>
        <li>Attachments: <strong>${(info.attachments || []).length}</strong> ${info.attachments?.length ? `(${info.attachments.join(", ")})` : ""}</li>
        <li>AcroForm Fields: <strong>${(info.formFields || []).length}</strong></li>
      </ul>
    </div>
  `;
}

async function loadFakeLeakSpecimen() {
  const bytes = await bridge.generateFakeRedactedSample();
  commitPdfChange(bytes, "fake-redacted-leak.pdf", "Load Leak Specimen");
  switchTab("redact");
  await runFakeRedactionAudit();
}

async function loadMidSentencePiiSpecimen() {
  const bytes = await bridge.generateMidSentencePiiSample();
  commitPdfChange(bytes, "mid-sentence-pii.pdf", "Load Mid-Sentence PII");
  switchTab("redact");
}

async function loadSignedDssSpecimen() {
  const bytes = await bridge.generateSignedDssSample();
  commitPdfChange(bytes, "signed-pades-dss.pdf", "Load Signed + DSS Sample");
  switchTab("sign");
  await runSignatureInspection();
}

async function runOptimize() {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const useObjectStreams = $("chkOptObjStm").checked;
  const useXRefStream = $("chkOptXRefStm").checked;
  const res = await bridge.optimizePdf(activePdfBytes, { useObjectStreams, useXRefStream });
  $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;

  const outName = activeFileName.replace(/\.pdf$/i, "") + "-optimized.pdf";
  lastOptimizedBytes = res.pdfBytes;
  lastOptimizedName = outName;
  commitPdfChange(res.pdfBytes, outName, "Optimize (/ObjStm)");

  const panel = $("optimizeResultPanel");
  panel.classList.remove("hidden");

  const savedPositive = res.savedBytes >= 0;
  const ratioPct = res.inputBytes > 0
    ? Math.max(4, Math.min(100, Math.round((res.outputBytes * 100) / res.inputBytes)))
    : 100;

  $("optimizeMetrics").innerHTML = `
    <div class="metric-tile">
      <span class="metric-label">Before</span>
      <span class="metric-value">${formatBytes(res.inputBytes)}</span>
    </div>
    <div class="metric-tile">
      <span class="metric-label">After</span>
      <span class="metric-value">${formatBytes(res.outputBytes)}</span>
    </div>
    <div class="metric-tile ${savedPositive ? "metric-ok" : ""}">
      <span class="metric-label">Saved</span>
      <span class="metric-value">${savedPositive ? formatBytes(res.savedBytes) : `+${formatBytes(-res.savedBytes)}`}</span>
    </div>
    <div class="metric-tile ${savedPositive ? "metric-ok" : ""}">
      <span class="metric-label">Reduction</span>
      <span class="metric-value">${res.savingsPercent}%</span>
    </div>
  `;

  $("optimizeBarLabel").textContent = `${res.inputBytes.toLocaleString()} B → ${res.outputBytes.toLocaleString()} B`;
  $("optimizeBarPct").textContent = savedPositive ? `${res.savingsPercent}% saved` : `Already compact (${res.savingsPercent}%)`;
  $("optimizeBarFill").style.width = `${ratioPct}%`;

  $("optimizeReportBox").textContent = [
    `✅ OPTIMIZATION COMPLETE (${bridge.lastElapsedMs} ms)`,
    `Pages:           ${res.pageCount}`,
    `Object Streams:  ${res.useObjectStreams ? "/Type /ObjStm enabled" : "disabled"}`,
    `XRef Stream:     ${res.useXRefStream ? "/Type /XRef enabled" : "classic ASCII xref"}`,
    `Input → Output:  ${res.inputBytes.toLocaleString()} B → ${res.outputBytes.toLocaleString()} B (${res.savingsPercent}%)`,
  ].join("\n");
}

function renderVaultCipherCards(sec, label = "Active PDF Security") {
  const cards = $("vaultCipherCards");
  if (!sec) {
    cards.innerHTML = "";
    return;
  }
  const perms = sec.permissions || {};
  cards.innerHTML = `
    <div class="audit-card">
      <h4>${escapeHtml(label)}</h4>
      <div class="badge-row">
        <span class="badge ${sec.isEncrypted ? "badge-ok" : ""}">${escapeHtml(sec.cipherName || "Unencrypted")}</span>
        ${sec.isEncrypted ? `<span class="badge">V=${sec.version}, R=${sec.revision}</span>` : ""}
        ${sec.keyLengthBits ? `<span class="badge">${sec.keyLengthBits}-bit</span>` : ""}
      </div>
      <ul>
        <li>Encrypted: <strong>${sec.isEncrypted ? "Yes" : "No"}</strong></li>
        <li>Filter: <strong>${escapeHtml(sec.filter || "None")}</strong></li>
        <li>Metadata Encrypted: <strong>${sec.isEncrypted ? (sec.encryptMetadata ? "Yes" : "No") : "N/A"}</strong></li>
      </ul>
    </div>
    <div class="audit-card">
      <h4>Permissions</h4>
      <ul>
        <li>Print / High-Res: <strong>${perms.canPrint ? "Yes" : "No"} / ${perms.canPrintHighRes ? "Yes" : "No"}</strong></li>
        <li>Copy / Modify: <strong>${perms.canCopy ? "Yes" : "No"} / ${perms.canModify ? "Yes" : "No"}</strong></li>
        <li>Forms / Annotate: <strong>${perms.canFillForms ? "Yes" : "No"} / ${perms.canAnnotate ? "Yes" : "No"}</strong></li>
      </ul>
    </div>
  `;
}

async function runVaultInspect() {
  if (!activePdfBytes) return;
  const info = await bridge.inspect(activePdfBytes);
  $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
  renderVaultCipherCards(info.security, "Active PDF Cipher Audit");
}

async function runVaultEncrypt() {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const userPwd = $("vaultUserPwd").value;
  const ownerPwd = $("vaultOwnerPwd").value;
  const encryptMeta = $("chkVaultEncryptMeta").checked;
  const out = $("vaultOutput");
  out.classList.remove("hidden", "alert-danger", "alert-ok");

  try {
    const res = await bridge.encryptAes256(activePdfBytes, userPwd, ownerPwd, encryptMeta);
    $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
    const encName = activeFileName.replace(/\.pdf$/i, "") + "-aes256.pdf";
    lastVaultEncryptedBytes = res.pdfBytes;
    lastVaultEncryptedName = encName;
    $("btnVaultDownloadEnc").disabled = false;
    $("vaultUnlockPwd").value = userPwd;

    commitPdfChange(res.pdfBytes, encName, "Encrypt AES-256 R6");
    renderVaultCipherCards(res.security, "Encrypted Vault Output");

    out.classList.add("alert-ok");
    out.textContent = [
      `🔒 ENCRYPTED TO ISO 32000-2 AES-256 R6 (${bridge.lastElapsedMs} ms)`,
      `Cipher:             ${res.security.cipherName} (V=${res.security.version}, R=${res.security.revision}, ${res.security.keyLengthBits}-bit)`,
      `Encrypt Metadata:   ${res.security.encryptMetadata ? "Yes" : "No"}`,
      `Encrypted Size:     ${res.byteLength.toLocaleString()} bytes (0 bytes uploaded)`,
      `Tip: Enter the user or owner password below to unlock right back in-browser.`,
    ].join("\n");
  } catch (err) {
    out.classList.add("alert-danger");
    out.textContent = `❌ Encryption failed: ${err?.message || err}`;
  }
}

async function runVaultUnlock() {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const pwd = $("vaultUnlockPwd").value;
  const out = $("vaultOutput");
  out.classList.remove("hidden", "alert-danger", "alert-ok");

  try {
    const res = await bridge.unlockPdf(activePdfBytes, pwd);
    $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
    const unlockedName = activeFileName.replace(/-aes256\.pdf$/i, "").replace(/\.pdf$/i, "") + "-unlocked.pdf";
    lastVaultUnlockedBytes = res.pdfBytes;
    lastVaultUnlockedName = unlockedName;
    $("btnVaultDownloadUnlocked").disabled = false;

    commitPdfChange(res.pdfBytes, unlockedName, "Unlock PDF");
    renderVaultCipherCards(res.security, "Unlocked PDF Security");

    const prev = res.previousSecurity;
    const prevDesc = prev?.isEncrypted
      ? `${prev.cipherName} (V=${prev.version}, R=${prev.revision})`
      : "Unencrypted";

    out.classList.add("alert-ok");
    out.textContent = [
      `🔓 PDF UNLOCKED IN-BROWSER (${bridge.lastElapsedMs} ms)`,
      `Previous Cipher:  ${prevDesc}`,
      `Current Cipher:   ${res.security.cipherName}`,
      `Pages:            ${res.pageCount}`,
      `Output Size:      ${res.byteLength.toLocaleString()} bytes (0 bytes uploaded)`,
    ].join("\n");
  } catch (err) {
    out.classList.add("alert-danger");
    out.textContent = `❌ Unlock failed: ${err?.message || err}`;
  }
}

async function runSignatureInspection() {
  if (!activePdfBytes) return;
  const report = await bridge.inspectSignaturesAndDss(activePdfBytes);
  $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
  $("sigInspectJson").textContent = JSON.stringify(report, null, 2);

  const dss = report.dss || { hasDss: false, certCount: 0, ocspCount: 0, crlCount: 0, vriCount: 0, vriKeys: [] };
  $("sigDssSummaryCards").innerHTML = `
    <div class="audit-card">
      <h4>Signatures Overview</h4>
      <div class="badge-row">
        <span class="badge ${report.totalSignatures > 0 ? "badge-ok" : ""}">${report.totalSignatures} Signature Field(s)</span>
        ${report.documentTimestampCount > 0 ? `<span class="badge badge-ok">${report.documentTimestampCount} DocTimeStamp</span>` : ""}
      </div>
      <ul>
        <li>Total Entries: <strong>${report.totalSignatures}</strong></li>
        <li>Document Timestamps: <strong>${report.documentTimestampCount}</strong></li>
        <li>Mode: <strong>${report.cmsVerificationSupported ? "Full CMS + Structural" : "Structural + SHA-256 (Browser Wasm)"}</strong></li>
      </ul>
    </div>
    <div class="audit-card">
      <h4>PAdES /DSS LTV Store</h4>
      <div class="badge-row">
        <span class="badge ${dss.hasDss ? "badge-ok" : ""}">${dss.hasDss ? "/DSS Present" : "No /DSS"}</span>
        ${dss.vriCount > 0 ? `<span class="badge badge-ok">${dss.vriCount} /VRI</span>` : ""}
      </div>
      <ul>
        <li>Certificates (/Certs): <strong>${dss.certCount}</strong></li>
        <li>OCSP Responses (/OCSPs): <strong>${dss.ocspCount}</strong></li>
        <li>CRLs (/CRLs): <strong>${dss.crlCount}</strong></li>
        <li>VRI Entries (/VRI): <strong>${dss.vriCount}</strong></li>
      </ul>
    </div>
  `;

  const container = $("sigEntriesContainer");
  if (!report.signatures || !report.signatures.length) {
    container.innerHTML = `<div class="output-card">No /Type /Sig or /Type /DocTimeStamp dictionaries found in this PDF. Load the Signed + DSS sample or drop a signed PDF.</div>`;
    return;
  }

  container.innerHTML = report.signatures.map((sig) => {
    const badges = [
      `<span class="badge">${escapeHtml(sig.isDocumentTimestamp ? "/Type /DocTimeStamp" : "/Type /Sig")}</span>`,
      sig.subFilter ? `<span class="badge">${escapeHtml(sig.subFilter)}</span>` : "",
      sig.isByteRangeValid
        ? (sig.coversWholeDocument
            ? `<span class="badge badge-ok">Covers whole document</span>`
            : `<span class="badge badge-danger">Modified after signing</span>`)
        : `<span class="badge badge-danger">Invalid /ByteRange</span>`,
      sig.hasVriEntry ? `<span class="badge badge-ok">/VRI matched</span>` : "",
    ].filter(Boolean).join("");

    return `
      <div class="sig-card">
        <div class="sig-card-head">
          <strong>${escapeHtml(sig.fieldName || "Signature")}</strong>
          <span class="muted">${escapeHtml(sig.status || "")}</span>
        </div>
        <div class="badge-row">${badges}</div>
        <ul>
          ${sig.name ? `<li>Signer (/Name): <strong>${escapeHtml(sig.name)}</strong></li>` : ""}
          ${sig.reason ? `<li>Reason (/Reason): <strong>${escapeHtml(sig.reason)}</strong></li>` : ""}
          ${sig.location ? `<li>Location (/Location): <strong>${escapeHtml(sig.location)}</strong></li>` : ""}
          ${sig.signingDate ? `<li>Declared Date (/M): <strong>${escapeHtml(sig.signingDate)}</strong></li>` : ""}
          <li>ByteRange: <strong>[${(sig.byteRange || []).join(", ")}]</strong></li>
          ${sig.computedSha256Hex ? `<li>Signed SHA-256: <code>${escapeHtml(sig.computedSha256Hex)}</code></li>` : ""}
        </ul>
      </div>
    `;
  }).join("");
}

async function boot() {
  await bridge.init();
  const pill = $("enginePill");
  pill.textContent = bridge.mode === "netwasm"
    ? "NetWasm engine"
    : "JS preview engine";
  pill.title = bridge.engineLabel;

  $("layoutJsonEditor").value = JSON.stringify(TEMPLATES.invoice, null, 2);
  // Start directly on the Fake-Redacted Leak specimen so the Phase 2 auditor shines immediately!
  await loadFakeLeakSpecimen();
}

// Undo / Redo handlers
$("btnUndo").addEventListener("click", () => {
  if (historyIndex <= 0) return;
  historyIndex--;
  const snap = historyStack[historyIndex];
  renderActivePdf(snap.bytes, snap.fileName);
  updateUndoButtons();
});

$("btnRedo").addEventListener("click", () => {
  if (historyIndex >= historyStack.length - 1) return;
  historyIndex++;
  const snap = historyStack[historyIndex];
  renderActivePdf(snap.bytes, snap.fileName);
  updateUndoButtons();
});

// Navigation
document.querySelectorAll(".nav-btn").forEach(btn => {
  btn.addEventListener("click", () => switchTab(btn.dataset.tab));
});

// Sidebar specimens
$("btnSampleFakeLeak").addEventListener("click", loadFakeLeakSpecimen);
$("btnLoadLeakInline").addEventListener("click", loadFakeLeakSpecimen);
$("btnSamplePii").addEventListener("click", loadMidSentencePiiSpecimen);
$("btnLoadPiiInline").addEventListener("click", loadMidSentencePiiSpecimen);
$("btnSampleSignedDss").addEventListener("click", loadSignedDssSpecimen);
$("btnLoadSignedSample").addEventListener("click", loadSignedDssSpecimen);

$("btnSampleForm").addEventListener("click", async () => {
  const bytes = await bridge.generateSampleAcroForm();
  commitPdfChange(bytes, "client-onboarding-form.pdf", "Generate AcroForm");
  switchTab("forms");
  await scanActiveForms();
});

$("btnSampleReport").addEventListener("click", async () => {
  const bytes = await bridge.renderLayout(TEMPLATES.sla);
  commitPdfChange(bytes, "enterprise-sla-audit.pdf", "Generate SLA Report");
  switchTab("inspect");
  await runInspect();
});

// Upload / Download / Drag-Drop
$("globalFileInput").addEventListener("change", async (e) => {
  const file = e.target.files?.[0];
  if (!file) return;
  commitPdfChange(new Uint8Array(await file.arrayBuffer()), file.name, `Open ${file.name}`);
});

$("btnDownloadActive").addEventListener("click", () => {
  if (!activePdfBytes) return;
  const a = document.createElement("a");
  a.href = activeBlobUrl;
  a.download = activeFileName;
  a.click();
});

const dropzone = $("previewDropzone");
dropzone.addEventListener("dragover", (e) => { e.preventDefault(); dropzone.classList.add("drag-over"); });
dropzone.addEventListener("dragleave", () => dropzone.classList.remove("drag-over"));
dropzone.addEventListener("drop", async (e) => {
  e.preventDefault();
  dropzone.classList.remove("drag-over");
  const file = e.dataTransfer.files?.[0];
  if (file) commitPdfChange(new Uint8Array(await file.arrayBuffer()), file.name, `Drop ${file.name}`);
});

// Tab 1: Redact + Audit
$("btnAuditFakeRedactions").addEventListener("click", runFakeRedactionAudit);

$("btnRunRedact").addEventListener("click", async () => {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const patterns = Array.from(document.querySelectorAll(".pii-preset:checked")).map(c => c.value);
  const custom = $("customRedactRegex").value.trim();
  if (custom) patterns.push(custom);

  const scrubMetadata = $("chkScrubMeta").checked;
  const scrubAnnotations = $("chkScrubAnnotations").checked;
  const scrubFormFields = $("chkScrubFormFields").checked;
  const scrubOutlines = $("chkScrubOutlines").checked;
  const applyRedactAnnotations = $("chkApplyRedactAnnots").checked;

  const res = await bridge.redact(activePdfBytes, {
    patterns,
    scrubMetadata,
    scrubAnnotations,
    scrubFormFields,
    scrubOutlines,
    applyRedactAnnotations,
    replacementLabel: "[REDACTED]",
    drawBlackoutBar: true,
  });

  commitPdfChange(res.pdfBytes, activeFileName.replace(/\.pdf$/i, "") + "-redacted.pdf", "Glyph-Level Redaction");

  const surfacesScrubbed =
    (res.annotationsScrubbed ?? 0) +
    (res.formFieldsScrubbed ?? 0) +
    (res.outlinesScrubbed ?? 0) +
    (res.redactAnnotationsApplied ?? 0);

  const metrics = $("redactMetricsGrid");
  metrics.classList.remove("hidden");
  metrics.innerHTML = `
    <div class="metric-tile metric-ok">
      <span class="metric-label">Sub-Runs Split</span>
      <span class="metric-value">${res.subRunsSplit ?? 0}</span>
    </div>
    <div class="metric-tile">
      <span class="metric-label">Runs Modified</span>
      <span class="metric-value">${res.textRunsRemoved ?? 0}</span>
    </div>
    <div class="metric-tile">
      <span class="metric-label">Surfaces Scrubbed</span>
      <span class="metric-value">${surfacesScrubbed}</span>
    </div>
    <div class="metric-tile">
      <span class="metric-label">Pages Scanned</span>
      <span class="metric-value">${res.pagesScanned ?? 0}</span>
    </div>
  `;

  const box = $("redactReportBox");
  box.classList.remove("hidden");
  box.textContent = [
    `✅ GLYPH-LEVEL REDACTION COMPLETE (${bridge.lastElapsedMs} ms)`,
    `Pages Scanned:            ${res.pagesScanned}`,
    `Text Runs Excised:        ${res.textRunsRemoved}`,
    `Sub-Runs Split (Partial): ${res.subRunsSplit ?? 0}`,
    `Annotations Scrubbed:     ${res.annotationsScrubbed ?? 0}`,
    `Form Fields Scrubbed:     ${res.formFieldsScrubbed ?? 0}`,
    `Bookmarks Scrubbed:       ${res.outlinesScrubbed ?? 0}`,
    `/Redact Annots Applied:   ${res.redactAnnotationsApplied ?? 0}`,
    `Metadata Scrubbed:        ${scrubMetadata ? "YES" : "NO"}`,
    ...(res.matchedSamples?.length ? ["", "Permanently Deleted:", ...res.matchedSamples.map(s => `  - "${s}"`)] : []),
  ].join("\n");

  // Automatically re-run fake-redaction audit to prove 0 leaks remain!
  await runFakeRedactionAudit();
});

// Tab 2: Live /ObjStm Optimizer
$("btnRunOptimize").addEventListener("click", runOptimize);
$("btnLoadOptimizeSample").addEventListener("click", async () => {
  const bytes = await bridge.renderLayout(TEMPLATES.sla);
  commitPdfChange(bytes, "enterprise-sla-audit.pdf", "Generate SLA Report");
  await runOptimize();
});
$("btnDownloadOptimized").addEventListener("click", () => triggerDownload(lastOptimizedBytes, lastOptimizedName));

// Tab 3: AES-256 R6 Vault
$("btnVaultEncrypt").addEventListener("click", runVaultEncrypt);
$("btnVaultInspect").addEventListener("click", runVaultInspect);
$("btnVaultUnlock").addEventListener("click", runVaultUnlock);
$("btnVaultDownloadEnc").addEventListener("click", () => triggerDownload(lastVaultEncryptedBytes, lastVaultEncryptedName));
$("btnVaultDownloadUnlocked").addEventListener("click", () => triggerDownload(lastVaultUnlockedBytes, lastVaultUnlockedName));

// Tab 4: Signatures & /DSS Inspector
$("btnInspectSignatures").addEventListener("click", runSignatureInspection);

// Tab 2: Inspector
$("btnInspectNow").addEventListener("click", runInspect);

// Tab 3: Layout Studio
document.querySelectorAll(".chip[data-template]").forEach(btn => {
  btn.addEventListener("click", async () => {
    const key = btn.dataset.template;
    $("layoutJsonEditor").value = JSON.stringify(TEMPLATES[key], null, 2);
    const bytes = await bridge.renderLayout(TEMPLATES[key]);
    commitPdfChange(bytes, `${key}-sample.pdf`, `Compile ${key}`);
  });
});

$("btnRenderLayout").addEventListener("click", async () => {
  try {
    const spec = JSON.parse($("layoutJsonEditor").value);
    const bytes = await bridge.renderLayout(spec);
    commitPdfChange(bytes, "compiled-layout.pdf", "Compile Layout JSON");
  } catch (err) {
    alert("Invalid JSON: " + err.message);
  }
});

// Tab 4: Lossless Merge & Rotate
function getMergeOpts(names) {
  return {
    documentNames: names,
    createDocumentBookmarks: $("chkMergeBookmarks").checked,
    preserveSourceBookmarks: $("chkMergeBookmarks").checked,
    preserveAcroForms: $("chkMergeForms").checked,
    preserveLayers: $("chkMergeLayers").checked,
    preserveAttachments: $("chkMergeAttach").checked,
  };
}

$("btnMergeSelected").addEventListener("click", async () => {
  const files = Array.from($("mergeFilesInput").files || []);
  if (files.length < 2) return alert("Select at least 2 PDF files to merge.");
  const buffers = await Promise.all(files.map(async f => new Uint8Array(await f.arrayBuffer())));
  const merged = await bridge.merge(buffers, getMergeOpts(files.map(f => f.name.replace(/\.pdf$/i, ""))));
  commitPdfChange(merged, "lossless-merged.pdf", `Merge ${files.length} PDFs`);
});

$("btnMergeDemoPair").addEventListener("click", async () => {
  const a = await bridge.generateSampleAcroForm();
  const b = await bridge.generateFakeRedactedSample();
  const merged = await bridge.merge([a, b], getMergeOpts(["Client Onboarding Form", "Leak Specimen"]));
  commitPdfChange(merged, "lossless-merged-demo.pdf", "Lossless Merge Demo");
  switchTab("inspect");
  await runInspect();
});

$("btnExtractRotate").addEventListener("click", async () => {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const info = await bridge.inspect(activePdfBytes);
  const indices = parsePageRanges($("extractRangeInput").value, info.pageCount);
  const deg = parseInt($("rotateDeltaSelect").value, 10);
  const inc = $("chkRotateIncremental").checked;
  const res = await bridge.extractAndRotate(activePdfBytes, indices, deg, inc);
  commitPdfChange(res.pdfBytes, activeFileName.replace(/\.pdf$/i, "") + "-transformed.pdf", `Rotate ${deg}°`);
  const box = $("rotateResultBox");
  box.classList.remove("hidden");
  box.textContent = res.usedIncrementalSave
    ? `✅ INCREMENTAL SAVE USED: Preserved ${res.preservedOriginalBytes} original bytes byte-for-byte intact + appended ${res.appendedBytes} bytes (/Prev XRef).`
    : `✅ FULL REWRITE: Output ${res.pdfBytes.length} bytes.`;
});

// Tab 5: Incremental Stamp
$("btnApplyStamp").addEventListener("click", async () => {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const res = await bridge.stampDetailed(activePdfBytes, {
    watermarkText: $("stampWatermark").value,
    batesPrefix: $("stampBatesPrefix").value,
    batesStart: parseInt($("stampBatesStart").value, 10) || 1,
    headerText: $("stampHeader").value,
    angleDegrees: 35,
    fontSize: 44,
    incremental: $("chkStampIncremental").checked,
  });
  commitPdfChange(res.pdfBytes, activeFileName.replace(/\.pdf$/i, "") + "-stamped.pdf", res.usedIncrementalSave ? "Incremental Stamp" : "Stamp");
  const box = $("stampResultBox");
  box.classList.remove("hidden");
  box.textContent = res.usedIncrementalSave
    ? `✅ INCREMENTAL SAVE (${bridge.lastElapsedMs} ms): Preserved ${res.preservedOriginalBytes} original bytes untouched + appended ${res.appendedBytes} bytes (/Prev XRef).`
    : `✅ FULL REWRITE (${bridge.lastElapsedMs} ms): Output ${res.pdfBytes.length} bytes.`;
});

// Tab 6: AcroForm Filler
async function scanActiveForms() {
  if (!activePdfBytes) return;
  const info = await bridge.inspect(activePdfBytes);
  discoveredFields = info.formFields || [];
  const box = $("formsListContainer");
  if (!discoveredFields.length) {
    box.textContent = "No AcroForm fields found in active PDF. Click 'Generate AcroForm PDF' in the sidebar.";
    $("btnApplyFormFill").disabled = true;
    return;
  }
  box.innerHTML = "";
  for (const field of discoveredFields) {
    const row = document.createElement("div");
    row.className = "form-field-row";
    row.innerHTML = `<label class="field-label">${field.name} (${field.fieldType})</label><input type="text" class="text-input form-val-input" data-field="${field.name}" value="${field.value || ""}" />`;
    box.appendChild(row);
  }
  $("btnApplyFormFill").disabled = false;
}
$("btnScanForms").addEventListener("click", scanActiveForms);

$("btnApplyFormFill").addEventListener("click", async () => {
  const values = {};
  document.querySelectorAll(".form-val-input").forEach(inp => { values[inp.dataset.field] = inp.value; });
  const flatten = $("chkFlattenForm").checked;
  const out = await bridge.fillForms(activePdfBytes, values, flatten);
  commitPdfChange(out, activeFileName.replace(/\.pdf$/i, "") + (flatten ? "-flattened.pdf" : "-filled.pdf"), flatten ? "Flatten Forms" : "Fill Forms");
  await scanActiveForms();
});

// Tab 7: External Sign Prep & Benchmark
$("btnPrepareSign").addEventListener("click", async () => {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const res = await bridge.prepareExternalSign(activePdfBytes, {
    signerName: $("signName").value,
    reason: $("signReason").value,
    location: "Client-Side Zero-Upload Worker",
  });
  commitPdfChange(res.preparedPdfBytes, activeFileName.replace(/\.pdf$/i, "") + "-sign-ready.pdf", "Prepare Sign ByteRange");
  const out = $("signOutput");
  out.classList.remove("hidden");
  out.textContent = [
    `🔐 EXTERNAL SIGNATURE /ByteRange PREPARED (${bridge.lastElapsedMs} ms)`,
    `ByteRange:          [${res.byteRange.join(", ")}]`,
    `SHA-256 Digest:     ${res.sha256DigestHex}`,
    `Contents Offset:    ${res.contentsHexOffset} (${res.contentsHexLength} hex chars reserved)`,
  ].join("\n");
});

$("btnRunBenchmark").addEventListener("click", async () => {
  const out = $("signOutput");
  out.classList.remove("hidden");
  out.textContent = "Running 25-document local multi-page generation benchmark...";
  const t0 = performance.now();
  let totalBytes = 0;
  for (let i = 0; i < 25; i++) {
    const pdf = await bridge.renderLayout(TEMPLATES.sla);
    totalBytes += pdf.length;
  }
  const elapsed = performance.now() - t0;
  out.textContent = [
    `⚡ BENCHMARK COMPLETE (${bridge.mode.toUpperCase()})`,
    `Documents Compiled: 25 multi-page 40-row SLA reports`,
    `Total Elapsed:      ${elapsed.toFixed(1)} ms`,
    `Avg per Document:   ${(elapsed / 25).toFixed(2)} ms`,
    `Throughput:         ${((25 / elapsed) * 1000).toFixed(1)} docs/sec`,
    `Total PDF Output:   ${(totalBytes / 1024).toFixed(1)} KB (0 bytes uploaded)`,
  ].join("\n");
});

boot();
