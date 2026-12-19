# PdfX Roadmap

This roadmap outlines the planned evolution of PdfX toward a stable `1.0.0` release. Dates and scope may adjust based on corpus findings and community feedback.

## `v0.7.0-preview.1` (Completed)
- Zero-reflection, `Span<byte>`-based core PDF parser and writer (`net10.0` + `net10.0-netwasm`).
- Fake-redaction auditor (`AuditFakeRedactions`) and content-stream regex redaction.
- Byte-preserving incremental saves with automatic fallback on damaged XRef tables.
- Lossless merge/extract, AcroForm filling/flattening, stamping, and RC4/AES decryption.
- Declarative layout engine (`PdfX.Layout`), NativeAOT CLI, `--compact` sandboxed MCP server, and NetWasm PdfX Studio.

## `v0.8.0-preview.1` (Current)
- `ToUnicode` CMap, `Type0`/CID font text decoding, and CTM-aware text interpretation for redaction.
- Additional stream filters (`ASCII85Decode`, `LZWDecode`, `RunLengthDecode`), xref recovery, and configurable parser resource limits.
- PDF/A-2b profile (`OutputIntent` + sRGB ICC, XMP metadata, compliance validator, `veraPDF` CI gate).
- CMS/PKCS#7 signature embedding, local PFX signing, and signature verification in core, CLI, and MCP.
- Real-world PDF compatibility corpus, SharpFuzz harness, and corpus CI.
- Tag-triggered release pipeline for NuGet, npm (`@pdfx/wasm` with provenance), and NativeAOT CLI binaries with `SHA256SUMS`.

## `v0.9.0-preview.1` (Current)
- **AES-256 Encryption Writing & Reading (Revision 6):** Full ISO 32000-2 Algorithm 2.B, `/U`, `/UE`, `/O`, `/OE`, `/Perms` verification, and `AESV3` writing + user/owner password unlock.
- **Compressed Object Streams (`/ObjStm`) & XRef Streams Writing:** PDF 1.5+ `/Type /ObjStm` + `/Type /XRef` (PNG Up Predictor 12 + `FlateDecode`) serialization with strict §7.5.7 exclusion rules and `pdfx optimize --objstm`.
- **Long-Term Validation (PAdES-LTV) & RFC 3161 Timestamps:** Document Security Store (`/DSS` + `/VRI`), RFC 3161 `TimeStampReq`/`TimeStampResp`/`TSTInfo`, embedded `id-aa-signatureTimeStampToken` (`PAdES-B-T`), and incremental `/DocTimeStamp` (`ETSI.RFC3161`, `PAdES-B-LTA`).
- **Lazy Parsing, Zero-Copy Streams & Perf Polish:** On-demand XRef object loading, `ReadOnlyMemory<byte>` zero-copy stream slicing, zero-LINQ `PdfWriter`, and pooled glyph-level `PdfRedactor` (cutting 4 MB binary parse from `8.05 MB` to `27.1 KB` and 50p glyph redaction from `20.22 MB` to `4.07 MB`).
- **Glyph-Level Redaction, Surface Scrubbing & `/Subtype /Redact`:** Sub-run glyph-boundary excision preserving surrounding prose & CID glyph bytes, ISO §12.5.6.23 `/Subtype /Redact` application, and opt-in annotation, AcroForm `/V`/`/AP`, outline, and page `/PieceInfo` scrubbing.
- **TrueType (`CIDFontType2`) Font Embedding & Subsetting:** Full SFNT parser, recursive composite-glyph subsetting (`ABCDEF+` tag, verified checksums), `/FontFile2`, and `/ToUnicode` CMap generation.
- **PDF/UA-1 Tagging, Validator & Richer Layout Primitives:** `/StructTreeRoot`, `/ParentTree`, `/MarkInfo`, `/Lang`, `BDC`/`EMC`, `/Artifact`, zero-reflection `PdfUa1Validator`, PNG/Flate (`/SMask` alpha) & Raw RGB image embedding, vector primitives, and multi-column flow.
- **PdfX Studio v0.9 (NetWasm) & CI Oracles:** Upgraded `@pdfx/wasm` & `demo/` (Live `/ObjStm` Optimizer, Glyph-Level Redactor, AES-256 R6 Vault, Signature/DSS Inspector), CI-enforced ISO 32000-2 conformance map (99 `Done`), expanded 22-specimen real-world corpus, and `qpdf --check` v0.9 CI oracles.

## `v1.0.0` (General Availability — Planned)
- Public API freeze and SemVer stability guarantees for `PdfX.Core` and `PdfX.Layout`.
- Wire `PdfTrueTypeEmbedder` directly into `PdfX.Layout` for out-of-the-box Unicode/CJK `veraPDF` PDF/A-2b + PDF/UA-1 generation.
- Public third-party corpus testing (veraPDF, `qpdf`, PDF.js, Arlington ISO 32000-2 test suites) with zero known crashers.
- Stable NuGet, npm (`@pdfx/wasm`), and NativeAOT CLI releases.

## Non-Goals
- **Pixel-Exact Page Rasterization / Interactive Viewer:** PdfX focuses on structural PDF inspection, manipulation, redaction, signing, compliance, and declarative composition—not rendering PDF pages to bitmaps. For browser or desktop page rendering, pair PdfX with PDF.js, PDFium, or Skia.
- **Full JavaScript (AcroJS) Execution:** PdfX will not embed a PDF JavaScript runtime for security and portability reasons.
- **OCR of Scanned Images:** Text redaction operates on PDF text streams and metadata; OCR for rasterized scans is out of scope for the core library.
