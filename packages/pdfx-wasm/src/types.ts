export interface PdfMetadata {
  title?: string | null;
  author?: string | null;
  subject?: string | null;
  keywords?: string | null;
  creator?: string | null;
  producer?: string | null;
}

export interface PdfPermissions {
  rawFlags: number;
  canPrint: boolean;
  canModify: boolean;
  canCopy: boolean;
  canAnnotate: boolean;
  canFillForms: boolean;
  canExtractAccessibility: boolean;
  canAssemble: boolean;
  canPrintHighRes: boolean;
}

export interface PdfSecurityInfo {
  isEncrypted: boolean;
  filter: string;
  version: number;
  revision: number;
  keyLengthBits: number;
  cipherName: string;
  encryptMetadata: boolean;
  permissions: PdfPermissions;
}

export interface FontAuditEntry {
  alias: string;
  baseFont: string;
  subtype: string;
  encoding: string;
  isStandard14: boolean;
  isEmbedded: boolean;
  isSubset: boolean;
  pages: number[];
  status: string;
}

export interface PdfPageInfo {
  pageIndex: number;
  objectNumber: number;
  width: number;
  height: number;
  rotation: number;
}

export interface AcroFormField {
  name: string;
  fieldType: "Tx" | "Btn" | "Ch" | "Sig" | string;
  value: string;
  rect: [number, number, number, number];
  objectNumber: number;
}

export interface InspectPdfResult {
  version: string;
  pageCount: number;
  objectCount: number;
  byteLength: number;
  canIncrementalSave: boolean;
  metadata: PdfMetadata;
  security: PdfSecurityInfo;
  fonts: FontAuditEntry[];
  bookmarks: string[];
  layers: string[];
  attachments: string[];
  pages: PdfPageInfo[];
  formFields: AcroFormField[];
  objects: Array<{ id: number; kind: string; summary: string }>;
}

export interface FakeRedactionFinding {
  pageIndex: number;
  leakedText: string;
  textRect: [number, number, number, number];
  coverRect: [number, number, number, number];
  reason: string;
}

export interface FakeRedactionAuditReport {
  pagesScanned: number;
  darkRectanglesInspected: number;
  hasVulnerabilities: boolean;
  findings: FakeRedactionFinding[];
}

export interface MergeOptions {
  documentNames?: string[];
  createDocumentBookmarks?: boolean;
  preserveSourceBookmarks?: boolean;
  preserveAcroForms?: boolean;
  preserveLayers?: boolean;
  preserveAttachments?: boolean;
}

export interface StampOptions {
  watermarkText?: string;
  headerText?: string;
  footerText?: string;
  batesPrefix?: string;
  batesStart?: number;
  batesDigits?: number;
  fontSize?: number;
  angleDegrees?: number;
  incremental?: boolean;
}

export interface SaveDetailedResult {
  usedIncrementalSave: boolean;
  preservedOriginalBytes: number;
  appendedBytes: number;
  pdfBytes: Uint8Array;
}

export interface RedactOptions {
  patterns: string[];
  regions?: Array<{ pageIndex: number; x: number; y: number; width: number; height: number }>;
  scrubMetadata?: boolean;
  replacementLabel?: string;
  drawBlackoutBar?: boolean;
}

export interface RedactResult {
  pagesScanned: number;
  textRunsRemoved: number;
  regionsExcised: number;
  matchedSamples: string[];
  pdfBytes: Uint8Array;
}

export interface DocumentSpec {
  title: string;
  author?: string;
  pageWidth?: number;
  pageHeight?: number;
  margin?: number;
  headerText?: string;
  footerText?: string;
  accentHex?: string;
  blocks: Array<{
    type: "heading" | "subheading" | "paragraph" | "keyvalues" | "table" | "callout" | "divider" | "spacer";
    text?: string;
    fontSize?: number;
    bold?: boolean;
    colorHex?: string;
    spaceAfter?: number;
    items?: Array<{ key: string; value: string }>;
    columns?: string[];
    columnWeights?: number[];
    rows?: string[][];
    repeatHeaderOnPageBreak?: boolean;
  }>;
}

export interface SignPrepareResult {
  byteRange: [number, number, number, number];
  sha256DigestHex: string;
  contentsHexOffset: number;
  contentsHexLength: number;
  preparedPdfBytes: Uint8Array;
}
