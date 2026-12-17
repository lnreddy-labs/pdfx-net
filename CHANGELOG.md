# Changelog

All notable changes to PdfX are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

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
