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

## `v0.9.0-preview.1` (In Progress on `main`)
- **AES-256 Encryption Writing & Reading (Revision 6):** Completed — full ISO 32000-2 Algorithm 2.B, `/U`, `/UE`, `/O`, `/OE`, `/Perms` verification, and `AESV3` writing + user/owner password unlock.
- **Compressed Object Streams (`/ObjStm`) & XRef Streams Writing:** Completed — PDF 1.5+ `/Type /ObjStm` + `/Type /XRef` (PNG Up Predictor 12 + `FlateDecode`) serialization with strict §7.5.7 exclusion rules.
- **Long-Term Validation (PAdES-LTV) & RFC 3161 Timestamps:** Completed — Document Security Store (`/DSS` + `/VRI`), RFC 3161 `TimeStampReq`/`TimeStampResp`/`TSTInfo`, embedded `id-aa-signatureTimeStampToken` (`PAdES-B-T`), and incremental `/DocTimeStamp` (`ETSI.RFC3161`, `PAdES-B-LTA`).
- **CI-Enforced ISO 32000-2 Conformance Map & Benchmarks:** Completed — `docs/conformance/iso-32000-2.md` verified by `ConformanceMapTests` and reproducible `benchmarks/PdfX.Benchmarks` suite (`docs/benchmarks.md`).
- **Lazy Parsing & Zero-Copy Streams:** Completed — on-demand XRef object loading, `ReadOnlyMemory<byte>` zero-copy stream slicing, and cached page tree (cutting 4 MB binary-heavy parse from `8.05 MB` to `27.1 KB`).
- **Expanded Redaction Coverage & Glyph-Level Excision:** Completed — glyph/sub-run-boundary excision (preserving surrounding prose & CID glyph bytes), `/Subtype /Redact` annotation application, and opt-in annotation, AcroForm `/V`, outline, and page `/PieceInfo` scrubbing.
- **CI Independent `qpdf` v0.9 Oracles & `pdfx optimize`:** Completed — `pdfx optimize --objstm` / `pdf_optimize`, env-var password flags, and CI `qpdf --check` verification of `/ObjStm`, AES-256 R6 (user + owner), and CAdES signatures.
- **Richer Layout Primitives:** Planned — TrueType font embedding/subsetting, vector paths, SVG subset import, PNG/Flate images, multi-column flow, and page-number expressions in `PdfX.Layout`.

## `v1.0.0` (General Availability)
- Public API freeze and SemVer stability guarantees for `PdfX.Core` and `PdfX.Layout`.
- Expanded PDF/A-2b and PDF/UA-1 accessibility tagging support.
- Continuous fuzzing and expanded real-world PDF corpus regression suite with zero known crashers.
- Stable NuGet, npm, and NativeAOT CLI releases.

## Non-Goals
- **Pixel-Exact Page Rasterization / Interactive Viewer:** PdfX focuses on structural PDF inspection, manipulation, redaction, signing, compliance, and declarative composition—not rendering PDF pages to bitmaps. For browser or desktop page rendering, pair PdfX with PDF.js, PDFium, or Skia.
- **Full JavaScript (AcroJS) Execution:** PdfX will not embed a PDF JavaScript runtime for security and portability reasons.
- **OCR of Scanned Images:** Text redaction operates on PDF text streams and metadata; OCR for rasterized scans is out of scope for the core library.
