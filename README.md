# PdfX — Zero-Reflection .NET / NetWasm PDF Engine, Security Auditor & Agent CLI/MCP

[![Build, Test, Release & Deploy Pages](https://github.com/lnreddy-labs/pdfx-net/actions/workflows/ci-publish.yml/badge.svg)](https://github.com/lnreddy-labs/pdfx-net/actions/workflows/ci-publish.yml)
[![Live Demo](https://img.shields.io/badge/Live%20Demo-PdfX%20Studio%20(NetWasm)-2563EB)](https://lnreddy-labs.github.io/pdfx-net/)

A zero-reflection, NativeAOT- and NetWasm-compatible, `Span<byte>`-based PDF engine written in C# (.NET 10). From a single codebase, PdfX ships:

- **NuGet libraries** (`PdfX.Core`, `PdfX.Layout`) targeting `net10.0` and `net10.0-netwasm`
- **npm WebAssembly package** (`@pdfx/wasm`) running inside a zero-upload browser Web Worker
- **NativeAOT CLI & sandboxed MCP server** (`pdfx`) for scripts, CI pipelines, and AI agents

**[Try PdfX Studio Live on GitHub Pages (100% Zero-Upload NetWasm C# Worker)](https://lnreddy-labs.github.io/pdfx-net/)**

> **Scope Note:** PdfX is a structural PDF toolkit (inspection, manipulation, redaction, signing, PDF/A-2b, and declarative document composition). It is **not** a PDF-to-image pixel rasterizer; for browser or desktop page rendering, pair it with PDF.js, PDFium, or Skia.

---

## Installation

### .NET (NuGet)
```bash
dotnet add package PdfX.Core --prerelease
dotnet add package PdfX.Layout --prerelease
```

### JavaScript / TypeScript (npm)
```bash
npm install @pdfx/wasm
```

### NativeAOT CLI (`pdfx`)
Download the prebuilt archive for your platform (`pdfx-win-x64.zip`, `pdfx-linux-x64.zip`, or `pdfx-osx-arm64.zip`) along with `SHA256SUMS` from [GitHub Releases](https://github.com/lnreddy-labs/pdfx-net/releases), or build locally:

```bash
dotnet publish src/PdfX.Cli/PdfX.Cli.csproj -c Release -p:PublishAot=true -o artifacts/cli
```

---

## Feature Status Matrix (`v0.9.0-preview.1`)

| Capability | Status | Notes |
| --- | --- | --- |
| PDF Parser & Writer (`Span<byte>`) | Available | Lazy XRef + zero-copy `ReadOnlyMemory<byte>` stream slicing, PDF 1.4–2.0 core objects, classic XRef & compressed `/ObjStm` + `/Type /XRef` stream writing, xref recovery, parser resource limits |
| Stream Filters | Available | `FlateDecode`, `ASCIIHexDecode`, `ASCII85Decode`, `LZWDecode`, `RunLengthDecode` |
| Byte-Preserving Incremental Save | Available | Appends dirty/new objects with `/Prev` XRef; auto-falls back to full rewrite if XRef is damaged |
| Fake-Redaction Security Auditor | Available | Glyph-level detection of opaque dark rectangles painted over surviving text |
| Content-Stream Text Redaction | Available | True glyph/sub-run-boundary regex & region excision (preserving surrounding text & CID glyph bytes), `/Subtype /Redact` annotation application, plus metadata, annotation, AcroForm, outline, and `/PieceInfo` scrubbing (does not OCR scanned images) |
| Merge, Extract & Stamping | Available | Preserves bookmarks (`/Outlines`), `/Link` targets, OCG layers, attachments, AcroForms (with field collision namespacing); watermarks & Bates stamps |
| AcroForms | Available | List fields, fill text/choice/checkbox values, optional flattening |
| Encryption & Decryption | Available | Decrypts RC4-40/128, AES-128, AES-256 (R5 & R6); encrypts AES-256 Revision 6 (ISO 32000-2 Algorithm 2.B + `/Perms`), AES-128, and RC4-128 |
| Digital Signatures (CMS / PAdES-LTV) | Available | Prepare `/ByteRange`, local PFX signing, external CMS embedding, RFC 3161 timestamps (`PAdES-B-T` & `/DocTimeStamp`), incremental `/DSS` + `/VRI` LTV (`PAdES-B-LT`/`B-LTA`), and verification |
| PDF/A-2b & PDF/UA-1 Compliance | Available | PDF/A-2b (`OutputIntent` + sRGB ICC, XMP, built-in validator, `veraPDF` CI) + PDF/UA-1 tagging (`/StructTreeRoot`, `/ParentTree`, `/MarkInfo`, `/Lang`, `BDC`/`EMC`, `/Artifact`) & built-in `PdfUa1Validator` |
| TrueType Font Embedding & Subsetting | Available | Full SFNT parser (`cmap` 4/12, `glyf`, `loca`, `hmtx`, `OS/2`), composite-glyph subsetting (`ABCDEF+` tag), `Type0`/`CIDFontType2` + `/FontFile2` + `/ToUnicode` CMap |
| Declarative Layout (`compose`) | Available | Fluent C# API and JSON `DocumentSpec` compiler with auto-paginating tables, PNG/JPEG images (`/SMask` alpha), vector primitives, multi-column flow, and opt-in PDF/UA-1 tagging |
| CLI & Sandboxed MCP Server | Available | Single-binary NativeAOT CLI (`optimize --objstm`, `encrypt --algorithm aes256`, `sign`, `redact`, `compose`), `--root` path sandbox, `--script` batch runner, `--mcp --compact` stdio server |
| Zero-Upload NetWasm Worker | Available | Browser Web Worker (`@pdfx/wasm`) powering PdfX Studio (Redaction, `/ObjStm` Optimizer, AES-256 R6 Vault, Signature/DSS Inspector) |
| Page Rasterization (PDF to PNG) | Non-goal | Use PDF.js, PDFium, or Skia for pixel rendering |

---

## CLI & MCP Quick Start

```bash
# Check version
pdfx --version

# Compile a declarative JSON DocumentSpec into a multi-page PDF
pdfx compose spec.json out.pdf --root ./work

# Inspect version, pages, security, fonts, bookmarks, layers, attachments, and AcroForms
pdfx inspect out.pdf --root ./work

# Audit for fake redactions (dark boxes covering surviving text)
pdfx audit-redactions input.pdf --root ./work

# Permanently excise matching text runs from content streams
pdfx redact input.pdf redacted.pdf "\b\d{3}-\d{2}-\d{4}\b" --root ./work

# Apply watermark / Bates stamp using a byte-preserving incremental save
pdfx stamp out.pdf stamped.pdf --watermark CONFIDENTIAL --bates EX- --root ./work

# Sign with a local PFX (password supplied via environment variable), embed external CMS, or verify
pdfx sign out.pdf signed.pdf --pfx cert.pfx --password-env PFX_PASS --root ./work
pdfx sign-embed prepared.pdf signature.p7s signed.pdf --root ./work
pdfx verify-signatures signed.pdf --root ./work

# Run as a sandboxed MCP stdio server (--compact exposes core tools + tool_search/tool_call)
pdfx --mcp --compact --root ./work
```

> Note: The legacy `render` verb has been renamed to `compose` (it compiles a `DocumentSpec` JSON to PDF, not rasterization). `render` remains temporarily available as a deprecated alias with a warning on `stderr`.

---

## Run PdfX Studio Locally

### 1. Serve the Static Demo
```bash
python3 -m http.server 8080 --directory demo
```
Open `http://localhost:8080` to test the Fake-Redaction Leak Specimen, Security & Font Audit, Incremental Save telemetry, and Lossless Merge directly in the browser.

### 2. Full Local Build (Tests + NuGet + NativeAOT CLI + NetWasm Worker)
```powershell
./scripts/build-all.ps1   # Windows
./scripts/build-all.sh    # macOS / Linux
```

---

## Documentation & Project Info

- [ISO 32000-2 Conformance Map](docs/conformance/iso-32000-2.md) — CI-enforced clause-by-clause conformance table (every `Done` row verified against real xUnit tests)
- [Performance Benchmarks](docs/benchmarks.md) — reproducible head-to-head latency & allocation benchmarks vs. Broadside, PdfPig, and PDFsharp (wins and losses included)
- [Changelog](CHANGELOG.md) — release history and breaking/deprecated changes
- [Roadmap](ROADMAP.md) — planned milestones toward `1.0.0` and explicit non-goals
- [Security Policy](SECURITY.md) — vulnerability reporting and threat model (hostile PDFs, redaction boundaries, `--root` sandbox)
- [Contributing Guide](CONTRIBUTING.md) — .NET 10 + NetWasm SDK setup, tests, `qpdf` verification, and coding standards
- [License](LICENSE) — MIT
