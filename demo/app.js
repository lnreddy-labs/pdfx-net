import { PdfXBridge } from "./engine/pdfx-bridge.js";
import { PdfCanvasViewer } from "./viewer/pdf-viewer.js";
import { leakRectToPdfBox } from "./viewer/coord-utils.js";
import { PageThumbnailOrganizer } from "./viewer/thumbnail-strip.js";
import { generateCodeSnippets } from "./snippets/code-snippets.js";

const bridge = new PdfXBridge();
let activePdfBytes = null;
let activeFileName = "document.pdf";
let activeTab = "redact";
let activePdfVersion = 0;
let organizerLoadedVersion = -1;
let currentPageIndex = 0;
let currentPageCount = 0;
let currentRendererMode = "pdfjs";
let drawBoxMode = false;
let codeDrawerOpen = false;
let activeCodeLang = "csharp";

let discoveredFields = [];
let lastOptimizedBytes = null;
let lastOptimizedName = "document-optimized.pdf";
let lastVaultEncryptedBytes = null;
let lastVaultEncryptedName = "document-aes256.pdf";
let lastVaultUnlockedBytes = null;
let lastVaultUnlockedName = "document-unlocked.pdf";

const $ = (id) => document.getElementById(id);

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

// Interactive PDF Viewer & Visual Page Organizer instances
const viewer = new PdfCanvasViewer({
  containerEl: $("viewerContainer"),
  toolbarEl: $("viewerToolbar"),
  iframeFallbackEl: $("pdfPreviewFrame"),
  onPageChange: handleViewerPageChange,
  onRegionChange: handleStagedRegionsChange,
  onLeakExcise: handleLeakExcise,
  onFormFieldClick: handleFormFieldClick,
  onPasswordSubmit: handleViewerPasswordSubmit,
  onRendererChange: handleRendererChange,
  onModeChange: (mode) => setDrawBoxMode(mode === "redact-box", false),
});

const thumbnailOrganizer = new PageThumbnailOrganizer({
  containerEl: $("thumbnailOrganizerContainer"),
  onApply: handleApplyPagePlan,
  onExtractSelected: handleExtractSelectedPages,
  onPageSelect: (pageIndex) => {
    if (Number.isInteger(pageIndex) && pageIndex >= 0) {
      viewer.scrollToPage(pageIndex);
    }
  },
  onPlanChange: () => {
    refreshCodeDrawer();
  },
});

function updatePreviewStats() {
  if (!activePdfBytes) {
    $("previewStats").textContent = "Nothing to show";
    return;
  }
  const pagePart = currentPageCount > 0 ? ` · Page ${currentPageIndex + 1}/${currentPageCount}` : "";
  const modePart = currentRendererMode === "iframe" ? " · Browser fallback" : "";
  const sizePart = formatBytes(activePdfBytes.length);
  $("activeFileMeta").textContent = `${sizePart}${pagePart}`;
  $("previewStats").textContent = `${activeFileName} (${sizePart})${pagePart}${modePart}`;
}

// Theme management (defaults to light; explicit toggle persisted in localStorage)
function getActiveTheme() {
  return document.documentElement.getAttribute("data-theme") === "dark" ? "dark" : "light";
}

function applyTheme(theme) {
  const next = theme === "dark" ? "dark" : "light";
  document.documentElement.setAttribute("data-theme", next);
  try {
    localStorage.setItem("pdfx-theme", next);
  } catch {
    // Ignore storage errors in restricted contexts
  }
  const btn = $("btnToggleTheme");
  if (btn) {
    const label = next === "dark" ? "Switch to light mode" : "Switch to dark mode";
    btn.setAttribute("aria-label", label);
    btn.title = label;
  }
}

// Collapsible tool inspector panel (allows full-width PDF reading/viewing)
let inspectorCollapsed = false;
function setInspectorCollapsed(collapsed) {
  inspectorCollapsed = Boolean(collapsed);
  const grid = $("mainGrid");
  const btn = $("btnToggleInspector");
  grid?.classList.toggle("inspector-collapsed", inspectorCollapsed);
  if (btn) {
    btn.setAttribute("aria-pressed", String(!inspectorCollapsed));
    btn.title = inspectorCollapsed ? "Show tool inspector panel" : "Hide tool inspector panel (full-width viewer)";
  }
}

function handleViewerPageChange(arg1, arg2) {
  if (arg1 && typeof arg1 === "object") {
    if (Number.isFinite(arg1.pageIndex)) currentPageIndex = arg1.pageIndex;
    else if (Number.isFinite(arg1.pageNumber)) currentPageIndex = Math.max(0, arg1.pageNumber - 1);
    if (Number.isFinite(arg1.pageCount)) currentPageCount = arg1.pageCount;
  } else {
    if (Number.isFinite(arg1)) currentPageIndex = arg1;
    if (Number.isFinite(arg2)) currentPageCount = arg2;
  }
  updatePreviewStats();
}

function handleRendererChange(mode) {
  if (typeof mode === "string") {
    currentRendererMode = mode;
  } else if (mode && typeof mode === "object" && mode.rendererMode) {
    currentRendererMode = mode.rendererMode;
  }
  updatePreviewStats();
}

function setDrawBoxMode(enabled, syncViewer = true) {
  drawBoxMode = Boolean(enabled);
  const btn = $("btnToggleDrawBox");
  btn.classList.toggle("active", drawBoxMode);
  btn.setAttribute("aria-pressed", String(drawBoxMode));
  btn.textContent = drawBoxMode ? "✕ Stop Drawing Boxes" : "▭ Draw Redaction Box";
  $("drawBoxHint").textContent = drawBoxMode
    ? "Drawing active — drag directly on any PDF page"
    : "Drag on the PDF canvas to stage boxes";
  if (syncViewer) {
    viewer.setMode(drawBoxMode ? "redact-box" : "pan");
  }
}

function renderStagedRegions(regions) {
  const list = regions || [];
  const wrap = $("stagedRegionsWrap");
  const countEl = $("stagedRegionsCount");
  const ul = $("stagedRegionsList");
  countEl.textContent = `(${list.length})`;

  if (!list.length) {
    wrap.classList.add("hidden");
    ul.innerHTML = "";
    return;
  }

  wrap.classList.remove("hidden");
  ul.innerHTML = "";
  for (const r of list) {
    const li = document.createElement("li");
    li.className = "staged-region-item";

    const jumpBtn = document.createElement("button");
    jumpBtn.type = "button";
    jumpBtn.className = "staged-region-jump";
    jumpBtn.title = "Jump to page in viewer";
    const x = Math.round(r.x);
    const y = Math.round(r.y);
    const w = Math.round(r.width);
    const h = Math.round(r.height);
    jumpBtn.innerHTML = `<span class="staged-region-coord">Page ${r.pageIndex + 1} · (${x}, ${y}, ${w}×${h} pt)</span>`;
    jumpBtn.addEventListener("click", () => viewer.scrollToPage(r.pageIndex));

    const rmBtn = document.createElement("button");
    rmBtn.type = "button";
    rmBtn.className = "btn-ghost btn-xs";
    rmBtn.textContent = "×";
    rmBtn.title = "Remove staged region";
    rmBtn.setAttribute("aria-label", `Remove region on page ${r.pageIndex + 1}`);
    rmBtn.addEventListener("click", () => {
      viewer.removeStagedRegion(r.id);
      renderStagedRegions(viewer.getStagedRegions());
      refreshCodeDrawer();
    });

    li.appendChild(jumpBtn);
    li.appendChild(rmBtn);
    ul.appendChild(li);
  }
}

function handleStagedRegionsChange(regions) {
  const list = Array.isArray(regions) ? regions : viewer.getStagedRegions();
  renderStagedRegions(list);
  refreshCodeDrawer();
}

function rectToRedactionBox(pageIndex, rect) {
  const parsed = leakRectToPdfBox(rect);
  if (!parsed) return null;
  return {
    pageIndex: pageIndex ?? 0,
    x: parsed.x,
    y: parsed.y,
    width: parsed.width,
    height: parsed.height,
  };
}

async function handleLeakExcise(leak) {
  if (!activePdfBytes || !leak) return;
  const box = rectToRedactionBox(leak.pageIndex ?? 0, leak.coverRect || leak.textRect);
  if (!box) return;

  const res = await bridge.redact(activePdfBytes, {
    patterns: [],
    regions: [box],
    scrubMetadata: false,
    scrubAnnotations: false,
    scrubFormFields: false,
    scrubOutlines: false,
    applyRedactAnnotations: false,
    replacementLabel: "[REDACTED]",
    drawBlackoutBar: true,
  });

  await commitPdfChange(
    res.pdfBytes,
    activeFileName.replace(/\.pdf$/i, "") + "-redacted.pdf",
    `Excise Leak (Page ${box.pageIndex + 1})`,
    { preservePosition: true }
  );

  renderRedactionSummary(res, {
    scrubMetadata: false,
    regionCount: 1,
    headerLabel: `EXCISED LEAKED BOX ON PAGE ${box.pageIndex + 1}`,
  });

  await runFakeRedactionAudit();
}

async function handleViewerPasswordSubmit(password) {
  if (!activePdfBytes) return;
  try {
    const res = await bridge.unlockPdf(activePdfBytes, password);
    $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
    const unlockedName =
      activeFileName.replace(/-aes256\.pdf$/i, "").replace(/\.pdf$/i, "") + "-unlocked.pdf";
    lastVaultUnlockedBytes = res.pdfBytes;
    lastVaultUnlockedName = unlockedName;
    $("btnVaultDownloadUnlocked").disabled = false;
    $("vaultUnlockPwd").value = password;
    await commitPdfChange(res.pdfBytes, unlockedName, "Unlock PDF", { preservePosition: true });
    renderVaultCipherCards(res.security, "Unlocked PDF Security");
    return;
  } catch (unlockErr) {
    const loadRes = await viewer.loadPdf(activePdfBytes, { preservePosition: true, password });
    if (loadRes?.needsPassword) {
      throw unlockErr;
    }
    if (Number.isFinite(loadRes?.pageCount)) currentPageCount = loadRes.pageCount;
    updatePreviewStats();
  }
}

async function handleFormFieldClick(field) {
  if (!field) return;
  switchTab("forms");
  if (!document.querySelector(".form-val-input")) {
    await scanActiveForms();
  }
  const inputs = Array.from(document.querySelectorAll(".form-val-input"));
  const target = inputs.find((inp) => inp.dataset.field === field.name);
  if (!target) return;

  const row = target.closest(".form-field-row");
  target.scrollIntoView({ behavior: "smooth", block: "center" });
  target.focus();
  target.select?.();
  if (row) {
    row.classList.remove("highlight-focus");
    void row.offsetWidth;
    row.classList.add("highlight-focus");
    setTimeout(() => row.classList.remove("highlight-focus"), 1400);
  }
}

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

async function renderActivePdf(bytes, fileName, { preservePosition = true, clearOverlays = false } = {}) {
  activePdfBytes = bytes;
  activeFileName = fileName;
  activePdfVersion++;

  $("activeFileName").textContent = fileName;
  $("activeFileMeta").textContent = formatBytes(bytes.length);
  $("btnDownloadActive").disabled = false;
  $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
  $("previewEmpty").style.display = "none";

  if (clearOverlays) {
    viewer.setLeakFindings([]);
    viewer.setFormFields([]);
    viewer.clearStagedRegions();
    renderStagedRegions([]);
  }

  try {
    const loadRes = await viewer.loadPdf(bytes, { preservePosition });
    if (loadRes) {
      if (Number.isFinite(loadRes.pageCount)) currentPageCount = loadRes.pageCount;
      if (loadRes.rendererMode) currentRendererMode = loadRes.rendererMode;
      if (!preservePosition) currentPageIndex = 0;
    }
  } catch (err) {
    console.warn("Interactive viewer load warning:", err);
  }

  updatePreviewStats();
  refreshCodeDrawer();

  if (activeTab === "merge") {
    await refreshThumbnailOrganizer(true);
  }
}

async function commitPdfChange(bytes, fileName, actionLabel, options = {}) {
  historyStack.splice(historyIndex + 1);
  historyStack.push({ bytes, fileName, label: actionLabel });
  if (historyStack.length > 20) historyStack.shift();
  historyIndex = historyStack.length - 1;
  updateUndoButtons();
  await renderActivePdf(bytes, fileName, options);
}

function parsePageRanges(str, maxPages) {
  if (!str.trim()) return [];
  const out = [];
  for (const part of str.split(",")) {
    const p = part.trim();
    if (p.includes("-")) {
      const [a, b] = p.split("-").map((x) => parseInt(x.trim(), 10));
      if (!isNaN(a) && !isNaN(b)) {
        for (let i = Math.min(a, b); i <= Math.max(a, b); i++) {
          if (i >= 1 && i <= maxPages) out.push(i - 1);
        }
      }
    } else {
      const n = parseInt(p, 10);
      if (!isNaN(n) && n >= 1 && n <= maxPages) out.push(n - 1);
    }
  }
  return out;
}

function switchTab(tabId) {
  activeTab = tabId;
  if (inspectorCollapsed) {
    setInspectorCollapsed(false);
  }
  document.querySelectorAll(".nav-btn").forEach((b) => b.classList.toggle("active", b.dataset.tab === tabId));
  document.querySelectorAll(".tab-pane").forEach((p) => p.classList.toggle("active", p.id === `tab-${tabId}`));

  if (tabId !== "redact" && drawBoxMode) {
    setDrawBoxMode(false);
  }
  if (tabId === "merge" && activePdfBytes && organizerLoadedVersion !== activePdfVersion) {
    refreshThumbnailOrganizer(false);
  }
  refreshCodeDrawer();
}

// Live SDK Code Drawer
function collectLiveCodeState() {
  const patterns = Array.from(document.querySelectorAll(".pii-preset:checked")).map((c) => c.value);
  const custom = $("customRedactRegex")?.value.trim();
  if (custom) patterns.push(custom);

  let layoutTitle = "Compiled Document";
  let layoutBlockCount = 0;
  try {
    const parsed = JSON.parse($("layoutJsonEditor")?.value || "{}");
    if (parsed.title) layoutTitle = parsed.title;
    if (Array.isArray(parsed.blocks)) layoutBlockCount = parsed.blocks.length;
  } catch {
    // Keep defaults while user is typing invalid JSON
  }

  const formValues = {};
  document.querySelectorAll(".form-val-input").forEach((inp) => {
    formValues[inp.dataset.field] = inp.value;
  });

  const plan = typeof thumbnailOrganizer?.getPlan === "function" ? thumbnailOrganizer.getPlan() : [];

  return {
    fileName: activeFileName,
    redact: {
      patterns,
      regions: viewer.getStagedRegions() || [],
      scrubMetadata: $("chkScrubMeta")?.checked ?? true,
      scrubAnnotations: $("chkScrubAnnotations")?.checked ?? true,
      scrubFormFields: $("chkScrubFormFields")?.checked ?? true,
      scrubOutlines: $("chkScrubOutlines")?.checked ?? true,
      applyRedactAnnotations: $("chkApplyRedactAnnots")?.checked ?? true,
    },
    optimize: {
      useObjectStreams: $("chkOptObjStm")?.checked ?? true,
      useXRefStream: $("chkOptXRefStm")?.checked ?? true,
    },
    vault: {
      userPassword: $("vaultUserPwd")?.value || "",
      ownerPassword: $("vaultOwnerPwd")?.value || "",
      encryptMetadata: $("chkVaultEncryptMeta")?.checked ?? true,
    },
    sign: {
      signerName: $("signName")?.value || "Lead Architect",
      reason: $("signReason")?.value || "Approved release",
    },
    compliance: {
      title: $("complianceTitle")?.value || "",
      author: $("complianceAuthor")?.value || "",
    },
    layout: {
      title: layoutTitle,
      blockCount: layoutBlockCount,
    },
    merge: {
      plan,
      bookmarks: $("chkMergeBookmarks")?.checked ?? true,
      forms: $("chkMergeForms")?.checked ?? true,
      layers: $("chkMergeLayers")?.checked ?? true,
      attachments: $("chkMergeAttach")?.checked ?? true,
    },
    stamp: {
      watermarkText: $("stampWatermark")?.value || "",
      headerText: $("stampHeader")?.value || "",
      batesPrefix: $("stampBatesPrefix")?.value || "",
      batesStart: parseInt($("stampBatesStart")?.value, 10) || 1,
      incremental: $("chkStampIncremental")?.checked ?? true,
    },
    forms: {
      values: formValues,
      flatten: $("chkFlattenForm")?.checked ?? true,
    },
  };
}

function refreshCodeDrawer() {
  const bundle = generateCodeSnippets(activeTab, collectLiveCodeState());
  $("controlsContextLabel").textContent = `${bundle.title} · ${bundle.subtitle}`;
  $("codeDrawerTitle").textContent = `SDK Code — ${bundle.title}`;
  $("codeDrawerSubtitle").textContent = bundle.subtitle;
  $("codeDrawerContent").textContent = bundle[activeCodeLang] || bundle.csharp;
}

function setCodeDrawerOpen(open) {
  codeDrawerOpen = Boolean(open);
  const drawer = $("codeDrawer");
  const backdrop = $("codeDrawerBackdrop");
  const topBtn = $("btnToggleCodeDrawer");

  drawer.classList.toggle("open", codeDrawerOpen);
  drawer.setAttribute("aria-hidden", String(!codeDrawerOpen));
  backdrop.classList.toggle("hidden", !codeDrawerOpen);
  topBtn.classList.toggle("active", codeDrawerOpen);
  topBtn.setAttribute("aria-expanded", String(codeDrawerOpen));

  if (codeDrawerOpen) {
    refreshCodeDrawer();
  }
}

// Redaction & Audit
function renderRedactionSummary(res, { scrubMetadata = true, regionCount = 0, headerLabel = "GLYPH-LEVEL REDACTION COMPLETE" } = {}) {
  const surfacesScrubbed =
    (res.annotationsScrubbed ?? 0) +
    (res.formFieldsScrubbed ?? 0) +
    (res.outlinesScrubbed ?? 0) +
    (res.redactAnnotationsApplied ?? 0);

  const regionsExcised = res.regionsExcised ?? regionCount;

  const metrics = $("redactMetricsGrid");
  metrics.classList.remove("hidden");
  metrics.innerHTML = `
    <div class="metric-tile metric-ok">
      <span class="metric-label">Sub-Runs Split</span>
      <span class="metric-value">${res.subRunsSplit ?? 0}</span>
    </div>
    <div class="metric-tile">
      <span class="metric-label">Runs Excised</span>
      <span class="metric-value">${res.textRunsRemoved ?? 0}</span>
    </div>
    <div class="metric-tile ${regionsExcised > 0 ? "metric-ok" : ""}">
      <span class="metric-label">Regions Excised</span>
      <span class="metric-value">${regionsExcised}</span>
    </div>
    <div class="metric-tile">
      <span class="metric-label">Surfaces Scrubbed</span>
      <span class="metric-value">${surfacesScrubbed}</span>
    </div>
  `;

  const box = $("redactReportBox");
  box.classList.remove("hidden");
  box.textContent = [
    `✅ ${headerLabel} (${bridge.lastElapsedMs} ms)`,
    `Pages Scanned:            ${res.pagesScanned ?? 0}`,
    `Text Runs Excised:        ${res.textRunsRemoved ?? 0}`,
    `Sub-Runs Split (Partial): ${res.subRunsSplit ?? 0}`,
    `Regions Excised:          ${regionsExcised}`,
    `Annotations Scrubbed:     ${res.annotationsScrubbed ?? 0}`,
    `Form Fields Scrubbed:     ${res.formFieldsScrubbed ?? 0}`,
    `Bookmarks Scrubbed:       ${res.outlinesScrubbed ?? 0}`,
    `/Redact Annots Applied:   ${res.redactAnnotationsApplied ?? 0}`,
    `Metadata Scrubbed:        ${scrubMetadata ? "YES" : "NO"}`,
    ...(res.matchedSamples?.length ? ["", "Permanently Deleted:", ...res.matchedSamples.map((s) => `  - "${s}"`)] : []),
  ].join("\n");
}

async function runFakeRedactionAudit() {
  if (!activePdfBytes) return;
  const audit = await bridge.auditFakeRedactions(activePdfBytes);
  $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
  viewer.setLeakFindings(audit.findings || []);

  const box = $("auditReportBox");
  box.classList.remove("hidden", "alert-danger", "alert-ok");

  if (audit.hasVulnerabilities) {
    box.classList.add("alert-danger");
    box.textContent = [
      `🚨 FAKE REDACTION VULNERABILITY DETECTED (${audit.findings.length} leaks across ${audit.darkRectanglesInspected} black boxes)`,
      "Text below is visually hidden under opaque black rectangles, but STILL EXTRACTABLE from the PDF byte stream (click Excise on any pulsing box in the viewer):",
      "",
      ...audit.findings.map((f, i) => `  ${i + 1}. [Page ${f.pageIndex + 1}] LEAKED: "${f.leakedText}"`),
    ].join("\n");
  } else {
    box.classList.add("alert-ok");
    box.textContent = `✅ PASS: 0 fake-redaction leaks detected across ${audit.pagesScanned} page(s) (${audit.darkRectanglesInspected} dark rectangles inspected).`;
  }
}

// Compliance (PDF/A-2b & PDF/UA-1)
function renderComplianceCardHtml(title, isoSubtitle, report) {
  const safeReport = report || { isCompliant: false, errorCount: 0, warningCount: 0, violations: [] };
  const violations = safeReport.violations || [];
  const errCount = safeReport.errorCount ?? violations.filter((v) => String(v.severity).toLowerCase() === "error").length;
  const warnCount = safeReport.warningCount ?? violations.filter((v) => String(v.severity).toLowerCase() === "warning").length;
  const compliant = Boolean(safeReport.isCompliant);

  const violationsHtml = violations.length
    ? `
      <details class="compliance-violations">
        <summary>Inspect ${violations.length} rule finding${violations.length === 1 ? "" : "s"}</summary>
        <ul class="compliance-violation-list">
          ${violations
            .map((v) => {
              const isWarn = String(v.severity).toLowerCase() === "warning";
              const sevClass = isWarn ? "violation-severity-warning" : "violation-severity-error";
              const objTag = Number.isInteger(v.objectNumber)
                ? `<span class="violation-obj">obj ${v.objectNumber}</span>`
                : "";
              return `
                <li class="violation-item">
                  <div class="violation-item-head">
                    <span class="violation-rule">[${escapeHtml(v.ruleId || "RULE")}]</span>
                    <span class="${sevClass}">${escapeHtml(v.severity || "Error")}</span>
                    ${objTag}
                  </div>
                  <span class="violation-msg">${escapeHtml(v.message || "")}</span>
                </li>
              `;
            })
            .join("")}
        </ul>
      </details>
    `
    : `<p class="compliance-pass-note">✓ Zero rule violations detected.</p>`;

  return `
    <div class="compliance-card">
      <div class="compliance-card-head">
        <div class="compliance-standard">
          <strong>${escapeHtml(title)}</strong>
          <span>${escapeHtml(isoSubtitle)}</span>
        </div>
        <span class="badge ${compliant ? "badge-ok" : "badge-danger"}">
          ${compliant ? "Compliant" : "Non-Compliant"}
        </span>
      </div>
      <div class="badge-row">
        <span class="badge ${errCount > 0 ? "badge-danger" : "badge-ok"}">${errCount} error${errCount === 1 ? "" : "s"}</span>
        <span class="badge ${warnCount > 0 ? "badge-warn" : ""}">${warnCount} warning${warnCount === 1 ? "" : "s"}</span>
      </div>
      ${violationsHtml}
    </div>
  `;
}

function renderComplianceReport(result) {
  const container = $("complianceCards");
  container.innerHTML =
    renderComplianceCardHtml("PDF/A-2b", "ISO 19005-2 · Archival preservation", result?.pdfA2b) +
    renderComplianceCardHtml("PDF/UA-1", "ISO 14289-1 · Universal accessibility", result?.pdfUa1);
}

async function runComplianceValidation() {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const out = $("complianceActionOutput");
  try {
    const report = await bridge.validateCompliance(activePdfBytes);
    $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
    renderComplianceReport(report);
  } catch (err) {
    out.classList.remove("hidden", "alert-ok");
    out.classList.add("alert-danger");
    out.textContent = `❌ Compliance validation failed: ${err?.message || err}`;
  }
}

async function runApplyPdfA2b() {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const title = $("complianceTitle").value.trim() || undefined;
  const author = $("complianceAuthor").value.trim() || undefined;
  const out = $("complianceActionOutput");
  out.classList.remove("hidden", "alert-danger", "alert-ok");

  try {
    const res = await bridge.applyPdfA2b(activePdfBytes, { title, author });
    $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
    const applyMs = bridge.lastElapsedMs;

    const outName = activeFileName.replace(/\.pdf$/i, "") + "-pdfa2b.pdf";
    await commitPdfChange(res.pdfBytes, outName, "Apply PDF/A-2b Profile", { preservePosition: true });

    // Re-validate both PDF/A-2b and PDF/UA-1 against the newly updated document
    const fullReport = await bridge.validateCompliance(activePdfBytes);
    renderComplianceReport({
      pdfA2b: res.validation || fullReport.pdfA2b,
      pdfUa1: fullReport.pdfUa1,
    });

    const v = res.validation || fullReport.pdfA2b;
    out.classList.add(v?.isCompliant ? "alert-ok" : "alert-danger");
    out.textContent = [
      `${v?.isCompliant ? "✅" : "⚠️"} PDF/A-2B PROFILE APPLIED (${applyMs} ms)`,
      `Output Size:      ${(res.byteLength ?? res.pdfBytes.length).toLocaleString()} bytes`,
      `PDF/A-2b Status:  ${v?.isCompliant ? "COMPLIANT" : `NON-COMPLIANT (${v?.errorCount ?? 0} remaining error(s), e.g. non-embedded fonts)`}`,
      `Embedded Profile: sRGB IEC61966-2.1 ICC v2 /OutputIntent + synchronized XMP & /Info`,
    ].join("\n");
  } catch (err) {
    out.classList.add("alert-danger");
    out.textContent = `❌ Apply PDF/A-2b failed: ${err?.message || err}`;
  }
}

// Visual Page Organizer (Merge & organize tab)
async function refreshThumbnailOrganizer(force = false) {
  if (!activePdfBytes) return;
  if (!force && organizerLoadedVersion === activePdfVersion) return;

  let pageInfos = [];
  try {
    const info = await bridge.inspect(activePdfBytes);
    pageInfos = info.pages || [];
  } catch {
    pageInfos = [];
  }

  const pdfJsDoc = viewer.getPdfDocument();
  if (!pageInfos.length) {
    const count = pdfJsDoc?.numPages || currentPageCount || 0;
    pageInfos = Array.from({ length: count }, (_, idx) => ({
      pageIndex: idx,
      width: 612,
      height: 792,
      rotation: 0,
    }));
  }

  await thumbnailOrganizer.load(pdfJsDoc, pageInfos);
  organizerLoadedVersion = activePdfVersion;
  refreshCodeDrawer();
}

async function handleApplyPagePlan(planArg) {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const plan = Array.isArray(planArg) && planArg.length ? planArg : thumbnailOrganizer.getPlan();
  if (!plan?.length) return alert("Keep at least one page before applying changes.");

  const out = $("organizeResultBox");
  out.classList.remove("hidden", "alert-danger", "alert-ok");

  try {
    const bytes = await bridge.organizePages(activePdfBytes, plan);
    $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
    const outName = activeFileName.replace(/\.pdf$/i, "") + "-organized.pdf";
    await commitPdfChange(bytes, outName, `Organize Pages (${plan.length}p)`, { preservePosition: true });
    out.classList.add("alert-ok");
    out.textContent = `✅ Applied visual page plan: ${plan.length} page(s), ${formatBytes(bytes.length)} (${bridge.lastElapsedMs} ms).`;
  } catch (err) {
    out.classList.add("alert-danger");
    out.textContent = `❌ Organize pages failed: ${err?.message || err}`;
  }
}

async function handleExtractSelectedPages(selectedArg) {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const selected =
    Array.isArray(selectedArg) && selectedArg.length
      ? selectedArg
      : thumbnailOrganizer.getSelectedIndices();
  if (!selected?.length) return alert("Select one or more pages to extract.");

  const currentPlan = thumbnailOrganizer.getPlan() || [];
  const rotationByPage = new Map();
  for (const item of currentPlan) {
    if (!rotationByPage.has(item.pageIndex)) {
      rotationByPage.set(item.pageIndex, item.rotateDegrees || 0);
    }
  }
  const extractPlan = selected.map((pageIndex) => ({
    pageIndex,
    rotateDegrees: rotationByPage.get(pageIndex) || 0,
  }));

  const out = $("organizeResultBox");
  out.classList.remove("hidden", "alert-danger", "alert-ok");

  try {
    const bytes = await bridge.organizePages(activePdfBytes, extractPlan);
    $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
    const outName = activeFileName.replace(/\.pdf$/i, "") + "-extracted.pdf";
    await commitPdfChange(bytes, outName, `Extract ${selected.length} Page(s)`, {
      preservePosition: false,
      clearOverlays: true,
    });
    out.classList.add("alert-ok");
    out.textContent = `✅ Extracted ${selected.length} selected page(s): ${formatBytes(bytes.length)} (${bridge.lastElapsedMs} ms).`;
  } catch (err) {
    out.classList.add("alert-danger");
    out.textContent = `❌ Extract pages failed: ${err?.message || err}`;
  }
}

// Inspect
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
        <li>PDF Version: <strong>${escapeHtml(info.version)}</strong> (${info.pageCount} page(s), ${info.objectCount} objs)</li>
        <li>Incremental Save Ready: <strong>${info.canIncrementalSave ? "Yes (/Prev XRef)" : "Full Rewrite"}</strong></li>
        <li>Title: <strong>${escapeHtml(info.metadata?.title || "(none)")}</strong></li>
        <li>Author: <strong>${escapeHtml(info.metadata?.author || "(scrubbed/none)")}</strong></li>
      </ul>
    </div>
    <div class="audit-card">
      <h4>Security &amp; Permissions</h4>
      <ul>
        <li>Cipher: <strong>${escapeHtml(sec.cipherName || "Unencrypted")}</strong></li>
        <li>Encrypted: <strong>${sec.isEncrypted ? `Yes (V=${sec.version}, R=${sec.revision})` : "No"}</strong></li>
        <li>Print / Copy / Forms: <strong>${sec.permissions?.canPrint ? "Y" : "N"} / ${sec.permissions?.canCopy ? "Y" : "N"} / ${sec.permissions?.canFillForms ? "Y" : "N"}</strong></li>
      </ul>
    </div>
    <div class="audit-card">
      <h4>Font-Embedding Audit (${fonts.length})</h4>
      <ul>
        ${fonts.length ? fonts.map((fn) => `<li><strong>${escapeHtml(fn.baseFont)}</strong> — ${escapeHtml(fn.status)}</li>`).join("") : "<li>No fonts referenced</li>"}
      </ul>
    </div>
    <div class="audit-card">
      <h4>Preserved Structures</h4>
      <ul>
        <li>Bookmarks: <strong>${(info.bookmarks || []).length}</strong> ${info.bookmarks?.length ? `(${escapeHtml(info.bookmarks.slice(0, 3).join(", "))})` : ""}</li>
        <li>OCG Layers: <strong>${(info.layers || []).length}</strong> ${info.layers?.length ? `(${escapeHtml(info.layers.join(", "))})` : ""}</li>
        <li>Attachments: <strong>${(info.attachments || []).length}</strong> ${info.attachments?.length ? `(${escapeHtml(info.attachments.join(", "))})` : ""}</li>
        <li>AcroForm Fields: <strong>${(info.formFields || []).length}</strong></li>
      </ul>
    </div>
  `;
}

// Specimen loaders
async function loadFakeLeakSpecimen() {
  const bytes = await bridge.generateFakeRedactedSample();
  await commitPdfChange(bytes, "fake-redacted-leak.pdf", "Load Leak Specimen", {
    preservePosition: false,
    clearOverlays: true,
  });
  switchTab("redact");
  await runFakeRedactionAudit();
}

async function loadMidSentencePiiSpecimen() {
  const bytes = await bridge.generateMidSentencePiiSample();
  await commitPdfChange(bytes, "mid-sentence-pii.pdf", "Load Mid-Sentence PII", {
    preservePosition: false,
    clearOverlays: true,
  });
  switchTab("redact");
}

async function loadSignedDssSpecimen() {
  const bytes = await bridge.generateSignedDssSample();
  await commitPdfChange(bytes, "signed-pades-dss.pdf", "Load Signed + DSS Sample", {
    preservePosition: false,
    clearOverlays: true,
  });
  switchTab("sign");
  await runSignatureInspection();
}

// Optimize (/ObjStm)
async function runOptimize() {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const useObjectStreams = $("chkOptObjStm").checked;
  const useXRefStream = $("chkOptXRefStm").checked;
  const res = await bridge.optimizePdf(activePdfBytes, { useObjectStreams, useXRefStream });
  $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;

  const outName = activeFileName.replace(/\.pdf$/i, "") + "-optimized.pdf";
  lastOptimizedBytes = res.pdfBytes;
  lastOptimizedName = outName;
  await commitPdfChange(res.pdfBytes, outName, "Optimize (/ObjStm)", { preservePosition: true });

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

// AES-256 R6 Vault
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

    await commitPdfChange(res.pdfBytes, encName, "Encrypt AES-256 R6", { preservePosition: true });
    renderVaultCipherCards(res.security, "Encrypted Vault Output");

    out.classList.add("alert-ok");
    out.textContent = [
      `🔒 ENCRYPTED TO ISO 32000-2 AES-256 R6 (${bridge.lastElapsedMs} ms)`,
      `Cipher:             ${res.security.cipherName} (V=${res.security.version}, R=${res.security.revision}, ${res.security.keyLengthBits}-bit)`,
      `Encrypt Metadata:   ${res.security.encryptMetadata ? "Yes" : "No"}`,
      `Encrypted Size:     ${res.byteLength.toLocaleString()} bytes (0 bytes uploaded)`,
      `Tip: Unlock right inside the viewer prompt or via the button below.`,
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

    await commitPdfChange(res.pdfBytes, unlockedName, "Unlock PDF", { preservePosition: true });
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

// Signatures & /DSS Inspector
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

  container.innerHTML = report.signatures
    .map((sig) => {
      const badges = [
        `<span class="badge">${escapeHtml(sig.isDocumentTimestamp ? "/Type /DocTimeStamp" : "/Type /Sig")}</span>`,
        sig.subFilter ? `<span class="badge">${escapeHtml(sig.subFilter)}</span>` : "",
        sig.isByteRangeValid
          ? sig.coversWholeDocument
            ? `<span class="badge badge-ok">Covers whole document</span>`
            : `<span class="badge badge-danger">Modified after signing</span>`
          : `<span class="badge badge-danger">Invalid /ByteRange</span>`,
        sig.hasVriEntry ? `<span class="badge badge-ok">/VRI matched</span>` : "",
      ]
        .filter(Boolean)
        .join("");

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
    })
    .join("");
}

// AcroForm Filler
async function scanActiveForms() {
  if (!activePdfBytes) return;
  const info = await bridge.inspect(activePdfBytes);
  $("latencyPill").textContent = `${bridge.lastElapsedMs} ms`;
  discoveredFields = info.formFields || [];
  viewer.setFormFields(discoveredFields);

  const box = $("formsListContainer");
  if (!discoveredFields.length) {
    box.textContent = "No AcroForm fields found in active PDF. Click 'Form PDF' in the sidebar.";
    $("btnApplyFormFill").disabled = true;
    refreshCodeDrawer();
    return;
  }

  box.innerHTML = "";
  for (const field of discoveredFields) {
    const row = document.createElement("div");
    row.className = "form-field-row";

    const label = document.createElement("label");
    label.className = "field-label";
    label.textContent = `${field.name} (${field.fieldType})`;

    const input = document.createElement("input");
    input.type = "text";
    input.className = "text-input form-val-input";
    input.dataset.field = field.name;
    input.value = field.value || "";

    row.appendChild(label);
    row.appendChild(input);
    box.appendChild(row);
  }

  $("btnApplyFormFill").disabled = false;
  refreshCodeDrawer();
}

// Boot
async function boot() {
  await bridge.init();
  const pill = $("enginePill");
  pill.textContent = bridge.mode === "netwasm" ? "NetWasm engine" : "JS preview engine";
  pill.title = bridge.engineLabel;

  $("layoutJsonEditor").value = JSON.stringify(TEMPLATES.invoice, null, 2);
  refreshCodeDrawer();

  // Start directly on the Fake-Redacted Leak specimen so visual leak boxes pulse on load!
  await loadFakeLeakSpecimen();
}

// Undo / Redo handlers
$("btnUndo").addEventListener("click", async () => {
  if (historyIndex <= 0) return;
  historyIndex--;
  const snap = historyStack[historyIndex];
  updateUndoButtons();
  await renderActivePdf(snap.bytes, snap.fileName, { preservePosition: true });
});

$("btnRedo").addEventListener("click", async () => {
  if (historyIndex >= historyStack.length - 1) return;
  historyIndex++;
  const snap = historyStack[historyIndex];
  updateUndoButtons();
  await renderActivePdf(snap.bytes, snap.fileName, { preservePosition: true });
});

// Theme toggle & Inspector collapse
applyTheme(getActiveTheme());
$("btnToggleTheme")?.addEventListener("click", () => {
  applyTheme(getActiveTheme() === "dark" ? "light" : "dark");
});
$("btnToggleInspector")?.addEventListener("click", () => {
  setInspectorCollapsed(!inspectorCollapsed);
});

// Live SDK Code Drawer events
$("btnToggleCodeDrawer").addEventListener("click", () => setCodeDrawerOpen(!codeDrawerOpen));
$("btnInlineCodeTrigger").addEventListener("click", () => setCodeDrawerOpen(true));
$("btnCloseCodeDrawer").addEventListener("click", () => setCodeDrawerOpen(false));
$("codeDrawerBackdrop").addEventListener("click", () => setCodeDrawerOpen(false));

document.querySelectorAll(".code-lang-tab").forEach((btn) => {
  btn.addEventListener("click", () => {
    activeCodeLang = btn.dataset.lang;
    document.querySelectorAll(".code-lang-tab").forEach((b) => {
      const isActive = b.dataset.lang === activeCodeLang;
      b.classList.toggle("active", isActive);
      b.setAttribute("aria-selected", String(isActive));
    });
    refreshCodeDrawer();
  });
});

$("btnCopyCode").addEventListener("click", async () => {
  const code = $("codeDrawerContent").textContent || "";
  const btn = $("btnCopyCode");
  try {
    await navigator.clipboard.writeText(code);
  } catch {
    const ta = document.createElement("textarea");
    ta.value = code;
    ta.style.position = "fixed";
    ta.style.opacity = "0";
    document.body.appendChild(ta);
    ta.select();
    document.execCommand("copy");
    document.body.removeChild(ta);
  }
  btn.textContent = "Copied!";
  setTimeout(() => {
    btn.textContent = "Copy";
  }, 1500);
});

document.addEventListener("keydown", (e) => {
  const tag = (e.target?.tagName || "").toLowerCase();
  const isEditing = tag === "input" || tag === "textarea" || tag === "select" || e.target?.isContentEditable;

  if (e.key === "Escape") {
    if (codeDrawerOpen) {
      setCodeDrawerOpen(false);
      return;
    }
    if (drawBoxMode) {
      setDrawBoxMode(false, true);
      return;
    }
  }

  if (!isEditing && (e.ctrlKey || e.metaKey) && !e.altKey) {
    const key = e.key.toLowerCase();
    if (key === "z" && !e.shiftKey) {
      if (historyIndex > 0) {
        e.preventDefault();
        $("btnUndo").click();
      }
    } else if ((key === "z" && e.shiftKey) || key === "y") {
      if (historyIndex < historyStack.length - 1) {
        e.preventDefault();
        $("btnRedo").click();
      }
    }
  }
});

// Keep live code drawer synced as user changes any control
const controlsPanel = document.querySelector(".controls-panel");
controlsPanel.addEventListener("input", refreshCodeDrawer);
controlsPanel.addEventListener("change", refreshCodeDrawer);

// Navigation
document.querySelectorAll(".nav-btn").forEach((btn) => {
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
  await commitPdfChange(bytes, "client-onboarding-form.pdf", "Generate AcroForm", {
    preservePosition: false,
    clearOverlays: true,
  });
  switchTab("forms");
  await scanActiveForms();
});

$("btnSampleReport").addEventListener("click", async () => {
  const bytes = await bridge.renderLayout(TEMPLATES.sla);
  await commitPdfChange(bytes, "enterprise-sla-audit.pdf", "Generate SLA Report", {
    preservePosition: false,
    clearOverlays: true,
  });
  switchTab("inspect");
  await runInspect();
});

// Upload / Download / Drag-Drop
$("globalFileInput").addEventListener("change", async (e) => {
  const file = e.target.files?.[0];
  if (!file) return;
  await commitPdfChange(new Uint8Array(await file.arrayBuffer()), file.name, `Open ${file.name}`, {
    preservePosition: false,
    clearOverlays: true,
  });
  e.target.value = "";
});

$("btnDownloadActive").addEventListener("click", () => {
  if (!activePdfBytes) return;
  triggerDownload(activePdfBytes, activeFileName);
});

const dropzone = $("previewDropzone");
dropzone.addEventListener("dragover", (e) => {
  if (!e.dataTransfer?.types?.includes("Files")) return;
  e.preventDefault();
  dropzone.classList.add("drag-over");
});
dropzone.addEventListener("dragleave", (e) => {
  if (!dropzone.contains(e.relatedTarget)) {
    dropzone.classList.remove("drag-over");
  }
});
dropzone.addEventListener("drop", async (e) => {
  if (!e.dataTransfer?.files?.length) return;
  e.preventDefault();
  dropzone.classList.remove("drag-over");
  const file = e.dataTransfer.files[0];
  if (file) {
    await commitPdfChange(new Uint8Array(await file.arrayBuffer()), file.name, `Drop ${file.name}`, {
      preservePosition: false,
      clearOverlays: true,
    });
  }
});

// Tab 1: Redact + Audit + Interactive Region Redaction
$("btnAuditFakeRedactions").addEventListener("click", runFakeRedactionAudit);

$("btnToggleDrawBox").addEventListener("click", () => {
  setDrawBoxMode(!drawBoxMode, true);
});

$("btnClearStagedRegions").addEventListener("click", () => {
  viewer.clearStagedRegions();
  renderStagedRegions([]);
  refreshCodeDrawer();
});

$("btnRunRedact").addEventListener("click", async () => {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const patterns = Array.from(document.querySelectorAll(".pii-preset:checked")).map((c) => c.value);
  const custom = $("customRedactRegex").value.trim();
  if (custom) patterns.push(custom);

  const stagedRegions = (viewer.getStagedRegions() || []).map((r) => ({
    pageIndex: r.pageIndex,
    x: r.x,
    y: r.y,
    width: r.width,
    height: r.height,
  }));

  const scrubMetadata = $("chkScrubMeta").checked;
  const scrubAnnotations = $("chkScrubAnnotations").checked;
  const scrubFormFields = $("chkScrubFormFields").checked;
  const scrubOutlines = $("chkScrubOutlines").checked;
  const applyRedactAnnotations = $("chkApplyRedactAnnots").checked;

  const res = await bridge.redact(activePdfBytes, {
    patterns,
    regions: stagedRegions,
    scrubMetadata,
    scrubAnnotations,
    scrubFormFields,
    scrubOutlines,
    applyRedactAnnotations,
    replacementLabel: "[REDACTED]",
    drawBlackoutBar: true,
  });

  viewer.clearStagedRegions();
  renderStagedRegions([]);
  if (drawBoxMode) setDrawBoxMode(false, true);

  await commitPdfChange(
    res.pdfBytes,
    activeFileName.replace(/\.pdf$/i, "") + "-redacted.pdf",
    stagedRegions.length ? `Redact (${stagedRegions.length} region(s))` : "Glyph-Level Redaction",
    { preservePosition: true }
  );

  renderRedactionSummary(res, { scrubMetadata, regionCount: stagedRegions.length });

  // Automatically re-run fake-redaction audit to prove 0 leaks remain!
  await runFakeRedactionAudit();
});

// Tab 2: Live /ObjStm Optimizer
$("btnRunOptimize").addEventListener("click", runOptimize);
$("btnLoadOptimizeSample").addEventListener("click", async () => {
  const bytes = await bridge.renderLayout(TEMPLATES.sla);
  await commitPdfChange(bytes, "enterprise-sla-audit.pdf", "Generate SLA Report", {
    preservePosition: false,
    clearOverlays: true,
  });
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

// Tab 5: Compliance (PDF/A-2b & PDF/UA-1)
$("btnValidateCompliance").addEventListener("click", runComplianceValidation);
$("btnApplyPdfA2b").addEventListener("click", runApplyPdfA2b);

// Tab 6: Inspector
$("btnInspectNow").addEventListener("click", runInspect);

// Tab 7: Layout Studio
document.querySelectorAll(".chip[data-template]").forEach((btn) => {
  btn.addEventListener("click", async () => {
    const key = btn.dataset.template;
    $("layoutJsonEditor").value = JSON.stringify(TEMPLATES[key], null, 2);
    const bytes = await bridge.renderLayout(TEMPLATES[key]);
    await commitPdfChange(bytes, `${key}-sample.pdf`, `Compile ${key}`, {
      preservePosition: false,
      clearOverlays: true,
    });
  });
});

$("btnRenderLayout").addEventListener("click", async () => {
  try {
    const spec = JSON.parse($("layoutJsonEditor").value);
    const bytes = await bridge.renderLayout(spec);
    await commitPdfChange(bytes, "compiled-layout.pdf", "Compile Layout JSON", {
      preservePosition: false,
      clearOverlays: true,
    });
  } catch (err) {
    alert("Invalid JSON: " + err.message);
  }
});

// Tab 8: Lossless Merge & Visual Page Organizer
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
  const buffers = await Promise.all(files.map(async (f) => new Uint8Array(await f.arrayBuffer())));
  const merged = await bridge.merge(buffers, getMergeOpts(files.map((f) => f.name.replace(/\.pdf$/i, ""))));
  await commitPdfChange(merged, "lossless-merged.pdf", `Merge ${files.length} PDFs`, {
    preservePosition: false,
    clearOverlays: true,
  });
});

$("btnMergeDemoPair").addEventListener("click", async () => {
  const a = await bridge.generateSampleAcroForm();
  const b = await bridge.generateFakeRedactedSample();
  const merged = await bridge.merge([a, b], getMergeOpts(["Client Onboarding Form", "Leak Specimen"]));
  await commitPdfChange(merged, "lossless-merged-demo.pdf", "Lossless Merge Demo", {
    preservePosition: false,
    clearOverlays: true,
  });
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
  await commitPdfChange(
    res.pdfBytes,
    activeFileName.replace(/\.pdf$/i, "") + "-transformed.pdf",
    `Rotate ${deg}°`,
    { preservePosition: true }
  );
  const box = $("rotateResultBox");
  box.classList.remove("hidden");
  box.textContent = res.usedIncrementalSave
    ? `✅ INCREMENTAL SAVE USED: Preserved ${res.preservedOriginalBytes} original bytes byte-for-byte intact + appended ${res.appendedBytes} bytes (/Prev XRef).`
    : `✅ FULL REWRITE: Output ${res.pdfBytes.length} bytes.`;
});

// Tab 9: Incremental Stamp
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
  await commitPdfChange(
    res.pdfBytes,
    activeFileName.replace(/\.pdf$/i, "") + "-stamped.pdf",
    res.usedIncrementalSave ? "Incremental Stamp" : "Stamp",
    { preservePosition: true }
  );
  const box = $("stampResultBox");
  box.classList.remove("hidden");
  box.textContent = res.usedIncrementalSave
    ? `✅ INCREMENTAL SAVE (${bridge.lastElapsedMs} ms): Preserved ${res.preservedOriginalBytes} original bytes untouched + appended ${res.appendedBytes} bytes (/Prev XRef).`
    : `✅ FULL REWRITE (${bridge.lastElapsedMs} ms): Output ${res.pdfBytes.length} bytes.`;
});

// Tab 10: AcroForm Filler
$("btnScanForms").addEventListener("click", scanActiveForms);

$("btnApplyFormFill").addEventListener("click", async () => {
  const values = {};
  document.querySelectorAll(".form-val-input").forEach((inp) => {
    values[inp.dataset.field] = inp.value;
  });
  const flatten = $("chkFlattenForm").checked;
  const out = await bridge.fillForms(activePdfBytes, values, flatten);
  await commitPdfChange(
    out,
    activeFileName.replace(/\.pdf$/i, "") + (flatten ? "-flattened.pdf" : "-filled.pdf"),
    flatten ? "Flatten Forms" : "Fill Forms",
    { preservePosition: true }
  );
  await scanActiveForms();
});

// Tab 4 continued: External Sign Prep & Benchmark
$("btnPrepareSign").addEventListener("click", async () => {
  if (!activePdfBytes) return alert("Load or generate a PDF first.");
  const res = await bridge.prepareExternalSign(activePdfBytes, {
    signerName: $("signName").value,
    reason: $("signReason").value,
    location: "Client-Side Zero-Upload Worker",
  });
  await commitPdfChange(
    res.preparedPdfBytes,
    activeFileName.replace(/\.pdf$/i, "") + "-sign-ready.pdf",
    "Prepare Sign ByteRange",
    { preservePosition: true }
  );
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
