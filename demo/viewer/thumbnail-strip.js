/**
 * Visual PDF page thumbnail organizer with HTML5 drag-and-drop reorder,
 * accessible keyboard/button reorder, 90° CW/CCW rotation with instant CSS
 * preview, duplicate, delete/restore (preserving >= 1 active page), and
 * multi-page subset selection.
 */
export class PageThumbnailOrganizer {
  /**
   * @param {object} options
   * @param {HTMLElement} options.containerEl
   * @param {(plan: Array<{ pageIndex: number, rotateDegrees: number }>) => void | Promise<void>} [options.onApply]
   * @param {(indices: number[]) => void | Promise<void>} [options.onExtractSelected]
   * @param {(pageIndex: number) => void} [options.onPageSelect]
   * @param {(plan: Array<{ pageIndex: number, rotateDegrees: number }>, hasChanges: boolean) => void} [options.onPlanChange]
   */
  constructor({
    containerEl,
    onApply = null,
    onExtractSelected = null,
    onPageSelect = null,
    onPlanChange = null,
  }) {
    if (!containerEl) {
      throw new Error("PageThumbnailOrganizer requires a containerEl.");
    }

    this.containerEl = containerEl;
    this._onApply = onApply;
    this._onExtractSelected = onExtractSelected;
    this._onPageSelect = onPageSelect;
    this._onPlanChange = onPlanChange;

    this._pdfDoc = null;
    this._initialItems = [];
    this._items = [];
    this._uidSeq = 1;
    this._loadSeq = 0;
    this._dragUid = null;
    this._thumbCache = new Map(); // pageIndex -> { dataUrl, width, height }
    this._destroyed = false;

    this._rootEl = document.createElement("div");
    this._rootEl.className = "pdfv-thumb-organizer";

    this._barEl = document.createElement("div");
    this._barEl.className = "pdfv-thumb-bar";

    this._summaryEl = document.createElement("span");
    this._summaryEl.className = "pdfv-thumb-summary";

    this._actionsEl = document.createElement("div");
    this._actionsEl.className = "pdfv-thumb-actions";

    this._btnExtract = document.createElement("button");
    this._btnExtract.type = "button";
    this._btnExtract.className = "btn-secondary pdfv-thumb-action-btn";
    this._btnExtract.textContent = "Extract selected";
    this._btnExtract.disabled = true;
    this._btnExtract.addEventListener("click", () => {
      const indices = this.getSelectedIndices();
      if (indices.length > 0) {
        this._onExtractSelected?.(indices);
      }
    });

    this._btnReset = document.createElement("button");
    this._btnReset.type = "button";
    this._btnReset.className = "btn-ghost pdfv-thumb-action-btn";
    this._btnReset.textContent = "Reset";
    this._btnReset.disabled = true;
    this._btnReset.addEventListener("click", () => this.reset());

    this._btnApply = document.createElement("button");
    this._btnApply.type = "button";
    this._btnApply.className = "btn-primary pdfv-thumb-action-btn";
    this._btnApply.textContent = "Apply page changes";
    this._btnApply.disabled = true;
    this._btnApply.addEventListener("click", () => {
      const plan = this.getPlan();
      if (plan.length > 0) {
        this._onApply?.(plan);
      }
    });

    this._actionsEl.append(this._btnExtract, this._btnReset, this._btnApply);
    this._barEl.append(this._summaryEl, this._actionsEl);

    this._gridEl = document.createElement("div");
    this._gridEl.className = "pdfv-thumb-grid";

    this._rootEl.append(this._barEl, this._gridEl);
    this.containerEl.textContent = "";
    this.containerEl.appendChild(this._rootEl);

    this._render();
  }

  /**
   * Populate the organizer grid from a PDF.js document proxy (nullable) and page info array.
   *
   * @param {object | null} pdfJsDoc
   * @param {Array<{ pageIndex: number, width?: number, height?: number, rotation?: number }>} [pageInfos]
   */
  async load(pdfJsDoc, pageInfos = []) {
    if (this._destroyed) return;
    const loadId = ++this._loadSeq;
    this._pdfDoc = pdfJsDoc || null;
    this._thumbCache.clear();

    let infos = Array.isArray(pageInfos) && pageInfos.length > 0 ? pageInfos : [];
    if (infos.length === 0 && this._pdfDoc && this._pdfDoc.numPages > 0) {
      infos = Array.from({ length: this._pdfDoc.numPages }, (_, i) => ({
        pageIndex: i,
        width: 595.28,
        height: 841.89,
        rotation: 0,
      }));
    }

    this._initialItems = infos.map((info, idx) => ({
      uid: `pg-${this._uidSeq++}`,
      pageIndex: info.pageIndex ?? idx,
      width: Number(info.width) || 595.28,
      height: Number(info.height) || 841.89,
      baseRotation: (((Number(info.rotation) || 0) % 360) + 360) % 360,
      rotateDelta: 0,
      deleted: false,
      selected: false,
    }));

    this._items = this._initialItems.map((it) => ({ ...it }));
    this._render();
    this._emitPlanChange();

    if (!this._pdfDoc || infos.length === 0) return;

    // Render thumbnail bitmaps sequentially (with cancellation guard) so main thread stays responsive
    const uniquePages = [...new Set(this._items.map((it) => it.pageIndex))];
    for (const pageIndex of uniquePages) {
      if (loadId !== this._loadSeq || this._destroyed || !this._pdfDoc) return;
      try {
        const rendered = await this._renderPdfThumbnail(this._pdfDoc, pageIndex);
        if (loadId !== this._loadSeq || this._destroyed) return;
        if (rendered) {
          this._thumbCache.set(pageIndex, rendered);
          this._updateRenderedThumbImages(pageIndex, rendered);
        }
      } catch {
        // Keep clean placeholder card for this page if thumbnail render fails
      }
    }
  }

  async _renderPdfThumbnail(pdfDoc, pageIndex) {
    if (pageIndex < 0 || pageIndex >= (pdfDoc.numPages || 0)) return null;
    const page = await pdfDoc.getPage(pageIndex + 1);
    const baseVp = page.getViewport({ scale: 1 });
    const targetMaxDim = 160;
    const scale = Math.min(targetMaxDim / Math.max(baseVp.width, 1), targetMaxDim / Math.max(baseVp.height, 1));
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const vp = page.getViewport({ scale });

    const canvas = document.createElement("canvas");
    canvas.width = Math.max(1, Math.floor(vp.width * dpr));
    canvas.height = Math.max(1, Math.floor(vp.height * dpr));
    const ctx = canvas.getContext("2d", { alpha: false });
    if (!ctx) return null;

    await page.render({
      canvasContext: ctx,
      viewport: vp,
      transform: dpr !== 1 ? [dpr, 0, 0, dpr, 0, 0] : undefined,
    }).promise;

    return {
      dataUrl: canvas.toDataURL("image/png"),
      width: vp.width,
      height: vp.height,
    };
  }

  _updateRenderedThumbImages(pageIndex, rendered) {
    const cards = this._gridEl.querySelectorAll(`.pdfv-thumb-card[data-page-index="${pageIndex}"]`);
    for (const card of cards) {
      const uid = card.dataset.uid;
      const item = this._items.find((it) => it.uid === uid);
      const previewEl = card.querySelector(".pdfv-thumb-preview");
      if (!previewEl || !item) continue;
      this._populatePreview(previewEl, item, rendered);
    }
  }

  _populatePreview(previewEl, item, rendered) {
    previewEl.textContent = "";
    const rot = item.rotateDelta || 0;

    if (rendered) {
      const img = document.createElement("img");
      img.className = "pdfv-thumb-img";
      img.src = rendered.dataUrl;
      img.alt = `Page ${item.pageIndex + 1}`;
      img.draggable = false;

      // Keep rotated thumbnails cleanly fitted inside the preview box
      const isQuarter = rot === 90 || rot === 270;
      const ratio = rendered.width > 0 && rendered.height > 0
        ? Math.min(rendered.width / rendered.height, rendered.height / rendered.width)
        : 0.72;
      const scale = isQuarter ? Math.max(0.62, Math.min(0.88, ratio)) : 1;
      img.style.transform = rot ? `rotate(${rot}deg) scale(${scale})` : "";
      previewEl.appendChild(img);
    } else {
      const ph = document.createElement("div");
      ph.className = "pdfv-thumb-placeholder";
      const aspect = item.width / Math.max(item.height, 1);
      if (aspect > 1.05) {
        ph.style.width = "96px";
        ph.style.height = `${Math.max(48, Math.round(96 / aspect))}px`;
      } else {
        ph.style.height = "102px";
        ph.style.width = `${Math.max(54, Math.round(102 * aspect))}px`;
      }
      if (rot) {
        const isQuarter = rot === 90 || rot === 270;
        ph.style.transform = `rotate(${rot}deg)${isQuarter ? " scale(0.76)" : ""}`;
      }

      const num = document.createElement("span");
      num.className = "pdfv-thumb-ph-num";
      num.textContent = `P${item.pageIndex + 1}`;

      const dims = document.createElement("span");
      dims.className = "pdfv-thumb-ph-dims";
      dims.textContent = `${Math.round(item.width)}×${Math.round(item.height)}`;

      ph.append(num, dims);
      previewEl.appendChild(ph);
    }

    if (rot !== 0) {
      const badge = document.createElement("span");
      badge.className = "pdfv-thumb-rot-badge";
      badge.textContent = `+${rot}°`;
      previewEl.appendChild(badge);
    }
  }

  /**
   * Return the active page organization plan for all non-deleted pages in current order.
   * @returns {Array<{ pageIndex: number, rotateDegrees: number }>}
   */
  getPlan() {
    return this._items
      .filter((it) => !it.deleted)
      .map((it) => ({
        pageIndex: it.pageIndex,
        rotateDegrees: it.rotateDelta,
      }));
  }

  /**
   * Return the original 0-based page indices of currently selected (non-deleted) pages in current order.
   * @returns {number[]}
   */
  getSelectedIndices() {
    return this._items
      .filter((it) => !it.deleted && it.selected)
      .map((it) => it.pageIndex);
  }

  /**
   * Return whether the user has made any reorder, rotation, duplication, or deletion changes.
   * @returns {boolean}
   */
  hasChanges() {
    const active = this._items.filter((it) => !it.deleted);
    if (active.length !== this._initialItems.length) return true;
    for (let i = 0; i < active.length; i++) {
      if (active[i].pageIndex !== this._initialItems[i].pageIndex) return true;
      if (active[i].rotateDelta !== 0) return true;
    }
    return false;
  }

  /**
   * Reset all reorder, rotation, duplication, deletion, and selection state back to the loaded document.
   */
  reset() {
    this._items = this._initialItems.map((it) => ({ ...it, selected: false, deleted: false, rotateDelta: 0 }));
    this._render();
    this._emitPlanChange();
  }

  _activeCount() {
    return this._items.reduce((acc, it) => acc + (it.deleted ? 0 : 1), 0);
  }

  _emitPlanChange() {
    this._syncBar();
    this._onPlanChange?.(this.getPlan(), this.hasChanges());
  }

  _syncBar() {
    const total = this._items.length;
    const active = this._activeCount();
    const selected = this.getSelectedIndices().length;
    const dirty = this.hasChanges();

    if (total === 0) {
      this._summaryEl.textContent = "No pages loaded";
    } else {
      const parts = [`${active} active page${active === 1 ? "" : "s"}`];
      if (total !== active) parts.push(`${total - active} removed`);
      if (dirty) parts.push("unsaved changes");
      this._summaryEl.textContent = parts.join(" · ");
    }

    this._btnExtract.disabled = selected === 0;
    this._btnExtract.textContent = selected > 0 ? `Extract selected (${selected})` : "Extract selected";
    this._btnReset.disabled = !dirty;
    this._btnApply.disabled = !dirty || active === 0;
  }

  _moveItem(fromIdx, toIdx) {
    if (fromIdx === toIdx || fromIdx < 0 || toIdx < 0 || fromIdx >= this._items.length || toIdx >= this._items.length) {
      return;
    }
    const [moved] = this._items.splice(fromIdx, 1);
    this._items.splice(toIdx, 0, moved);
    this._render();
    this._emitPlanChange();
  }

  _rotateItem(uid, delta) {
    const item = this._items.find((it) => it.uid === uid);
    if (!item || item.deleted) return;
    item.rotateDelta = (((item.rotateDelta + delta) % 360) + 360) % 360;
    this._render();
    this._emitPlanChange();
  }

  _duplicateItem(idx) {
    const src = this._items[idx];
    if (!src || src.deleted) return;
    const clone = {
      ...src,
      uid: `pg-${this._uidSeq++}`,
      selected: false,
      deleted: false,
    };
    this._items.splice(idx + 1, 0, clone);
    this._render();
    this._emitPlanChange();
  }

  _toggleDeleteItem(uid) {
    const item = this._items.find((it) => it.uid === uid);
    if (!item) return;
    if (!item.deleted) {
      if (this._activeCount() <= 1) return; // Always keep at least 1 active page
      item.deleted = true;
      item.selected = false;
    } else {
      item.deleted = false;
    }
    this._render();
    this._emitPlanChange();
  }

  _toggleSelectItem(uid, checked) {
    const item = this._items.find((it) => it.uid === uid);
    if (!item || item.deleted) return;
    item.selected = Boolean(checked);
    const card = this._gridEl.querySelector(`.pdfv-thumb-card[data-uid="${uid}"]`);
    card?.classList.toggle("is-selected", item.selected);
    this._syncBar();
  }

  _clearDropIndicators() {
    this._gridEl.querySelectorAll(".pdfv-thumb-card").forEach((el) => {
      el.classList.remove("drop-before", "drop-after", "dragging");
    });
  }

  _render() {
    this._gridEl.textContent = "";
    this._syncBar();

    if (this._items.length === 0) {
      const empty = document.createElement("div");
      empty.className = "pdfv-thumb-empty";
      empty.textContent = "Load or generate a PDF to visually reorder, rotate, duplicate, or extract pages.";
      this._gridEl.appendChild(empty);
      return;
    }

    const activeCount = this._activeCount();
    let activeOrderPos = 0;

    this._items.forEach((item, idx) => {
      if (!item.deleted) activeOrderPos++;

      const card = document.createElement("div");
      card.className = "pdfv-thumb-card";
      if (item.deleted) card.classList.add("is-deleted");
      if (item.selected) card.classList.add("is-selected");
      card.dataset.uid = item.uid;
      card.dataset.pageIndex = String(item.pageIndex);
      card.draggable = true;

      // Drag-and-drop reorder
      card.addEventListener("dragstart", (e) => {
        this._dragUid = item.uid;
        card.classList.add("dragging");
        if (e.dataTransfer) {
          e.dataTransfer.effectAllowed = "move";
          e.dataTransfer.setData("text/plain", item.uid);
        }
      });

      card.addEventListener("dragover", (e) => {
        if (!this._dragUid || this._dragUid === item.uid) return;
        e.preventDefault();
        e.stopPropagation();
        if (e.dataTransfer) e.dataTransfer.dropEffect = "move";
        const rect = card.getBoundingClientRect();
        const isBefore = e.clientX < rect.left + rect.width / 2;
        card.classList.toggle("drop-before", isBefore);
        card.classList.toggle("drop-after", !isBefore);
      });

      card.addEventListener("dragleave", () => {
        card.classList.remove("drop-before", "drop-after");
      });

      card.addEventListener("drop", (e) => {
        if (!this._dragUid) return;
        e.preventDefault();
        e.stopPropagation();
        const fromIdx = this._items.findIndex((it) => it.uid === this._dragUid);
        const targetIdx = this._items.findIndex((it) => it.uid === item.uid);
        const rect = card.getBoundingClientRect();
        const insertBefore = e.clientX < rect.left + rect.width / 2;
        this._dragUid = null;
        this._clearDropIndicators();

        if (fromIdx === -1 || targetIdx === -1 || fromIdx === targetIdx) return;
        const [moved] = this._items.splice(fromIdx, 1);
        let destIdx = this._items.findIndex((it) => it.uid === item.uid);
        if (!insertBefore) destIdx += 1;
        this._items.splice(destIdx, 0, moved);
        this._render();
        this._emitPlanChange();
      });

      card.addEventListener("dragend", () => {
        this._dragUid = null;
        this._clearDropIndicators();
      });

      // Top row: selection checkbox + page label
      const head = document.createElement("div");
      head.className = "pdfv-thumb-head";

      const checkLabel = document.createElement("label");
      checkLabel.className = "pdfv-thumb-check-wrap";
      checkLabel.title = "Select page for extraction";

      const cb = document.createElement("input");
      cb.type = "checkbox";
      cb.checked = item.selected;
      cb.disabled = item.deleted;
      cb.setAttribute("aria-label", `Select page ${item.pageIndex + 1}`);
      cb.addEventListener("change", () => this._toggleSelectItem(item.uid, cb.checked));

      const pageTag = document.createElement("span");
      pageTag.className = "pdfv-thumb-num";
      pageTag.textContent = item.deleted
        ? `Orig ${item.pageIndex + 1}`
        : `#${activeOrderPos} (P${item.pageIndex + 1})`;

      checkLabel.append(cb, pageTag);
      head.appendChild(checkLabel);

      // Clickable thumbnail preview
      const previewBtn = document.createElement("button");
      previewBtn.type = "button";
      previewBtn.className = "pdfv-thumb-preview";
      previewBtn.title = `Jump viewer to Page ${item.pageIndex + 1}`;
      previewBtn.setAttribute("aria-label", `View page ${item.pageIndex + 1}`);
      previewBtn.addEventListener("click", () => {
        this._onPageSelect?.(item.pageIndex);
      });

      this._populatePreview(previewBtn, item, this._thumbCache.get(item.pageIndex) || null);

      // Bottom controls
      const controls = document.createElement("div");
      controls.className = "pdfv-thumb-controls";

      const btnLeft = document.createElement("button");
      btnLeft.type = "button";
      btnLeft.className = "pdfv-thumb-icon-btn";
      btnLeft.textContent = "←";
      btnLeft.title = "Move earlier";
      btnLeft.setAttribute("aria-label", `Move page ${item.pageIndex + 1} left`);
      btnLeft.disabled = idx === 0;
      btnLeft.addEventListener("click", () => this._moveItem(idx, idx - 1));

      const btnRight = document.createElement("button");
      btnRight.type = "button";
      btnRight.className = "pdfv-thumb-icon-btn";
      btnRight.textContent = "→";
      btnRight.title = "Move later";
      btnRight.setAttribute("aria-label", `Move page ${item.pageIndex + 1} right`);
      btnRight.disabled = idx === this._items.length - 1;
      btnRight.addEventListener("click", () => this._moveItem(idx, idx + 1));

      const btnCcw = document.createElement("button");
      btnCcw.type = "button";
      btnCcw.className = "pdfv-thumb-icon-btn";
      btnCcw.textContent = "↺";
      btnCcw.title = "Rotate 90° counter-clockwise";
      btnCcw.setAttribute("aria-label", `Rotate page ${item.pageIndex + 1} 90 degrees counter-clockwise`);
      btnCcw.disabled = item.deleted;
      btnCcw.addEventListener("click", () => this._rotateItem(item.uid, 270));

      const btnCw = document.createElement("button");
      btnCw.type = "button";
      btnCw.className = "pdfv-thumb-icon-btn";
      btnCw.textContent = "↻";
      btnCw.title = "Rotate 90° clockwise";
      btnCw.setAttribute("aria-label", `Rotate page ${item.pageIndex + 1} 90 degrees clockwise`);
      btnCw.disabled = item.deleted;
      btnCw.addEventListener("click", () => this._rotateItem(item.uid, 90));

      const btnDup = document.createElement("button");
      btnDup.type = "button";
      btnDup.className = "pdfv-thumb-icon-btn";
      btnDup.textContent = "⧉";
      btnDup.title = "Duplicate page";
      btnDup.setAttribute("aria-label", `Duplicate page ${item.pageIndex + 1}`);
      btnDup.disabled = item.deleted;
      btnDup.addEventListener("click", () => this._duplicateItem(idx));

      const btnDel = document.createElement("button");
      btnDel.type = "button";
      btnDel.className = `pdfv-thumb-icon-btn ${item.deleted ? "is-restore" : "is-delete"}`;
      btnDel.textContent = item.deleted ? "↩" : "×";
      btnDel.title = item.deleted
        ? "Restore page"
        : activeCount <= 1
          ? "Cannot delete the last remaining page"
          : "Remove page";
      btnDel.setAttribute("aria-label", item.deleted ? `Restore page ${item.pageIndex + 1}` : `Delete page ${item.pageIndex + 1}`);
      btnDel.disabled = !item.deleted && activeCount <= 1;
      btnDel.addEventListener("click", () => this._toggleDeleteItem(item.uid));

      controls.append(btnLeft, btnRight, btnCcw, btnCw, btnDup, btnDel);
      card.append(head, previewBtn, controls);
      this._gridEl.appendChild(card);
    });
  }

  destroy() {
    this._destroyed = true;
    this._loadSeq++;
    this._thumbCache.clear();
    this._rootEl.remove();
  }
}
