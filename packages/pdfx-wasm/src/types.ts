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
  pageIndex?: number;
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
  pagesWithImages?: number[];
  warnings?: string[];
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
  scrubAnnotations?: boolean;
  scrubFormFields?: boolean;
  scrubOutlines?: boolean;
  scrubPagePieceInfo?: boolean;
  applyRedactAnnotations?: boolean;
}

export interface RedactResult {
  pagesScanned: number;
  textRunsRemoved: number;
  subRunsSplit: number;
  regionsExcised: number;
  annotationsScrubbed: number;
  formFieldsScrubbed: number;
  outlinesScrubbed: number;
  pagePieceInfosScrubbed: number;
  redactAnnotationsApplied: number;
  matchedSamples: string[];
  pdfBytes: Uint8Array;
}

export interface OptimizePdfOptions {
  useObjectStreams?: boolean;
  useXRefStream?: boolean;
}

export interface OptimizePdfResult {
  inputBytes: number;
  outputBytes: number;
  savedBytes: number;
  savingsPercent: number;
  pageCount: number;
  useObjectStreams: boolean;
  useXRefStream: boolean;
  pdfBytes: Uint8Array;
}

export interface EncryptAes256Options {
  userPassword: string;
  ownerPassword?: string;
  encryptMetadata?: boolean;
}

export interface SecurityTransformResult {
  security: PdfSecurityInfo;
  previousSecurity?: PdfSecurityInfo | null;
  pageCount: number;
  byteLength: number;
  pdfBytes: Uint8Array;
}

export interface DssSummary {
  hasDss: boolean;
  certCount: number;
  ocspCount: number;
  crlCount: number;
  vriCount: number;
  vriKeys: string[];
}

export interface SignatureInspectionEntry {
  fieldName: string;
  type?: string | null;
  filter?: string | null;
  subFilter?: string | null;
  name?: string | null;
  reason?: string | null;
  location?: string | null;
  signingDate?: string | null;
  byteRange: number[];
  isSigned: boolean;
  isByteRangeValid: boolean;
  coversWholeDocument: boolean;
  modifiedAfterSigning: boolean;
  isDocumentTimestamp: boolean;
  hasVriEntry: boolean;
  computedSha256Hex?: string | null;
  status: string;
  diagnostics: string[];
}

export interface InspectSignaturesAndDssResult {
  totalSignatures: number;
  documentTimestampCount: number;
  cmsVerificationSupported: boolean;
  dss: DssSummary;
  signatures: SignatureInspectionEntry[];
}

export interface PdfDssInfo {
  hasDss: boolean;
  certCount: number;
  ocspCount: number;
  crlCount: number;
  vriKeys: string[];
}

export interface SignerCertificateInfo {
  subject: string;
  issuer: string;
  serialNumber: string;
  thumbprint: string;
  notBefore: string;
  notAfter: string;
  isCurrentlyValid: boolean;
  isSelfSigned: boolean;
  chainTrusted: boolean;
  chainStatus: string[];
}

export interface PdfSignatureVerificationEntry {
  fieldName: string;
  signerName?: string | null;
  reason?: string | null;
  location?: string | null;
  filter?: string | null;
  subFilter?: string | null;
  declaredSigningDate?: string | null;
  cmsSigningTime?: string | null;
  byteRange: number[];
  isSigned: boolean;
  isByteRangeValid: boolean;
  coversWholeDocument: boolean;
  modifiedAfterSigning: boolean;
  digestAlgorithm?: string | null;
  computedDigestHex?: string | null;
  embeddedDigestHex?: string | null;
  isDigestValid: boolean;
  isCryptographicallyValid: boolean;
  isValid: boolean;
  status: string;
  diagnostics: string[];
  signerCertificate?: SignerCertificateInfo | null;
  isDocumentTimestamp: boolean;
  hasTimestamp: boolean;
  timestampValid: boolean;
  timestampUtc?: string | null;
  hasDss: boolean;
  hasVriForSignature: boolean;
  padesLevel: string;
}

export interface PdfSignatureVerificationReport {
  totalSignatures: number;
  validSignatures: number;
  allValid: boolean;
  cmsVerificationSupported: boolean;
  dss?: PdfDssInfo | null;
  signatures: PdfSignatureVerificationEntry[];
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

export interface ComplianceViolation {
  ruleId: string;
  message: string;
  severity: "Error" | "Warning";
  objectNumber?: number | null;
}

export interface ComplianceReport {
  isCompliant: boolean;
  errorCount: number;
  warningCount: number;
  violations: ComplianceViolation[];
}

export interface ValidateComplianceResult {
  pdfA2b: ComplianceReport;
  pdfUa1: ComplianceReport;
}

export interface ApplyPdfA2bOptions {
  title?: string;
  author?: string;
}

export interface ApplyPdfA2bResult {
  validation: ComplianceReport;
  byteLength: number;
  pdfBytes: Uint8Array;
}

export interface OrganizePageItem {
  pageIndex: number;
  rotateDegrees?: number;
}
