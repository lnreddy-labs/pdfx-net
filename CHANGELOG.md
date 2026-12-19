# Changelog

All notable changes to PdfX are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- **Lazy Parsing, Zero-Copy Streams & Cached Page Tree (`PdfDocument`, `PdfParser`, `PdfStream`, `PdfFilterPipeline`, `PdfPageOperations`):** Lazy XRef-only document open with zero-copy `ReadOnlyMemory<byte>` stream slicing & `_originalMemory` backing, zero-copy `Merge` stream sharing, and cached `GetPageRefs()` (cutting 4 MB binary-heavy parse memory from `8.05 MB` down to `27.1 KB` and latency from `2.09 ms` to `0.169 ms`).
- **Glyph-Level Redaction, Full Surface Scrubbing & `/Subtype /Redact` (`PdfRedactor`):** True sub-run / glyph-boundary splitting for `Tj`/`TJ`/`'`/`"` (preserving original prefix/suffix bytes including subsetted `Type0`/CID fonts and exact `TJ` advance spacing), glyph-level `AuditFakeRedactions`, ISO 32000-2 §12.5.6.23 `/Subtype /Redact` annotation application (`/QuadPoints` + `/Rect` + `/IC`), and opt-in scrubbing of annotations, AcroForm `/V`/`/AP`, outlines, and page `/PieceInfo`.
- **CLI `optimize`, Env-Var Encryption Flags & CI `qpdf` v0.9 Oracles (`PdfX.Cli`, `.github/workflows/ci-publish.yml`):** Added `pdfx optimize --objstm` / `pdf_optimize` MCP tool, `--user-pass-env` / `--owner-pass-env` / `--password-env` / `--no-encrypt-metadata` CLI flags, and independent `qpdf --check` + `qpdf --show-encryption` (`R = 6`) + `openssl` CAdES CI smoke verification.
- **ISO 32000-2 AES-256 Revision 6 Encryption (`PdfSecurityHandler`):** Full Algorithm 2.B hardened password hash, V=5/R=6 `AESV3` encryption writing & reading (user + owner passwords), AES-256-ECB `/Perms` integrity validation, `/EncryptMetadata` toggle, and CLI/MCP `encrypt`/`unlock` support.
- **PAdES-LTV & RFC 3161 Timestamps (`PdfTimestampAuthority`, `PdfLtvStore`, `PdfLocalSigner`, `PdfSignatureVerifier`):** Pure ASN.1 DER RFC 3161 `TimeStampReq`/`TimeStampResp`/`TSTInfo` support, HTTP TSA client & local TSA signer, embedded `id-aa-signatureTimeStampToken` (`PAdES-B-T`), incremental `/DSS` + `/VRI` validation store (`PAdES-B-LT`), incremental `/DocTimeStamp` (`ETSI.RFC3161`, `PAdES-B-LTA`), and full verifier reporting.
- **Compressed Object Streams & XRef Streams Writing (`PdfObjectStreamWriter`, `PdfWriter`):** Opt-in `UseObjectStreams` and `UseXRefStream` save modes writing ISO 32000-2 §7.5.7 `/Type /ObjStm` chunks and §7.5.8 `/Type /XRef` streams (PNG Up Predictor 12 + `FlateDecode`) with automatic PDF 1.5+ header version upgrade.
- **CI-Enforced ISO 32000-2 Conformance Map:** Added `docs/conformance/iso-32000-2.md` (159 clauses across ISO 32000-2 §7–§14, Annexes, and ISO 19005-2) enforced on every `dotnet test` run by `ConformanceMapTests`.
- **Reproducible Performance Benchmark Suite:** Added `benchmarks/PdfX.Benchmarks` and published `docs/benchmarks.md` comparing PdfX head-to-head against Broadside `1.1.0-rc.2`, PdfPig `0.1.16`, and PDFsharp `6.2.4`.

## [0.8.0-preview.1] - 2026-12-17

### Added
- **Text Decoding & CTM-Aware Redaction:** `ToUnicode` CMap, `Type0`/CID font text decoding, and a Current Transformation Matrix (CTM)-aware content-stream text interpreter for accurate redaction and fake-redaction auditing.
- **Stream Filters & Parser Hardening:** `ASCII85Decode`, `LZWDecode`, and `RunLengthDecode` stream decoders, damaged cross-reference table recovery, and configurable parser resource limits.
- **PDF/A-2b Support:** Embedded sRGB ICC `OutputIntent`, XMP compliance metadata, built-in PDF/A-2b validator, and `veraPDF` CI verification.
- **CMS Digital Signatures:** PKCS#7/CMS signature embedding, local PFX signing, and signature verification, exposed via MCP tools (`pdf_sign`, `pdf_sign_embed`, `pdf_verify_signatures`) and CLI verbs (`sign`, `sign-embed`, `verify-signatures`).
- **Real-World Corpus & Fuzzing:** Real-world PDF compatibility corpus, SharpFuzz fuzzing harness, and automated corpus CI checks.
- **CLI Polish:** Added `compose` verb, `sign`, `sign-embed`, `verify-signatures`, and `--version` flag.
- **Automated Release Pipeline:** Tag-triggered (`v*`) GitHub Actions release workflow publishing `PdfX.Core` and `PdfX.Layout` to NuGet, `@pdfx/wasm` to npm with provenance, and NativeAOT CLI binaries (`win-x64`, `linux-x64`, `osx-arm64`) with `SHA256SUMS` to GitHub Releases.
- **Project Documentation:** Added `CHANGELOG.md`, `ROADMAP.md`, `SECURITY.md`, and `CONTRIBUTING.md`, and overhauled `README.md` with an accurate feature matrix and install guide.

### Changed
- Renamed CLI verb `render` to `compose` to clarify that it compiles a declarative JSON `DocumentSpec` into a PDF rather than rasterizing PDF pages to images.
- Bumped package and CLI versions to `0.8.0-preview.1`.

### Deprecated
- CLI verb `render` is deprecated and hidden from `--help` output; it remains temporarily supported as an alias that writes a deprecation notice to `stderr` and delegates to `compose`.

## [0.7.0-preview.1] - 2026-03-01

### Added
- **Core PDF Engine (`PdfX.Core`):** Zero-reflection, `Span<byte>`-based PDF parser and writer targeting `net10.0` and `net10.0-netwasm`.
- **Fake-Redaction Security Auditor (`PdfRedactor.AuditFakeRedactions`):** Detects opaque dark rectangles drawn over surviving text runs in page content streams.
- **Content-Stream Redaction (`PdfRedactor.Redact`):** Excises matching regex text runs from content streams with optional metadata scrubbing.
- **Byte-Preserving Incremental Saves (`PdfWriter.WriteIncrementalUpdate`):** Appends dirty and new objects with a linked `/Prev` XRef section while preserving original PDF bytes, falling back to full rewrite when XRef integrity checks fail.
- **Page Operations (`PdfPageOperations`):** Merge and extract with nested `/Outlines` bookmarks, internal `/Link` rewiring, AcroForm field collision namespacing, `/OCProperties` layer merging, and `/EmbeddedFiles` preservation; watermark, header/footer, and Bates stamping.
- **Security & Fonts (`PdfSecurityHandler`, `PdfFontAuditor`):** Encryption inspection, decryption for RC4-40/128, AES-128, and AES-256, encryption for AES-128 and RC4-128, and Standard 14 vs. embedded/subset font auditing.
- **AcroForms (`PdfAcroForm`):** Field listing, value filling, and optional flattening.
- **Declarative Layout (`PdfX.Layout`):** Fluent C# API and JSON `DocumentSpec` compiler with auto-paginating tables and repeating headers.
- **NativeAOT CLI & Sandboxed MCP Server (`PdfX.Cli`):** Single-binary CLI with `--root` sandbox enforcement, `--script` batch execution, and `--mcp --compact` stdio server.
- **NetWasm Worker & PdfX Studio (`PdfX.Wasm`, `packages/pdfx-wasm`, `demo/`):** Zero-upload browser Web Worker and interactive GitHub Pages demo.
- **CI Structural Verification:** Automated `qpdf --check` verification of generated, incrementally saved, and redacted PDFs.
