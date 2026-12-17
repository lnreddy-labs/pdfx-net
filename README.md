# PdfX v0.7 — Zero-Upload NetWasm PDF Engine, Security Auditor & Agent CLI/MCP

[![Build, Test, qpdf-Verify & Deploy Pages](https://github.com/NReddy123/pdfx-net/actions/workflows/ci-publish.yml/badge.svg)](https://github.com/NReddy123/pdfx-net/actions/workflows/ci-publish.yml)
[![Live Demo](https://img.shields.io/badge/Live%20Demo-PdfX%20Studio%20(NetWasm)-2563EB)](https://nreddy123.github.io/pdfx-net/)

A reflection-free, `Span<byte>`-based PDF 1.4–2.0 engine targeting **NuGet (`net10.0;net10.0-netwasm`)**, **npm (`@pdfx/wasm`)**, and a **NativeAOT CLI / MCP Server (`pdfx`)** from one C# codebase.

**[Try PdfX Studio v0.7 Live on GitHub Pages (100% Zero-Upload NetWasm C# Worker)](https://nreddy123.github.io/pdfx-net/)**

## What's New in Phase 2 (v0.7.0-preview.1)

* **Fake-Redaction Security Auditor (`PdfRedactor.AuditFakeRedactions`):** Scans page content streams for opaque black/dark rectangles painted over surviving text bytes and exposes the exact leaked strings before true excision.
* **Byte-Preserving Incremental Saves (`PdfWriter.WriteIncrementalUpdate`):** Appends only dirty/added objects with a linked `/Prev` XRef section while leaving original PDF bytes byte-for-byte intact—with automatic fallback to a clean full rewrite if damaged XRef/object generation headers are detected.
* **Lossless Merge & Extract (`PdfPageOperations`):** Auto-creates nested document bookmarks (`/Outlines`), rewires internal `/Link` destinations, preserves interactive AcroForm fields (auto-namespacing field collisions like `Doc2_FieldName`), merges OCG layers (`/OCProperties`), and carries over `/EmbeddedFiles` attachments.
* **PDF Security Handler & Font-Embedding Audit (`PdfSecurityHandler`, `PdfFontAuditor`):** Inspects `/Encrypt` dictionaries and `/P` permissions, decrypts RC4-40/128, AES-128, and AES-256 PDFs (plus AES-128/RC4-128 encryption), and audits Standard 14 vs Embedded/Subset fonts across every page.
* **Agent-Native CLI + `--compact` Sandboxed MCP Server (`src/PdfX.Cli`):** Single-binary NativeAOT CLI supporting `inspect`, `audit-redactions`, `redact`, `stamp`, `render`, `schema`, `--script <batch.json>`, and `--mcp --compact --root <dir>` (exposing 3 core tools + `tool_search`/`tool_call` to minimize LLM context tokens).
* **CI `qpdf --check` Structural Verification:** GitHub Actions independently validates generated, incrementally saved, and redacted PDFs with `qpdf`.
* **PdfX Studio v0.7 (`demo/`):** Adds a **Named Undo/Redo bar** (surviving downloads), a live **Fake-Redaction Leak Specimen**, visual **Security & Font Audit cards**, **Incremental Save** byte telemetry, and **Lossless Merge** controls.

## Quick Start

### 1. Run PdfX Studio v0.7 Immediately (Zero Setup)
```bash
python3 -m http.server 8080 --directory demo
```
Open `http://localhost:8080` — it loads straight onto the **Fake-Redacted Leak Specimen** so you can see the covered-text auditor expose hidden SSNs/emails under black boxes, then click **Permanently Excise PII** to watch the leak count drop to 0.

### 2. Build, Test, Pack & Switch Demo to NetWasm C# Worker
```powershell
./scripts/build-all.ps1   # Windows
./scripts/build-all.sh    # macOS / Linux
```
