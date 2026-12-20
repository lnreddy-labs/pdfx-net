import {
  pdfRectToViewportRect,
  viewportRectToPdfBox,
  normalizeRectPoints,
  leakRectToPdfBox,
} from "./coord-utils.js";

function round2(n) {
  return Math.round(n * 100) / 100;
}

function round1(n) {
  return Math.round(n * 10) / 10;
}

function isValidRectArray(rect) {
  if (!Array.isArray(rect) || rect.length < 4) return false;
  const [x1, y1, x2, y2] = rect.map(Number);
  if (![x1, y1, x2, y2].every(Number.isFinite)) return false;
  return Math.abs(x2 - x1) > 0.5 && Math.abs(y2 - y1) > 0.5;
}

function clamp(val, min, max) {
  return Math.min(Math.max(val, min), max);
}

/**
 * Interactive overlay layer mounted directly over a single rendered PDF page canvas
 * (`position: absolute; inset: 0`).
 *
 * Manages three distinct interactive sub-layers:
 *   1. AcroForm field highlights (subtle blue dashed outline + label pill)
 *   2. Fake-redaction leak boxes (pulsing red/amber outline + hover/click tooltip + Excise button)
 *   3. Interactive region redaction drawing & staged region boxes (pointer drag + live PDF readout)
 */
export class PageOverlayLayer {
  /**
   * @param {object} options
   * @param {number} options.pageIndex
   * @param {HTMLElement} options.containerEl
   * @param {object | null} [options.viewport]
   * @param {(leak: object) => void} [options.onLeakExcise]
   * @param {(region: { pageIndex: number, x: number, y: number, width: number, height: number }) => void} [options.onRegionAdded]
   * @param {(id: string) => void} [options.onRegionRemoved]
   * @param {(field: object) => void} [options.onFormFieldClick]
   */
  constructor({
    pageIndex,
    containerEl,
    viewport = null,
    onLeakExcise = null,
    onRegionAdded = null,
    onRegionRemoved = null,
    onFormFieldClick = null,
  }) {
    this.pageIndex = pageIndex;
    this.containerEl = containerEl;
    this.viewport = viewport;

    this._onLeakExcise = onLeakExcise;
    this._onRegionAdded = onRegionAdded;
    this._onRegionRemoved = onRegionRemoved;
    this._onFormFieldClick = onFormFieldClick;

    this._leaks = [];
    this._leaksVisible = true;
    this._stagedRegions = [];
    this._formFields = [];
    this._drawMode = false;
    this._dragState = null;

    this.rootEl = document.createElement("div");
    this.rootEl.className = "pdfv-overlay-layer";
    this.rootEl.dataset.pageIndex = String(pageIndex);

    this._formsLayer = document.createElement("div");
    this._formsLayer.className = "pdfv-layer-forms";

    this._leaksLayer = document.createElement("div");
    this._leaksLayer.className = "pdfv-layer-leaks";

    this._regionsLayer = document.createElement("div");
    this._regionsLayer.className = "pdfv-layer-regions";

    this.rootEl.append(this._formsLayer, this._leaksLayer, this._regionsLayer);
    this.containerEl.appendChild(this.rootEl);

    this._boundPointerDown = this._handlePointerDown.bind(this);
    this._boundPointerMove = this._handlePointerMove.bind(this);
    this._boundPointerUp = this._handlePointerUp.bind(this);
    this._boundPointerCancel = this._handlePointerCancel.bind(this);
    this._boundKeyDown = this._handleKeyDown.bind(this);
    this._boundDocClick = this._handleDocumentClick.bind(this);

    this._regionsLayer.addEventListener("pointerdown", this._boundPointerDown);
    this._regionsLayer.addEventListener("pointermove", this._boundPointerMove);
    this._regionsLayer.addEventListener("pointerup", this._boundPointerUp);
    this._regionsLayer.addEventListener("pointercancel", this._boundPointerCancel);
    document.addEventListener("keydown", this._boundKeyDown);
    document.addEventListener("click", this._boundDocClick);
  }

  /**
   * Update the PDF.js viewport (e.g., after zoom change) and re-project all overlays.
   * @param {object} viewport
   */
  setViewport(viewport) {
    this.viewport = viewport;
    this._renderAll();
  }

  /**
   * Render fake-redaction leak findings for this page.
   * Each leak may provide `coverRect` and/or `textRect` as `[x, y, width, height]` or `{ x, y, width, height }`.
   * @param {Array<object>} leaks
   */
  setLeaks(leaks) {
    const list = Array.isArray(leaks) ? leaks : [];
    this._leaks = list.filter(
      (item) => item && (item.pageIndex == null || item.pageIndex === this.pageIndex),
    );
    this._renderLeaks();
  }

  /**
   * Toggle visibility of the leak overlay layer without discarding findings.
   * @param {boolean} visible
   */
  setLeaksVisible(visible) {
    this._leaksVisible = Boolean(visible);
    this._leaksLayer.classList.toggle("is-hidden", !this._leaksVisible);
  }

  /**
   * Toggle interactive drag-to-draw redaction region mode.
   * @param {boolean} enabled
   */
  setDrawMode(enabled) {
    this._drawMode = Boolean(enabled);
    this.rootEl.classList.toggle("pdfv-draw-active", this._drawMode);
    if (!this._drawMode && this._dragState) {
      this._cancelDrag();
    }
  }

  /**
   * Render staged redaction regions for this page.
   * @param {Array<{ id: string, pageIndex: number, x: number, y: number, width: number, height: number }>} regions
   */
  setStagedRegions(regions) {
    const list = Array.isArray(regions) ? regions : [];
    this._stagedRegions = list.filter(
      (r) => r && (r.pageIndex == null || r.pageIndex === this.pageIndex),
    );
    this._renderStagedRegions();
  }

  /**
   * Render AcroForm field highlight boxes for this page.
   * @param {Array<{ name: string, fieldType?: string, value?: string, rect?: number[] | object, pageIndex?: number }>} fields
   */
  setFormFields(fields) {
    const list = Array.isArray(fields) ? fields : [];
    this._formFields = list.filter((f) => {
      if (!f) return false;
      const targetPage = f.pageIndex ?? 0;
      return targetPage === this.pageIndex;
    });
    this._renderFormFields();
  }

  _renderAll() {
    this._renderFormFields();
    this._renderLeaks();
    this._renderStagedRegions();
  }

  _renderLeaks() {
    this._leaksLayer.textContent = "";
    this._leaksLayer.classList.toggle("is-hidden", !this._leaksVisible);
    if (!this.viewport || this._leaks.length === 0) return;

    const vpWidth = this.viewport.width || 600;

    for (const leak of this._leaks) {
      const box = leakRectToPdfBox(leak.coverRect) ?? leakRectToPdfBox(leak.textRect);
      if (!box) continue;

      let rect;
      try {
        rect = pdfRectToViewportRect(box, this.viewport);
      } catch {
        continue;
      }

      const el = document.createElement("div");
      el.className = "pdfv-leak-box";
      el.tabIndex = 0;
      el.setAttribute("role", "button");
      el.setAttribute("aria-label", `Fake redaction leak: ${leak.leakedText || "hidden text"}`);
      el.style.left = `${rect.left}px`;
      el.style.top = `${rect.top}px`;
      el.style.width = `${Math.max(rect.width, 10)}px`;
      el.style.height = `${Math.max(rect.height, 10)}px`;

      const tooltip = document.createElement("div");
      tooltip.className = "pdfv-leak-tooltip";
      if (rect.top < 110) tooltip.classList.add("tooltip-below");
      if (rect.left > vpWidth * 0.55) tooltip.classList.add("tooltip-align-right");

      const header = document.createElement("div");
      header.className = "pdfv-leak-tooltip-head";

      const badge = document.createElement("span");
      badge.className = "pdfv-leak-badge";
      badge.textContent = "LEAK DETECTED";

      const exciseBtn = document.createElement("button");
      exciseBtn.type = "button";
      exciseBtn.className = "pdfv-leak-excise-btn";
      exciseBtn.textContent = "Excise";
      exciseBtn.title = "Permanently excise this leaked region from the PDF content stream";
      exciseBtn.addEventListener("pointerdown", (e) => e.stopPropagation());
      exciseBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        this._clearPinnedLeaks();
        this._onLeakExcise?.(leak);
      });

      header.append(badge, exciseBtn);

      const textEl = document.createElement("div");
      textEl.className = "pdfv-leak-text";
      textEl.textContent = leak.leakedText || "(empty text)";

      tooltip.append(header, textEl);

      if (leak.reason) {
        const reasonEl = document.createElement("div");
        reasonEl.className = "pdfv-leak-reason";
        reasonEl.textContent = leak.reason;
        tooltip.appendChild(reasonEl);
      }

      tooltip.addEventListener("pointerdown", (e) => e.stopPropagation());
      tooltip.addEventListener("click", (e) => e.stopPropagation());

      el.addEventListener("pointerdown", (e) => {
        if (!this._drawMode) e.stopPropagation();
      });
      el.addEventListener("click", (e) => {
        if (this._drawMode) return;
        e.stopPropagation();
        const wasPinned = el.classList.contains("is-pinned");
        this._clearPinnedLeaks();
        if (!wasPinned) el.classList.add("is-pinned");
      });

      el.appendChild(tooltip);
      this._leaksLayer.appendChild(el);
    }
  }

  _clearPinnedLeaks() {
    this._leaksLayer.querySelectorAll(".pdfv-leak-box.is-pinned").forEach((node) => {
      node.classList.remove("is-pinned");
    });
  }

  _renderStagedRegions() {
    // Preserve live drag preview if currently dragging
    const existingPreview = this._dragState?.previewEl || null;
    this._regionsLayer.textContent = "";
    if (existingPreview) {
      this._regionsLayer.appendChild(existingPreview);
    }
    if (!this.viewport || this._stagedRegions.length === 0) return;

    for (const region of this._stagedRegions) {
      let rect;
      try {
        rect = pdfRectToViewportRect(
          { x: region.x, y: region.y, width: region.width, height: region.height },
          this.viewport,
        );
      } catch {
        continue;
      }

      const boxEl = document.createElement("div");
      boxEl.className = "pdfv-staged-region";
      boxEl.dataset.regionId = String(region.id ?? "");
      boxEl.style.left = `${rect.left}px`;
      boxEl.style.top = `${rect.top}px`;
      boxEl.style.width = `${Math.max(rect.width, 4)}px`;
      boxEl.style.height = `${Math.max(rect.height, 4)}px`;

      const tag = document.createElement("span");
      tag.className = "pdfv-region-tag";
      tag.textContent = `${round1(region.width)}×${round1(region.height)} pt`;

      const delBtn = document.createElement("button");
      delBtn.type = "button";
      delBtn.className = "pdfv-region-delete-btn";
      delBtn.textContent = "×";
      delBtn.title = "Remove staged redaction box";
      delBtn.setAttribute("aria-label", "Remove staged redaction box");
      delBtn.addEventListener("pointerdown", (e) => e.stopPropagation());
      delBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        this._onRegionRemoved?.(region.id);
      });

      boxEl.append(tag, delBtn);
      this._regionsLayer.appendChild(boxEl);
    }
  }

  _renderFormFields() {
    this._formsLayer.textContent = "";
    if (!this.viewport || this._formFields.length === 0) return;

    for (const field of this._formFields) {
      const rawRect = field.rect;
      const valid = Array.isArray(rawRect)
        ? isValidRectArray(rawRect)
        : rawRect && Number(rawRect.width) > 0.5 && Number(rawRect.height) > 0.5;
      if (!valid) continue;

      let rect;
      try {
        rect = pdfRectToViewportRect(rawRect, this.viewport);
      } catch {
        continue;
      }

      const el = document.createElement("button");
      el.type = "button";
      el.className = "pdfv-form-field";
      el.style.left = `${rect.left}px`;
      el.style.top = `${rect.top}px`;
      el.style.width = `${Math.max(rect.width, 8)}px`;
      el.style.height = `${Math.max(rect.height, 8)}px`;
      el.title = `${field.name || "Field"}${field.fieldType ? ` (${field.fieldType})` : ""}${field.value ? ` = ${field.value}` : ""}`;

      const pill = document.createElement("span");
      pill.className = "pdfv-form-label";
      pill.textContent = field.name || "Field";
      el.appendChild(pill);

      el.addEventListener("pointerdown", (e) => {
        if (!this._drawMode) e.stopPropagation();
      });
      el.addEventListener("click", (e) => {
        if (this._drawMode) return;
        e.stopPropagation();
        this._onFormFieldClick?.(field);
      });

      this._formsLayer.appendChild(el);
    }
  }

  _getLocalPoint(e) {
    const bounds = this.rootEl.getBoundingClientRect();
    const x = clamp(e.clientX - bounds.left, 0, bounds.width);
    const y = clamp(e.clientY - bounds.top, 0, bounds.height);
    return { x, y, width: bounds.width, height: bounds.height };
  }

  _handlePointerDown(e) {
    if (!this._drawMode || !this.viewport) return;
    if (e.button !== 0) return;
    if (e.target.closest("button")) return;

    e.preventDefault();
    const pt = this._getLocalPoint(e);

    const previewEl = document.createElement("div");
    previewEl.className = "pdfv-draw-preview";
    previewEl.style.left = `${pt.x}px`;
    previewEl.style.top = `${pt.y}px`;
    previewEl.style.width = "0px";
    previewEl.style.height = "0px";

    const coordPill = document.createElement("span");
    coordPill.className = "pdfv-coord-pill";
    coordPill.textContent = "0 × 0 pt";
    previewEl.appendChild(coordPill);

    this._regionsLayer.appendChild(previewEl);
    try {
      this._regionsLayer.setPointerCapture(e.pointerId);
    } catch {
      // Ignore synthetic events without active pointer id
    }

    this._dragState = {
      pointerId: e.pointerId,
      startX: pt.x,
      startY: pt.y,
      curX: pt.x,
      curY: pt.y,
      previewEl,
      coordPill,
    };
  }

  _handlePointerMove(e) {
    if (!this._dragState || e.pointerId !== this._dragState.pointerId) return;
    e.preventDefault();
    const pt = this._getLocalPoint(e);
    this._dragState.curX = pt.x;
    this._dragState.curY = pt.y;

    const vpRect = normalizeRectPoints(
      this._dragState.startX,
      this._dragState.startY,
      pt.x,
      pt.y,
    );

    const { previewEl, coordPill } = this._dragState;
    previewEl.style.left = `${vpRect.left}px`;
    previewEl.style.top = `${vpRect.top}px`;
    previewEl.style.width = `${vpRect.width}px`;
    previewEl.style.height = `${vpRect.height}px`;

    if (this.viewport) {
      const pdfBox = viewportRectToPdfBox(vpRect, this.viewport);
      coordPill.textContent = `${round1(pdfBox.x)}, ${round1(pdfBox.y)} · ${round1(pdfBox.width)} × ${round1(pdfBox.height)} pt`;
    }
  }

  _handlePointerUp(e) {
    if (!this._dragState || e.pointerId !== this._dragState.pointerId) return;
    e.preventDefault();
    const pt = this._getLocalPoint(e);
    const vpRect = normalizeRectPoints(
      this._dragState.startX,
      this._dragState.startY,
      pt.x,
      pt.y,
    );

    this._cancelDrag();

    if (vpRect.width < 4 || vpRect.height < 4 || !this.viewport) return;

    const pdfBox = viewportRectToPdfBox(vpRect, this.viewport);
    if (pdfBox.width <= 0 || pdfBox.height <= 0) return;

    this._onRegionAdded?.({
      pageIndex: this.pageIndex,
      x: round2(pdfBox.x),
      y: round2(pdfBox.y),
      width: round2(pdfBox.width),
      height: round2(pdfBox.height),
    });
  }

  _handlePointerCancel(e) {
    if (!this._dragState || e.pointerId !== this._dragState.pointerId) return;
    this._cancelDrag();
  }

  _handleKeyDown(e) {
    if (e.key === "Escape") {
      if (this._dragState) this._cancelDrag();
      this._clearPinnedLeaks();
    }
  }

  _handleDocumentClick(e) {
    if (!this.rootEl.contains(e.target)) {
      this._clearPinnedLeaks();
    }
  }

  _cancelDrag() {
    if (!this._dragState) return;
    const { pointerId, previewEl } = this._dragState;
    try {
      if (this._regionsLayer.hasPointerCapture(pointerId)) {
        this._regionsLayer.releasePointerCapture(pointerId);
      }
    } catch {
      // Ignore
    }
    previewEl.remove();
    this._dragState = null;
  }

  destroy() {
    this._cancelDrag();
    this._regionsLayer.removeEventListener("pointerdown", this._boundPointerDown);
    this._regionsLayer.removeEventListener("pointermove", this._boundPointerMove);
    this._regionsLayer.removeEventListener("pointerup", this._boundPointerUp);
    this._regionsLayer.removeEventListener("pointercancel", this._boundPointerCancel);
    document.removeEventListener("keydown", this._boundKeyDown);
    document.removeEventListener("click", this._boundDocClick);
    this.rootEl.remove();
  }
}
