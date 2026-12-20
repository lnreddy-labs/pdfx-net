import type {
  ApplyPdfA2bOptions,
  ApplyPdfA2bResult,
  DocumentSpec,
  EncryptAes256Options,
  FakeRedactionAuditReport,
  InspectPdfResult,
  InspectSignaturesAndDssResult,
  MergeOptions,
  OptimizePdfOptions,
  OptimizePdfResult,
  OrganizePageItem,
  PdfSignatureVerificationReport,
  RedactOptions,
  RedactResult,
  SaveDetailedResult,
  SecurityTransformResult,
  SignPrepareResult,
  StampOptions,
  ValidateComplianceResult,
} from "./types.js";

export * from "./types.js";

interface RawNetWasmWorker {
  EngineInfo(): Promise<string>;
  InspectPdf(pdfBytes: Uint8Array): Promise<string>;
  AuditFakeRedactions(pdfBytes: Uint8Array): Promise<string>;
  MergePdfs(batchJson: string): Promise<Uint8Array>;
  ExtractAndRotatePages(pdfBytes: Uint8Array, requestJson: string): Promise<Uint8Array>;
  OrganizePages(pdfBytes: Uint8Array, requestJson: string): Promise<Uint8Array>;
  ValidateCompliance(pdfBytes: Uint8Array): Promise<string>;
  ApplyPdfA2b(pdfBytes: Uint8Array, optionsJson: string): Promise<string>;
  StampPdf(pdfBytes: Uint8Array, stampJson: string): Promise<Uint8Array>;
  StampPdfDetailed(pdfBytes: Uint8Array, stampJson: string): Promise<string>;
  ScrubMetadata(pdfBytes: Uint8Array): Promise<Uint8Array>;
  RedactPdf(pdfBytes: Uint8Array, requestJson: string): Promise<string>;
  FillForms(pdfBytes: Uint8Array, requestJson: string): Promise<Uint8Array>;
  RenderLayoutJson(specJson: string): Promise<Uint8Array>;
  PrepareExternalSign(pdfBytes: Uint8Array, requestJson: string): Promise<string>;
  EmbedExternalSignature(preparedPdfBytes: Uint8Array, derCmsSignature: Uint8Array): Promise<Uint8Array>;
  VerifySignatures(pdfBytes: Uint8Array): Promise<string>;
  InspectSignaturesAndDss(pdfBytes: Uint8Array): Promise<string>;
  OptimizePdf(pdfBytes: Uint8Array, useObjectStreams?: boolean, useXRefStream?: boolean): Promise<string>;
  EncryptPdf(pdfBytes: Uint8Array, encryptJson: string): Promise<Uint8Array>;
  EncryptAes256(
    pdfBytes: Uint8Array,
    userPassword: string,
    ownerPassword: string,
    encryptMetadata?: boolean
  ): Promise<string>;
  UnlockPdf(pdfBytes: Uint8Array, password: string): Promise<Uint8Array>;
  UnlockPdfDetailed(pdfBytes: Uint8Array, password: string): Promise<string>;
  dispose(): Promise<void>;
  terminate(): void;
}

function bytesToBase64(bytes: Uint8Array): string {
  let binary = "";
  const chunk = 0x8000;
  for (let i = 0; i < bytes.length; i += chunk) {
    binary += String.fromCharCode(...bytes.subarray(i, i + chunk));
  }
  return btoa(binary);
}

function base64ToBytes(base64: string): Uint8Array {
  const binary = atob(base64);
  const out = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) out[i] = binary.charCodeAt(i);
  return out;
}

export class PdfXClient {
  private readonly worker: RawNetWasmWorker;

  private constructor(worker: RawNetWasmWorker) {
    this.worker = worker;
  }

  static async create(
    workerClientModuleUrl = new URL("../wasm/browser/PdfX.Wasm.worker-client.mjs", import.meta.url).href
  ): Promise<PdfXClient> {
    const mod = await import(/* @vite-ignore */ workerClientModuleUrl);
    const worker: RawNetWasmWorker = await mod.createWorker();
    return new PdfXClient(worker);
  }

  engineInfo(): Promise<string> {
    return this.worker.EngineInfo();
  }

  async inspect(pdfBytes: Uint8Array): Promise<InspectPdfResult> {
    return JSON.parse(await this.worker.InspectPdf(pdfBytes));
  }

  async auditFakeRedactions(pdfBytes: Uint8Array): Promise<FakeRedactionAuditReport> {
    return JSON.parse(await this.worker.AuditFakeRedactions(pdfBytes));
  }

  async merge(files: Uint8Array[], options: MergeOptions = {}): Promise<Uint8Array> {
    const payload = JSON.stringify({
      pdfsBase64: files.map(bytesToBase64),
      documentNames: options.documentNames,
      createDocumentBookmarks: options.createDocumentBookmarks ?? true,
      preserveSourceBookmarks: options.preserveSourceBookmarks ?? true,
      preserveAcroForms: options.preserveAcroForms ?? true,
      preserveLayers: options.preserveLayers ?? true,
      preserveAttachments: options.preserveAttachments ?? true,
    });
    return this.worker.MergePdfs(payload);
  }

  async extractAndRotate(pdfBytes: Uint8Array, indices: number[], rotateDegrees = 0, incremental = false): Promise<Uint8Array> {
    return this.worker.ExtractAndRotatePages(pdfBytes, JSON.stringify({ indices, rotateDegrees, incremental }));
  }

  async organizePages(pdfBytes: Uint8Array, pages: OrganizePageItem[]): Promise<Uint8Array> {
    const normalized = pages.map((p) => ({
      pageIndex: p.pageIndex,
      rotateDegrees: p.rotateDegrees ?? 0,
    }));
    return this.worker.OrganizePages(pdfBytes, JSON.stringify({ pages: normalized }));
  }

  async validateCompliance(pdfBytes: Uint8Array): Promise<ValidateComplianceResult> {
    return JSON.parse(await this.worker.ValidateCompliance(pdfBytes));
  }

  async applyPdfA2b(pdfBytes: Uint8Array, options: ApplyPdfA2bOptions = {}): Promise<ApplyPdfA2bResult> {
    const raw = JSON.parse(await this.worker.ApplyPdfA2b(pdfBytes, JSON.stringify(options)));
    return {
      validation: raw.validation,
      byteLength: raw.byteLength,
      pdfBytes: base64ToBytes(raw.pdfBase64),
    };
  }

  async stamp(pdfBytes: Uint8Array, options: StampOptions): Promise<Uint8Array> {
    return this.worker.StampPdf(pdfBytes, JSON.stringify(options));
  }

  async stampDetailed(pdfBytes: Uint8Array, options: StampOptions): Promise<SaveDetailedResult> {
    const raw = JSON.parse(await this.worker.StampPdfDetailed(pdfBytes, JSON.stringify(options)));
    return {
      usedIncrementalSave: raw.usedIncrementalSave,
      preservedOriginalBytes: raw.preservedOriginalBytes,
      appendedBytes: raw.appendedBytes,
      pdfBytes: base64ToBytes(raw.pdfBase64),
    };
  }

  async scrubMetadata(pdfBytes: Uint8Array): Promise<Uint8Array> {
    return this.worker.ScrubMetadata(pdfBytes);
  }

  async redact(pdfBytes: Uint8Array, options: RedactOptions): Promise<RedactResult> {
    return this.redactPdf(pdfBytes, options);
  }

  async redactPdf(pdfBytes: Uint8Array, options: RedactOptions): Promise<RedactResult> {
    const raw = JSON.parse(await this.worker.RedactPdf(pdfBytes, JSON.stringify(options)));
    return {
      pagesScanned: raw.pagesScanned ?? 0,
      textRunsRemoved: raw.textRunsRemoved ?? 0,
      subRunsSplit: raw.subRunsSplit ?? 0,
      regionsExcised: raw.regionsExcised ?? 0,
      annotationsScrubbed: raw.annotationsScrubbed ?? 0,
      formFieldsScrubbed: raw.formFieldsScrubbed ?? 0,
      outlinesScrubbed: raw.outlinesScrubbed ?? 0,
      pagePieceInfosScrubbed: raw.pagePieceInfosScrubbed ?? 0,
      redactAnnotationsApplied: raw.redactAnnotationsApplied ?? 0,
      matchedSamples: raw.matchedSamples ?? [],
      pdfBytes: base64ToBytes(raw.pdfBase64),
    };
  }

  async fillForms(pdfBytes: Uint8Array, values: Record<string, string>, flatten = false): Promise<Uint8Array> {
    return this.worker.FillForms(pdfBytes, JSON.stringify({ values, flatten }));
  }

  async renderLayout(spec: DocumentSpec): Promise<Uint8Array> {
    return this.worker.RenderLayoutJson(JSON.stringify(spec));
  }

  async prepareExternalSign(
    pdfBytes: Uint8Array,
    signerName: string,
    reason = "Zero-Upload Client Approval",
    location = "Browser Wasm Worker"
  ): Promise<SignPrepareResult> {
    const raw = JSON.parse(
      await this.worker.PrepareExternalSign(pdfBytes, JSON.stringify({ signerName, reason, location }))
    );
    return {
      byteRange: raw.byteRange,
      sha256DigestHex: raw.sha256DigestHex,
      contentsHexOffset: raw.contentsHexOffset,
      contentsHexLength: raw.contentsHexLength,
      preparedPdfBytes: base64ToBytes(raw.preparedPdfBase64),
    };
  }

  async embedExternalSignature(preparedPdfBytes: Uint8Array, derCmsSignature: Uint8Array): Promise<Uint8Array> {
    return this.worker.EmbedExternalSignature(preparedPdfBytes, derCmsSignature);
  }

  async verifySignatures(pdfBytes: Uint8Array): Promise<PdfSignatureVerificationReport> {
    return JSON.parse(await this.worker.VerifySignatures(pdfBytes));
  }

  async inspectSignaturesAndDss(pdfBytes: Uint8Array): Promise<InspectSignaturesAndDssResult> {
    return JSON.parse(await this.worker.InspectSignaturesAndDss(pdfBytes));
  }

  async optimizePdf(pdfBytes: Uint8Array, options: OptimizePdfOptions = {}): Promise<OptimizePdfResult> {
    const useObjectStreams = options.useObjectStreams ?? true;
    const useXRefStream = options.useXRefStream ?? true;
    const raw = JSON.parse(await this.worker.OptimizePdf(pdfBytes, useObjectStreams, useXRefStream));
    return {
      inputBytes: raw.inputBytes,
      outputBytes: raw.outputBytes,
      savedBytes: raw.savedBytes,
      savingsPercent: raw.savingsPercent,
      pageCount: raw.pageCount,
      useObjectStreams: raw.useObjectStreams,
      useXRefStream: raw.useXRefStream,
      pdfBytes: base64ToBytes(raw.pdfBase64),
    };
  }

  async encrypt(pdfBytes: Uint8Array, userPassword: string, ownerPassword = "", useAes128 = true): Promise<Uint8Array> {
    return this.worker.EncryptPdf(pdfBytes, JSON.stringify({ userPassword, ownerPassword, useAes128 }));
  }

  async encryptAes256(
    pdfBytes: Uint8Array,
    userPasswordOrOptions: string | EncryptAes256Options,
    ownerPassword = "",
    encryptMetadata = true
  ): Promise<SecurityTransformResult> {
    const opts: EncryptAes256Options =
      typeof userPasswordOrOptions === "string"
        ? { userPassword: userPasswordOrOptions, ownerPassword, encryptMetadata }
        : userPasswordOrOptions;
    const raw = JSON.parse(
      await this.worker.EncryptAes256(
        pdfBytes,
        opts.userPassword,
        opts.ownerPassword ?? "",
        opts.encryptMetadata ?? true
      )
    );
    return {
      security: raw.security,
      previousSecurity: raw.previousSecurity ?? null,
      pageCount: raw.pageCount,
      byteLength: raw.byteLength,
      pdfBytes: base64ToBytes(raw.pdfBase64),
    };
  }

  async unlock(pdfBytes: Uint8Array, password: string): Promise<Uint8Array> {
    return this.worker.UnlockPdf(pdfBytes, password);
  }

  async unlockPdf(pdfBytes: Uint8Array, password: string): Promise<SecurityTransformResult> {
    const raw = JSON.parse(await this.worker.UnlockPdfDetailed(pdfBytes, password));
    return {
      security: raw.security,
      previousSecurity: raw.previousSecurity ?? null,
      pageCount: raw.pageCount,
      byteLength: raw.byteLength,
      pdfBytes: base64ToBytes(raw.pdfBase64),
    };
  }

  dispose(): Promise<void> {
    return this.worker.dispose();
  }
}
