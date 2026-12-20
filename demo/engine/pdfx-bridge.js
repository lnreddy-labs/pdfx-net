function bytesToBase64(bytes) {
  let binary = "";
  const chunk = 0x8000;
  for (let i = 0; i < bytes.length; i += chunk) {
    binary += String.fromCharCode(...bytes.subarray(i, i + chunk));
  }
  return btoa(binary);
}

function base64ToBytes(b64) {
  const bin = atob(b64);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

export class PdfXBridge {
  constructor() {
    this.mode = "initializing";
    this.engineLabel = "Initializing...";
    this.netwasmWorker = null;
    this.jsWorker = null;
    this.reqId = 0;
    this.pending = new Map();
    this.lastElapsedMs = 0;
  }

  async init() {
    // Always spawn JS helper worker for sample PDF generators if needed
    this.jsWorker = new Worker(new URL("./js-worker.js", import.meta.url));
    this.jsWorker.onmessage = (ev) => {
      const { id, ok, result, error, elapsedMs } = ev.data;
      const entry = this.pending.get(id);
      if (!entry) return;
      this.pending.delete(id);
      this.lastElapsedMs = elapsedMs ?? 0;
      if (ok) entry.resolve(result);
      else entry.reject(new Error(error));
    };

    try {
      const probeUrl = new URL("../wasm/browser/PdfX.Wasm.worker-client.mjs", import.meta.url).href;
      const resp = await fetch(probeUrl, { method: "HEAD" });
      if (resp.ok) {
        const mod = await import(probeUrl);
        this.netwasmWorker = await mod.createWorker();
        this.engineLabel = await this.netwasmWorker.EngineInfo();
        this.mode = "netwasm";
        return this;
      }
    } catch (err) {
      console.warn("NetWasm worker init failed, falling back to JS preview:", err);
    }

    this.engineLabel = await this._callJs("engineInfo", {});
    this.mode = "js-preview";
    return this;
  }

  _callJs(op, payload) {
    return new Promise((resolve, reject) => {
      const id = ++this.reqId;
      this.pending.set(id, { resolve, reject });
      this.jsWorker.postMessage({ id, op, payload });
    });
  }

  async _timed(fn) {
    const t0 = performance.now();
    const res = await fn();
    this.lastElapsedMs = Math.round((performance.now() - t0) * 100) / 100;
    return res;
  }

  async inspect(pdfBytes) {
    if (this.mode === "netwasm")
      return this._timed(async () => JSON.parse(await this.netwasmWorker.InspectPdf(pdfBytes)));
    return this._callJs("inspect", { pdfBytes });
  }

  async auditFakeRedactions(pdfBytes) {
    if (this.mode === "netwasm")
      return this._timed(async () => JSON.parse(await this.netwasmWorker.AuditFakeRedactions(pdfBytes)));
    return this._callJs("auditFakeRedactions", { pdfBytes });
  }

  async merge(files, options = {}) {
    if (this.mode === "netwasm") {
      return this._timed(() => this.netwasmWorker.MergePdfs(JSON.stringify({
        pdfsBase64: files.map(bytesToBase64),
        documentNames: options.documentNames,
        createDocumentBookmarks: options.createDocumentBookmarks ?? true,
        preserveSourceBookmarks: options.preserveSourceBookmarks ?? true,
        preserveAcroForms: options.preserveAcroForms ?? true,
        preserveLayers: options.preserveLayers ?? true,
        preserveAttachments: options.preserveAttachments ?? true,
      })));
    }
    return this._callJs("merge", { files, options });
  }

  async extractAndRotate(pdfBytes, indices, rotateDegrees, incremental = false) {
    if (this.mode === "netwasm") {
      const out = await this._timed(() => this.netwasmWorker.ExtractAndRotatePages(pdfBytes, JSON.stringify({ indices, rotateDegrees, incremental })));
      return { usedIncrementalSave: incremental && indices.length === 0, preservedOriginalBytes: incremental ? pdfBytes.length : 0, appendedBytes: Math.max(0, out.length - pdfBytes.length), pdfBytes: out };
    }
    return this._callJs("extractAndRotate", { pdfBytes, indices, rotateDegrees, incremental });
  }

  async organizePages(pdfBytes, pages) {
    const normalized = (pages || []).map((p) => ({
      pageIndex: p.pageIndex,
      rotateDegrees: p.rotateDegrees ?? 0,
    }));
    if (this.mode === "netwasm")
      return this._timed(() => this.netwasmWorker.OrganizePages(pdfBytes, JSON.stringify({ pages: normalized })));
    return this._callJs("organizePages", { pdfBytes, pages: normalized });
  }

  async validateCompliance(pdfBytes) {
    if (this.mode === "netwasm")
      return this._timed(async () => JSON.parse(await this.netwasmWorker.ValidateCompliance(pdfBytes)));
    return this._callJs("validateCompliance", { pdfBytes });
  }

  async applyPdfA2b(pdfBytes, options = {}) {
    if (this.mode === "netwasm") {
      return this._timed(async () => {
        const raw = JSON.parse(await this.netwasmWorker.ApplyPdfA2b(pdfBytes, JSON.stringify(options || {})));
        return {
          validation: raw.validation,
          byteLength: raw.byteLength,
          pdfBytes: base64ToBytes(raw.pdfBase64),
        };
      });
    }
    return this._callJs("applyPdfA2b", { pdfBytes, options: options || {} });
  }

  async stampDetailed(pdfBytes, options) {
    if (this.mode === "netwasm") {
      return this._timed(async () => {
        const raw = JSON.parse(await this.netwasmWorker.StampPdfDetailed(pdfBytes, JSON.stringify(options)));
        return { ...raw, pdfBytes: base64ToBytes(raw.pdfBase64) };
      });
    }
    return this._callJs("stampDetailed", { pdfBytes, options });
  }

  async redact(pdfBytes, options) {
    if (this.mode === "netwasm") {
      return this._timed(async () => {
        const raw = JSON.parse(await this.netwasmWorker.RedactPdf(pdfBytes, JSON.stringify(options)));
        return { ...raw, pdfBytes: base64ToBytes(raw.pdfBase64) };
      });
    }
    return this._callJs("redact", { pdfBytes, options });
  }

  async fillForms(pdfBytes, values, flatten) {
    if (this.mode === "netwasm")
      return this._timed(() => this.netwasmWorker.FillForms(pdfBytes, JSON.stringify({ values, flatten })));
    return this._callJs("fillForms", { pdfBytes, values, flatten });
  }

  async renderLayout(spec) {
    if (this.mode === "netwasm")
      return this._timed(() => this.netwasmWorker.RenderLayoutJson(JSON.stringify(spec)));
    return this._callJs("renderLayout", { spec });
  }

  async prepareExternalSign(pdfBytes, options) {
    if (this.mode === "netwasm") {
      return this._timed(async () => {
        const raw = JSON.parse(await this.netwasmWorker.PrepareExternalSign(pdfBytes, JSON.stringify(options)));
        return { ...raw, preparedPdfBytes: base64ToBytes(raw.preparedPdfBase64) };
      });
    }
    return this._callJs("prepareExternalSign", { pdfBytes, options });
  }

  async inspectSignaturesAndDss(pdfBytes) {
    if (this.mode === "netwasm")
      return this._timed(async () => JSON.parse(await this.netwasmWorker.InspectSignaturesAndDss(pdfBytes)));
    return this._callJs("inspectSignaturesAndDss", { pdfBytes });
  }

  async optimizePdf(pdfBytes, options = {}) {
    const useObjectStreams = options.useObjectStreams ?? true;
    const useXRefStream = options.useXRefStream ?? true;
    if (this.mode === "netwasm") {
      return this._timed(async () => {
        const raw = JSON.parse(await this.netwasmWorker.OptimizePdf(pdfBytes, useObjectStreams, useXRefStream));
        return { ...raw, pdfBytes: base64ToBytes(raw.pdfBase64) };
      });
    }
    return this._callJs("optimizePdf", { pdfBytes, useObjectStreams, useXRefStream });
  }

  async encryptAes256(pdfBytes, userPassword, ownerPassword = "", encryptMetadata = true) {
    if (this.mode === "netwasm") {
      return this._timed(async () => {
        const raw = JSON.parse(
          await this.netwasmWorker.EncryptAes256(pdfBytes, userPassword, ownerPassword, encryptMetadata)
        );
        return { ...raw, pdfBytes: base64ToBytes(raw.pdfBase64) };
      });
    }
    return this._callJs("encryptAes256", { pdfBytes, userPassword, ownerPassword, encryptMetadata });
  }

  async unlockPdf(pdfBytes, password) {
    if (this.mode === "netwasm") {
      return this._timed(async () => {
        const raw = JSON.parse(await this.netwasmWorker.UnlockPdfDetailed(pdfBytes, password));
        return { ...raw, pdfBytes: base64ToBytes(raw.pdfBase64) };
      });
    }
    return this._callJs("unlockPdf", { pdfBytes, password });
  }

  generateSampleAcroForm() { return this._callJs("generateSampleAcroForm", {}); }
  generateFakeRedactedSample() { return this._callJs("generateFakeRedactedSample", {}); }
  generateMidSentencePiiSample() { return this._callJs("generateMidSentencePiiSample", {}); }
  generateSignedDssSample() { return this._callJs("generateSignedDssSample", {}); }
}
