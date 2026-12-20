import { PageOverlayLayer } from "./overlay-layer.js";

const LOCAL_PDFJS_URL = new URL("../vendor/pdfjs/pdf.min.mjs", import.meta.url).href;
const LOCAL_WORKER_URL = new URL("../vendor/pdfjs/pdf.worker.min.mjs", import.meta.url).href;
const CDN_PDFJS_BASE = "https://cdn.jsdelivr.net/npm/pdfjs-dist@4.10.38/build";
const CDN_PDFJS_URL = `${CDN_PDFJS_BASE}/pdf.min.mjs`;
const CDN_WORKER_URL = `${CDN_PDFJS_BASE}/pdf.worker.min.mjs`;

const ZOOM_STEPS = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 2.5, 3.0];
const MIN_SCALE = 0.25;
const MAX_SCALE = 4.0;
const EAGER_DIMENSION_PAGE_LIMIT = 30;

let cachedPdfJs = null;
let pdfJsLoadPromise = null;

/**
 * Lazily and resiliently load `pdfjs-dist`:
 * 1. Probe local vendored `../vendor/pdfjs/pdf.min.mjs`
 * 2. Fall back to jsDelivr CDN (`pdfjs-dist@4.10.38`)
 * 3. Return `null` if both fail (e.g., offline), allowing clean iframe fallback.
 */
async function loadPdfJs() {
  if (cachedPdfJs) return cachedPdfJs;
  if (pdfJsLoadPromise) return pdfJsLoadPromise;

  pdfJsLoadPromise = (async () => {
    const candidates = [
      { libUrl: LOCAL_PDFJS_URL, workerUrl: LOCAL_WORKER_URL },
      { libUrl: CDN_PDFJS_URL, workerUrl: CDN_WORKER_URL },
    ];

    for (const { libUrl, workerUrl } of candidates) {
      try {
        const mod = await import(/* @vite-ignore */ libUrl);
        if (mod && typeof mod.getDocument === "function") {
          if (mod.GlobalWorkerOptions) {
            mod.GlobalWorkerOptions.workerSrc = workerUrl;
          }
          cachedPdfJs = mod;
          return mod;
        }
      } catch {
        // Try next candidate
      }
    }
    // Allow future retry if network returns later
    pdfJsLoadPromise = null;
    return null;
  })();

  return pdfJsLoadPromise;
}

function clamp(val, min, max) {
  return Math.min(Math.max(val, min), max);
}

/**
 * Interactive HiDPI PDF.js canvas viewer with lazy page rendering,
 * fake-redaction leak overlays, drag-to-draw region redaction, AcroForm highlights,
 * in-viewer password prompt, and resilient browser iframe fallback.
 */
export class PdfCanvasViewer {
  /**
   * @param {object} options
   * @param {HTMLElement} options.containerEl
   * @param {HTMLElement | null} [options.toolbarEl]
   * @param {HTMLIFrameElement | null} [options.iframeFallbackEl]
   * @param {(pageIndex: number, pageCount: number) => void} [options.onPageChange]
   * @param {(regions: Array<{ id: string, pageIndex: number, x: number, y: number, width: number, height: number }>) => void} [options.onRegionChange]
   * @param {(leak: object) => void} [options.onLeakExcise]
   * @param {(field: object) => void} [options.onFormFieldClick]
   * @param {(password: string) => void} [options.onPasswordSubmit]
   * @param {(mode: "pdfjs" | "iframe") => void} [options.onRendererChange]
   * @param {(mode: "pan" | "redact-box") => void} [options.onModeChange]
   */
  constructor({
    containerEl,
    toolbarEl = null,
    iframeFallbackEl = null,
    onPageChange = null,
    onRegionChange = null,
    onLeakExcise = null,
    onFormFieldClick = null,
    onPasswordSubmit = null,
    onRendererChange = null,
    onModeChange = null,
  }) {
    if (!containerEl) {
      throw new Error("PdfCanvasViewer requires a containerEl.");
    }

    this.containerEl = containerEl;
    this.toolbarEl = toolbarEl;
    this.iframeFallbackEl = iframeFallbackEl;

    this._onPageChange = onPageChange;
    this._onRegionChange = onRegionChange;
    this._onLeakExcise = onLeakExcise;
    this._onFormFieldClick = onFormFieldClick;
    this._onPasswordSubmit = onPasswordSubmit;
    this._onRendererChange = onRendererChange;
    this._onModeChange = onModeChange;

    this._pdfDoc = null;
    this._pageCount = 0;
    this._currentPage = 0;
    this._rendererMode = "pdfjs";
    this._mode = "pan";
    this._zoomMode = "fit-width";
    this._scale = 1.0;

    this._leakFindings = [];
    this._leaksVisible = true;
    this._formFields = [];
    this._stagedRegions = [];
    this._nextRegionSeq = 1;

    this._pageSlots = [];
    this._visibleRatios = new Map();
    this._loadSeq = 0;
    this._destroyed = false;
    this._fallbackBlobUrl = null;
    this._lastRawBytes = null;
    this._resizeTimer = null;

    // Build scrollable canvas stage inside containerEl
    this._stageEl = document.createElement("div");
    this._stageEl.className = "pdfv-stage";
    this._pagesEl = document.createElement("div");
    this._pagesEl.className = "pdfv-pages";
    this._stageEl.appendChild(this._pagesEl);
    this.containerEl.appendChild(this._stageEl);

    // Build toolbar controls if toolbarEl is provided
    this._tb = null;
    if (this.toolbarEl) {
      this._buildToolbar();
    }

    // Intersection observers for lazy rendering & active page tracking
    this._renderObserver = typeof IntersectionObserver !== "undefined"
      ? new IntersectionObserver(
          (entries) => {
            for (const entry of entries) {
              if (!entry.isIntersecting) continue;
              const idx = Number(entry.target.dataset.pageIndex);
              if (Number.isInteger(idx)) {
                this._renderPageSlot(idx);
              }
            }
          },
          { root: this._stageEl, rootMargin: "600px 0px", threshold: 0.01 },
        )
      : null;

    this._pageTrackerObserver = typeof IntersectionObserver !== "undefined"
      ? new IntersectionObserver(
          (entries) => {
            for (const entry of entries) {
              const idx = Number(entry.target.dataset.pageIndex);
              if (!Number.isInteger(idx)) continue;
              if (entry.isIntersecting) {
                this._visibleRatios.set(idx, entry.intersectionRatio);
              } else {
                this._visibleRatios.delete(idx);
              }
            }
            this._updateCurrentPageFromVisibility();
          },
          {
            root: this._stageEl,
            threshold: [0, 0.15, 0.3, 0.5, 0.75, 1.0],
          },
        )
      : null;

    this._resizeObserver = typeof ResizeObserver !== "undefined"
      ? new ResizeObserver(() => {
          if (this._destroyed || !this._pdfDoc) return;
          if (this._zoomMode !== "fit-width" && this._zoomMode !== "fit-page") return;
          clearTimeout(this._resizeTimer);
          this._resizeTimer = setTimeout(() => {
            if (!this._destroyed && this._pdfDoc) {
              this._applyZoomLayout(true);
            }
          }, 120);
        })
      : null;

    if (this._resizeObserver) {
      this._resizeObserver.observe(this._stageEl);
    }

    this._syncToolbarState();
  }

  _buildToolbar() {
    this.toolbarEl.textContent = "";
    this.toolbarEl.classList.add("pdfv-toolbar");

    const navGroup = document.createElement("div");
    navGroup.className = "pdfv-toolbar-group";

    const btnPrev = document.createElement("button");
    btnPrev.type = "button";
    btnPrev.className = "pdfv-tb-btn";
    btnPrev.textContent = "‹";
    btnPrev.title = "Previous page";
    btnPrev.setAttribute("aria-label", "Previous page");
    btnPrev.addEventListener("click", () => this.scrollToPage(this._currentPage - 1));

    const pageInput = document.createElement("input");
    pageInput.type = "number";
    pageInput.min = "1";
    pageInput.value = "1";
    pageInput.className = "pdfv-page-input";
    pageInput.setAttribute("aria-label", "Current page");
    pageInput.addEventListener("change", () => {
      const target = parseInt(pageInput.value, 10);
      if (Number.isFinite(target) && this._pageCount > 0) {
        this.scrollToPage(clamp(target - 1, 0, this._pageCount - 1));
      } else {
        this._syncToolbarState();
      }
    });
    pageInput.addEventListener("keydown", (e) => {
      if (e.key === "Enter") {
        pageInput.blur();
      }
    });

    const pageCountEl = document.createElement("span");
    pageCountEl.className = "pdfv-page-total";
    pageCountEl.textContent = "/ 0";

    const btnNext = document.createElement("button");
    btnNext.type = "button";
    btnNext.className = "pdfv-tb-btn";
    btnNext.textContent = "›";
    btnNext.title = "Next page";
    btnNext.setAttribute("aria-label", "Next page");
    btnNext.addEventListener("click", () => this.scrollToPage(this._currentPage + 1));

    navGroup.append(btnPrev, pageInput, pageCountEl, btnNext);

    const zoomGroup = document.createElement("div");
    zoomGroup.className = "pdfv-toolbar-group";

    const btnZoomOut = document.createElement("button");
    btnZoomOut.type = "button";
    btnZoomOut.className = "pdfv-tb-btn";
    btnZoomOut.textContent = "−";
    btnZoomOut.title = "Zoom out";
    btnZoomOut.setAttribute("aria-label", "Zoom out");
    btnZoomOut.addEventListener("click", () => this.zoomOut());

    const zoomReadout = document.createElement("span");
    zoomReadout.className = "pdfv-zoom-label";
    zoomReadout.textContent = "100%";

    const btnZoomIn = document.createElement("button");
    btnZoomIn.type = "button";
    btnZoomIn.className = "pdfv-tb-btn";
    btnZoomIn.textContent = "+";
    btnZoomIn.title = "Zoom in";
    btnZoomIn.setAttribute("aria-label", "Zoom in");
    btnZoomIn.addEventListener("click", () => this.zoomIn());

    const btnFitWidth = document.createElement("button");
    btnFitWidth.type = "button";
    btnFitWidth.className = "pdfv-tb-btn";
    btnFitWidth.textContent = "Fit W";
    btnFitWidth.title = "Fit page width";
    btnFitWidth.addEventListener("click", () => this.setZoom("fit-width"));

    const btnFitPage = document.createElement("button");
    btnFitPage.type = "button";
    btnFitPage.className = "pdfv-tb-btn";
    btnFitPage.textContent = "Fit P";
    btnFitPage.title = "Fit full page";
    btnFitPage.addEventListener("click", () => this.setZoom("fit-page"));

    zoomGroup.append(btnZoomOut, zoomReadout, btnZoomIn, btnFitWidth, btnFitPage);

    const toolsGroup = document.createElement("div");
    toolsGroup.className = "pdfv-toolbar-group";

    const btnDrawMode = document.createElement("button");
    btnDrawMode.type = "button";
    btnDrawMode.className = "pdfv-tb-btn pdfv-tb-draw";
    btnDrawMode.dataset.role = "draw-toggle";
    btnDrawMode.textContent = "Draw Box";
    btnDrawMode.title = "Draw a redaction box directly on the PDF page";
    btnDrawMode.setAttribute("aria-pressed", "false");
    btnDrawMode.addEventListener("click", () => {
      this.setMode(this._mode === "redact-box" ? "pan" : "redact-box");
    });

    const btnLeakToggle = document.createElement("button");
    btnLeakToggle.type = "button";
    btnLeakToggle.className = "pdfv-tb-btn pdfv-tb-leaks";
    btnLeakToggle.dataset.role = "leak-toggle";
    btnLeakToggle.title = "Toggle fake-redaction leak overlay boxes";
    btnLeakToggle.setAttribute("aria-pressed", "true");
    btnLeakToggle.textContent = "Leaks";
    const leakCountBadge = document.createElement("span");
    leakCountBadge.className = "pdfv-leak-count-badge is-hidden";
    leakCountBadge.textContent = "0";
    btnLeakToggle.appendChild(leakCountBadge);
    btnLeakToggle.addEventListener("click", () => {
      this._leaksVisible = !this._leaksVisible;
      for (const slot of this._pageSlots) {
        slot.overlay?.setLeaksVisible(this._leaksVisible);
      }
      this._syncToolbarState();
    });

    toolsGroup.append(btnDrawMode, btnLeakToggle);

    const rendererBadge = document.createElement("span");
    rendererBadge.className = "pdfv-renderer-badge";
    rendererBadge.textContent = "PDF.js Canvas";

    this.toolbarEl.append(navGroup, zoomGroup, toolsGroup, rendererBadge);

    this._tb = {
      btnPrev,
      pageInput,
      pageCountEl,
      btnNext,
      btnZoomOut,
      zoomReadout,
      btnZoomIn,
      btnFitWidth,
      btnFitPage,
      btnDrawMode,
      btnLeakToggle,
      leakCountBadge,
      rendererBadge,
    };
  }

  _syncToolbarState() {
    if (!this._tb) return;
    const isCanvas = this._rendererMode === "pdfjs" && Boolean(this._pdfDoc);
    const count = this._pageCount;

    this._tb.pageInput.disabled = !isCanvas || count === 0;
    this._tb.pageInput.max = String(Math.max(1, count));
    this._tb.pageInput.value = count > 0 ? String(this._currentPage + 1) : "0";
    this._tb.pageCountEl.textContent = `/ ${count}`;

    this._tb.btnPrev.disabled = !isCanvas || this._currentPage <= 0;
    this._tb.btnNext.disabled = !isCanvas || this._currentPage >= count - 1;

    this._tb.btnZoomOut.disabled = !isCanvas || this._scale <= MIN_SCALE + 0.01;
    this._tb.btnZoomIn.disabled = !isCanvas || this._scale >= MAX_SCALE - 0.01;
    this._tb.btnFitWidth.disabled = !isCanvas;
    this._tb.btnFitPage.disabled = !isCanvas;
    this._tb.btnFitWidth.classList.toggle("active", isCanvas && this._zoomMode === "fit-width");
    this._tb.btnFitPage.classList.toggle("active", isCanvas && this._zoomMode === "fit-page");
    this._tb.zoomReadout.textContent = `${Math.round(this._scale * 100)}%`;

    const drawActive = isCanvas && this._mode === "redact-box";
    this._tb.btnDrawMode.disabled = !isCanvas;
    this._tb.btnDrawMode.classList.toggle("active", drawActive);
    this._tb.btnDrawMode.setAttribute("aria-pressed", String(drawActive));

    const leakCount = this._leakFindings.length;
    this._tb.btnLeakToggle.disabled = !isCanvas;
    this._tb.btnLeakToggle.classList.toggle("active", isCanvas && this._leaksVisible && leakCount > 0);
    this._tb.btnLeakToggle.setAttribute("aria-pressed", String(this._leaksVisible));
    this._tb.leakCountBadge.textContent = String(leakCount);
    this._tb.leakCountBadge.classList.toggle("is-hidden", leakCount === 0);

    this._tb.rendererBadge.textContent =
      this._rendererMode === "pdfjs" ? "PDF.js Canvas" : "Browser Fallback";
    this._tb.rendererBadge.classList.toggle("is-fallback", this._rendererMode !== "pdfjs");
  }

  /**
   * Load and render a PDF byte buffer.
   * Always copies `uint8Array` via `.slice()` before handing to PDF.js so the
   * caller's ArrayBuffer is never detached or mutated.
   *
   * @param {Uint8Array} uint8Array
   * @param {{ preservePosition?: boolean, password?: string | null }} [options]
   * @returns {Promise<{ pageCount: number, rendererMode: "pdfjs" | "iframe", needsPassword?: boolean }>}
   */
  async loadPdf(uint8Array, { preservePosition = true, password = null } = {}) {
    if (this._destroyed) {
      return { pageCount: 0, rendererMode: this._rendererMode };
    }
    if (!uint8Array || uint8Array.byteLength === 0) {
      this._clearPages();
      return { pageCount: 0, rendererMode: this._rendererMode };
    }

    const loadId = ++this._loadSeq;
    const safeCopy = uint8Array instanceof Uint8Array
      ? uint8Array.slice()
      : new Uint8Array(uint8Array);
    this._lastRawBytes = safeCopy;

    const savedScroll = preservePosition
      ? {
          top: this._stageEl.scrollTop,
          left: this._stageEl.scrollLeft,
          page: this._currentPage,
        }
      : null;

    const pdfjsLib = await loadPdfJs();
    if (loadId !== this._loadSeq || this._destroyed) {
      return { pageCount: this._pageCount, rendererMode: this._rendererMode };
    }

    if (!pdfjsLib) {
      return this._activateIframeFallback(safeCopy);
    }

    // Pass a fresh .slice() copy because PDF.js transfers/detaches data to its worker
    const docParams = { data: safeCopy.slice() };
    if (password != null && password !== "") {
      docParams.password = password;
    }

    let loadingTask;
    let newDoc;
    try {
      loadingTask = pdfjsLib.getDocument(docParams);
      newDoc = await loadingTask.promise;
    } catch (err) {
      if (loadId !== this._loadSeq || this._destroyed) {
        return { pageCount: this._pageCount, rendererMode: this._rendererMode };
      }

      if (err && err.name === "PasswordException") {
        await this._destroyPdfDoc();
        this._clearPages();
        this._hideIframeFallback();
        this._setRendererMode("pdfjs");
        const isIncorrect = err.code === 2;
        this._renderPasswordPrompt(isIncorrect);
        this._syncToolbarState();
        return { pageCount: 0, rendererMode: "pdfjs", needsPassword: true };
      }

      // Non-password PDF.js error (e.g. worker blocked/offline): degrade cleanly to iframe
      return this._activateIframeFallback(safeCopy);
    }

    if (loadId !== this._loadSeq || this._destroyed) {
      try {
        await newDoc.destroy();
      } catch {
        // Ignore
      }
      return { pageCount: this._pageCount, rendererMode: this._rendererMode };
    }

    await this._destroyPdfDoc();
    this._pdfDoc = newDoc;
    this._pageCount = newDoc.numPages || 0;
    this._hideIframeFallback();
    this._setRendererMode("pdfjs");

    await this._buildPageSlots(loadId);
    if (loadId !== this._loadSeq || this._destroyed) {
      return { pageCount: this._pageCount, rendererMode: this._rendererMode };
    }

    this._applyZoomLayout(false);

    if (savedScroll) {
      const maxScrollTop = Math.max(0, this._stageEl.scrollHeight - this._stageEl.clientHeight);
      this._stageEl.scrollTop = clamp(savedScroll.top, 0, maxScrollTop);
      this._stageEl.scrollLeft = Math.max(0, savedScroll.left);
      this._currentPage = clamp(savedScroll.page, 0, Math.max(0, this._pageCount - 1));
    } else {
      this._stageEl.scrollTop = 0;
      this._stageEl.scrollLeft = 0;
      this._currentPage = 0;
    }

    // Eagerly render current page and immediate neighbors so initial paint is instant
    this._renderNearbyPages(this._currentPage);
    this._syncToolbarState();
    this._onPageChange?.(this._currentPage, this._pageCount);

    return { pageCount: this._pageCount, rendererMode: "pdfjs" };
  }

  _setRendererMode(mode) {
    if (this._rendererMode !== mode) {
      this._rendererMode = mode;
      this._onRendererChange?.(mode);
    }
  }

  _activateIframeFallback(bytes) {
    this._destroyPdfDoc();
    this._clearPages();
    this._pageCount = 0;
    this._currentPage = 0;
    this._stageEl.style.display = "none";

    if (this.iframeFallbackEl) {
      if (this._fallbackBlobUrl) {
        URL.revokeObjectURL(this._fallbackBlobUrl);
      }
      const blob = new Blob([bytes.slice()], { type: "application/pdf" });
      this._fallbackBlobUrl = URL.createObjectURL(blob);
      this.iframeFallbackEl.src = this._fallbackBlobUrl;
      this.iframeFallbackEl.style.display = "block";
    }

    this._setRendererMode("iframe");
    this._syncToolbarState();
    return { pageCount: 0, rendererMode: "iframe" };
  }

  _hideIframeFallback() {
    this._stageEl.style.display = "";
    if (this.iframeFallbackEl) {
      this.iframeFallbackEl.style.display = "none";
      this.iframeFallbackEl.removeAttribute("src");
    }
    if (this._fallbackBlobUrl) {
      URL.revokeObjectURL(this._fallbackBlobUrl);
      this._fallbackBlobUrl = null;
    }
  }

  _renderPasswordPrompt(incorrectPassword = false) {
    this._pagesEl.textContent = "";

    const wrap = document.createElement("div");
    wrap.className = "pdfv-password-wrap";

    const card = document.createElement("form");
    card.className = "pdfv-password-card";
    card.innerHTML = `
      <div class="pdfv-password-icon" aria-hidden="true">
        <svg width="26" height="26" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round">
          <rect x="4" y="11" width="16" height="10" rx="2"></rect>
          <path d="M8 11V7a4 4 0 0 1 8 0v4"></path>
        </svg>
      </div>
      <h3>Encrypted PDF</h3>
      <p>This document is password-protected. Enter the user or owner password to preview it locally.</p>
    `;

    const inputRow = document.createElement("div");
    inputRow.className = "pdfv-password-row";

    const input = document.createElement("input");
    input.type = "password";
    input.className = "pdfv-password-input";
    input.placeholder = "Enter PDF password";
    input.autocomplete = "current-password";
    input.required = true;

    const btn = document.createElement("button");
    btn.type = "submit";
    btn.className = "pdfv-password-btn";
    btn.textContent = "Unlock";

    inputRow.append(input, btn);
    card.appendChild(inputRow);

    if (incorrectPassword) {
      const errEl = document.createElement("div");
      errEl.className = "pdfv-password-error";
      errEl.textContent = "Incorrect password. Please try again.";
      card.appendChild(errEl);
    }

    card.addEventListener("submit", (e) => {
      e.preventDefault();
      const pwd = input.value;
      if (!pwd) return;
      if (this._onPasswordSubmit) {
        this._onPasswordSubmit(pwd);
      } else if (this._lastRawBytes) {
        this.loadPdf(this._lastRawBytes, { preservePosition: false, password: pwd });
      }
    });

    wrap.appendChild(card);
    this._pagesEl.appendChild(wrap);
    queueMicrotask(() => input.focus());
  }

  async _buildPageSlots(loadId) {
    this._clearPages();
    if (!this._pdfDoc || this._pageCount === 0) return;

    // Inspect page 1 for fallback default geometry
    const firstPage = await this._pdfDoc.getPage(1);
    if (loadId !== this._loadSeq || this._destroyed) return;
    const defaultVp = firstPage.getViewport({ scale: 1 });

    const eagerPages = new Map([[0, { page: firstPage, baseVp: defaultVp }]]);
    if (this._pageCount <= EAGER_DIMENSION_PAGE_LIMIT) {
      const rest = await Promise.all(
        Array.from({ length: this._pageCount - 1 }, (_, i) =>
          this._pdfDoc.getPage(i + 2).then((p) => [i + 1, { page: p, baseVp: p.getViewport({ scale: 1 }) }]),
        ),
      );
      if (loadId !== this._loadSeq || this._destroyed) return;
      for (const [idx, info] of rest) {
        eagerPages.set(idx, info);
      }
    }

    for (let i = 0; i < this._pageCount; i++) {
      const info = eagerPages.get(i);
      const wrapEl = document.createElement("div");
      wrapEl.className = "pdfv-page-wrap";
      wrapEl.dataset.pageIndex = String(i);

      const surfaceEl = document.createElement("div");
      surfaceEl.className = "pdfv-page-surface";

      const canvasEl = document.createElement("canvas");
      canvasEl.className = "pdfv-page-canvas";
      surfaceEl.appendChild(canvasEl);

      const overlay = new PageOverlayLayer({
        pageIndex: i,
        containerEl: surfaceEl,
        viewport: null,
        onLeakExcise: (leak) => this._onLeakExcise?.(leak),
        onRegionAdded: (region) => this._handleRegionAdded(region),
        onRegionRemoved: (id) => this.removeStagedRegion(id),
        onFormFieldClick: (field) => this._onFormFieldClick?.(field),
      });
      overlay.setDrawMode(this._mode === "redact-box");
      overlay.setLeaksVisible(this._leaksVisible);

      const labelEl = document.createElement("div");
      labelEl.className = "pdfv-page-label";
      labelEl.textContent = `Page ${i + 1}`;

      wrapEl.append(surfaceEl, labelEl);
      this._pagesEl.appendChild(wrapEl);

      const slot = {
        pageIndex: i,
        wrapEl,
        surfaceEl,
        canvasEl,
        overlay,
        page: info?.page || null,
        baseVp: info?.baseVp || defaultVp,
        viewport: null,
        renderedScale: null,
        renderTask: null,
      };
      this._pageSlots.push(slot);

      this._renderObserver?.observe(wrapEl);
      this._pageTrackerObserver?.observe(wrapEl);
    }
  }

  _computeEffectiveScale() {
    if (!this._pageSlots.length) return this._scale;

    if (typeof this._zoomMode === "number") {
      return clamp(this._zoomMode, MIN_SCALE, MAX_SCALE);
    }

    const refSlot = this._pageSlots[clamp(this._currentPage, 0, this._pageSlots.length - 1)] || this._pageSlots[0];
    const baseW = refSlot.baseVp?.width || 595.28;
    const baseH = refSlot.baseVp?.height || 841.89;

    const stageW = this._stageEl.clientWidth > 60 ? this._stageEl.clientWidth : 640;
    const stageH = this._stageEl.clientHeight > 60 ? this._stageEl.clientHeight : 800;
    const availW = Math.max(180, stageW - 40);
    const availH = Math.max(180, stageH - 56);

    if (this._zoomMode === "fit-page") {
      return clamp(Math.min(availW / baseW, availH / baseH), MIN_SCALE, MAX_SCALE);
    }
    // Default: fit-width
    return clamp(availW / baseW, MIN_SCALE, MAX_SCALE);
  }

  _applyZoomLayout(reRenderVisible = true) {
    if (!this._pageSlots.length) return;

    const prevScrollHeight = this._stageEl.scrollHeight || 1;
    const prevRatio = this._stageEl.scrollTop / prevScrollHeight;

    const scale = this._computeEffectiveScale();
    this._scale = scale;

    for (const slot of this._pageSlots) {
      this._cancelSlotRender(slot);
      slot.renderedScale = null;

      const vp = slot.page
        ? slot.page.getViewport({ scale })
        : {
            width: slot.baseVp.width * scale,
            height: slot.baseVp.height * scale,
            scale,
            rotation: slot.baseVp.rotation || 0,
            viewBox: slot.baseVp.viewBox,
          };

      slot.viewport = vp;
      slot.surfaceEl.style.width = `${vp.width}px`;
      slot.surfaceEl.style.height = `${vp.height}px`;
      slot.canvasEl.style.width = `${vp.width}px`;
      slot.canvasEl.style.height = `${vp.height}px`;

      slot.overlay.setViewport(vp);
      slot.overlay.setLeaks(this._leakFindings);
      slot.overlay.setStagedRegions(this._stagedRegions);
      slot.overlay.setFormFields(this._formFields);
    }

    if (reRenderVisible) {
      const nextScrollHeight = this._stageEl.scrollHeight || 1;
      this._stageEl.scrollTop = Math.round(prevRatio * nextScrollHeight);
      this._renderNearbyPages(this._currentPage);
    }

    this._syncToolbarState();
  }

  _renderNearbyPages(centerPage) {
    if (!this._pageSlots.length) return;
    const start = Math.max(0, centerPage - 1);
    const end = Math.min(this._pageSlots.length - 1, centerPage + 2);
    for (let i = start; i <= end; i++) {
      this._renderPageSlot(i);
    }
  }

  async _renderPageSlot(pageIndex) {
    const slot = this._pageSlots[pageIndex];
    if (!slot || !this._pdfDoc || this._destroyed) return;

    const targetScale = this._scale;
    if (slot.renderedScale === targetScale && !slot.renderTask) return;

    this._cancelSlotRender(slot);

    const loadId = this._loadSeq;
    try {
      if (!slot.page) {
        const page = await this._pdfDoc.getPage(pageIndex + 1);
        if (loadId !== this._loadSeq || this._destroyed) return;
        slot.page = page;
        slot.baseVp = page.getViewport({ scale: 1 });
      }

      const vp = slot.page.getViewport({ scale: targetScale });
      slot.viewport = vp;
      slot.surfaceEl.style.width = `${vp.width}px`;
      slot.surfaceEl.style.height = `${vp.height}px`;
      slot.canvasEl.style.width = `${vp.width}px`;
      slot.canvasEl.style.height = `${vp.height}px`;

      const dpr = Math.min(window.devicePixelRatio || 1, 3);
      const backingW = Math.max(1, Math.floor(vp.width * dpr));
      const backingH = Math.max(1, Math.floor(vp.height * dpr));
      if (slot.canvasEl.width !== backingW || slot.canvasEl.height !== backingH) {
        slot.canvasEl.width = backingW;
        slot.canvasEl.height = backingH;
      }

      const ctx = slot.canvasEl.getContext("2d", { alpha: false });
      if (!ctx) return;

      const renderTask = slot.page.render({
        canvasContext: ctx,
        viewport: vp,
        transform: dpr !== 1 ? [dpr, 0, 0, dpr, 0, 0] : undefined,
      });
      slot.renderTask = renderTask;

      await renderTask.promise;
      if (loadId !== this._loadSeq || this._destroyed) return;
      slot.renderTask = null;
      slot.renderedScale = targetScale;

      slot.overlay.setViewport(vp);
      slot.overlay.setLeaks(this._leakFindings);
      slot.overlay.setStagedRegions(this._stagedRegions);
      slot.overlay.setFormFields(this._formFields);
    } catch (err) {
      slot.renderTask = null;
      if (err?.name === "RenderingCancelledException") return;
      // Non-fatal render error on individual page
    }
  }

  _cancelSlotRender(slot) {
    if (slot.renderTask) {
      try {
        slot.renderTask.cancel();
      } catch {
        // Ignore
      }
      slot.renderTask = null;
    }
  }

  _updateCurrentPageFromVisibility() {
    if (this._visibleRatios.size === 0) return;
    let bestPage = this._currentPage;
    let bestRatio = -1;
    for (const [idx, ratio] of this._visibleRatios.entries()) {
      if (ratio > bestRatio || (ratio === bestRatio && idx < bestPage)) {
        bestRatio = ratio;
        bestPage = idx;
      }
    }
    if (bestPage !== this._currentPage) {
      this._currentPage = bestPage;
      this._syncToolbarState();
      this._onPageChange?.(this._currentPage, this._pageCount);
    }
  }

  _handleRegionAdded({ pageIndex, x, y, width, height }) {
    const id = `region-${this._nextRegionSeq++}`;
    this._stagedRegions.push({ id, pageIndex, x, y, width, height });
    const slot = this._pageSlots[pageIndex];
    slot?.overlay.setStagedRegions(this._stagedRegions);
    this._onRegionChange?.(this.getStagedRegions());
  }

  /**
   * Switch interaction mode between `"pan"` and `"redact-box"`.
   * @param {"pan" | "redact-box"} mode
   */
  setMode(mode) {
    const normalized = mode === "redact-box" ? "redact-box" : "pan";
    if (this._mode === normalized) return;
    this._mode = normalized;
    const drawEnabled = normalized === "redact-box";
    for (const slot of this._pageSlots) {
      slot.overlay.setDrawMode(drawEnabled);
    }
    this._syncToolbarState();
    this._onModeChange?.(normalized);
    this.containerEl.dispatchEvent(
      new CustomEvent("pdfv-mode-change", { detail: { mode: normalized } }),
    );
  }

  /**
   * Display fake-redaction leak findings across pages.
   * @param {Array<{ pageIndex: number, leakedText: string, textRect?: number[] | object, coverRect?: number[] | object, reason?: string }>} findings
   */
  setLeakFindings(findings) {
    this._leakFindings = Array.isArray(findings) ? [...findings] : [];
    if (this._leakFindings.length > 0) {
      this._leaksVisible = true;
    }
    for (const slot of this._pageSlots) {
      slot.overlay.setLeaksVisible(this._leaksVisible);
      slot.overlay.setLeaks(this._leakFindings);
    }
    this._syncToolbarState();
  }

  /**
   * Highlight AcroForm fields across pages.
   * @param {Array<{ name: string, fieldType?: string, value?: string, rect?: number[] | object, pageIndex?: number }>} fields
   */
  setFormFields(fields) {
    this._formFields = Array.isArray(fields) ? [...fields] : [];
    for (const slot of this._pageSlots) {
      slot.overlay.setFormFields(this._formFields);
    }
  }

  /**
   * Return a shallow copy of all currently staged redaction regions.
   * @returns {Array<{ id: string, pageIndex: number, x: number, y: number, width: number, height: number }>}
   */
  getStagedRegions() {
    return this._stagedRegions.map((r) => ({ ...r }));
  }

  /**
   * Remove all staged redaction regions.
   */
  clearStagedRegions() {
    if (this._stagedRegions.length === 0) return;
    this._stagedRegions = [];
    for (const slot of this._pageSlots) {
      slot.overlay.setStagedRegions([]);
    }
    this._onRegionChange?.([]);
  }

  /**
   * Remove a single staged redaction region by id.
   * @param {string} id
   */
  removeStagedRegion(id) {
    const idx = this._stagedRegions.findIndex((r) => r.id === id);
    if (idx === -1) return;
    const [removed] = this._stagedRegions.splice(idx, 1);
    const slot = this._pageSlots[removed.pageIndex];
    slot?.overlay.setStagedRegions(this._stagedRegions);
    this._onRegionChange?.(this.getStagedRegions());
  }

  /**
   * Smoothly scroll to the given 0-based page index.
   * @param {number} pageIndex
   */
  scrollToPage(pageIndex) {
    if (!this._pageSlots.length) return;
    const clamped = clamp(Math.floor(pageIndex), 0, this._pageSlots.length - 1);
    const slot = this._pageSlots[clamped];
    if (!slot) return;

    this._currentPage = clamped;
    this._syncToolbarState();
    this._renderNearbyPages(clamped);
    slot.wrapEl.scrollIntoView({ behavior: "smooth", block: "start" });
    this._onPageChange?.(clamped, this._pageCount);
  }

  /**
   * Set zoom to `"fit-width"`, `"fit-page"`, or an explicit numeric scale factor.
   * @param {"fit-width" | "fit-page" | number} value
   */
  setZoom(value) {
    if (value === "fit-width" || value === "fit-page") {
      this._zoomMode = value;
    } else if (typeof value === "number" && Number.isFinite(value)) {
      this._zoomMode = clamp(value, MIN_SCALE, MAX_SCALE);
    } else {
      return;
    }
    this._applyZoomLayout(true);
  }

  /**
   * Step zoom up to the next comfortable magnification level.
   */
  zoomIn() {
    const next = ZOOM_STEPS.find((s) => s > this._scale + 0.04)
      ?? clamp(Math.round((this._scale + 0.25) * 100) / 100, MIN_SCALE, MAX_SCALE);
    this.setZoom(next);
  }

  /**
   * Step zoom down to the previous magnification level.
   */
  zoomOut() {
    const reversed = [...ZOOM_STEPS].reverse();
    const prev = reversed.find((s) => s < this._scale - 0.04)
      ?? clamp(Math.round((this._scale - 0.25) * 100) / 100, MIN_SCALE, MAX_SCALE);
    this.setZoom(prev);
  }

  /**
   * Return the active PDF.js document proxy, or `null` when unavailable.
   * @returns {object | null}
   */
  getPdfDocument() {
    return this._pdfDoc;
  }

  _clearPages() {
    this._visibleRatios.clear();
    for (const slot of this._pageSlots) {
      this._cancelSlotRender(slot);
      this._renderObserver?.unobserve(slot.wrapEl);
      this._pageTrackerObserver?.unobserve(slot.wrapEl);
      slot.overlay.destroy();
    }
    this._pageSlots = [];
    this._pagesEl.textContent = "";
  }

  async _destroyPdfDoc() {
    const doc = this._pdfDoc;
    this._pdfDoc = null;
    if (doc && typeof doc.destroy === "function") {
      try {
        await doc.destroy();
      } catch {
        // Ignore
      }
    }
  }

  /**
   * Clean up observers, render tasks, overlays, Blob URLs, and PDF.js resources.
   */
  destroy() {
    if (this._destroyed) return;
    this._destroyed = true;
    this._loadSeq++;
    clearTimeout(this._resizeTimer);
    this._clearPages();
    this._destroyPdfDoc();
    this._renderObserver?.disconnect();
    this._pageTrackerObserver?.disconnect();
    this._resizeObserver?.disconnect();
    if (this._fallbackBlobUrl) {
      URL.revokeObjectURL(this._fallbackBlobUrl);
      this._fallbackBlobUrl = null;
    }
    this._stageEl.remove();
    if (this.toolbarEl) {
      this.toolbarEl.textContent = "";
    }
  }
}
