# PdfX Performance Benchmarks

This report documents reproducible, head-to-head benchmarks comparing **PdfX** against three open-source .NET PDF libraries — **Broadside**, **PdfPig**, and **PDFsharp** — across parsing, text extraction, merging, incremental saves, content-stream redaction, declarative layout composition, and AES-128 decryption.

> **Benchmarking philosophy:** Benchmarks are only useful if they are reproducible, validated for correctness, and honest about losses. Every fixture is generated deterministically in code, every iteration validates its output (page counts, extracted character counts, zero surviving PII after redaction), and we explicitly include workloads designed to expose **where PdfX loses** — most notably binary-heavy PDF inspection (`1d`), where PdfX's eager parser loses by 5.76x on speed and 198x on memory to Broadside's lazy parser.

---

## Reproducing These Results

Run the full benchmark suite from the repository root:

```bash
dotnet run -c Release --project benchmarks/PdfX.Benchmarks
```

For a fast ~10-second verification run with fewer iterations:

```bash
dotnet run -c Release --project benchmarks/PdfX.Benchmarks -- --quick
```

Source code for the harness and fixture generator:
- [Program.cs](../benchmarks/PdfX.Benchmarks/Program.cs)
- [BenchmarkFixtures.cs](../benchmarks/PdfX.Benchmarks/BenchmarkFixtures.cs)
- [PdfX.Benchmarks.csproj](../benchmarks/PdfX.Benchmarks/PdfX.Benchmarks.csproj)

---

## Environment & Library Versions

| Component | Details |
|---|---|
| **CPU** | AMD Ryzen 5 PRO 3500U w/ Radeon Vega Mobile Gfx (4 cores / 8 logical processors, 2.10 GHz base) |
| **Memory** | 16 GB RAM (13.9 GB usable) |
| **OS** | Microsoft Windows 11 Home (`10.0.26300`, `win-x64`) |
| **.NET Runtime / SDK** | `.NET 10.0.16` (`net10.0`, Server GC enabled), built with `.NET SDK 11.0.101` |
| **PdfX** | `0.8.0-preview.1` (MIT — zero-reflection, `Span<byte>` lexer/parser, `net10.0` + `net10.0-netwasm`) |
| **Broadside** | `1.1.0-rc.2` + `Broadside.Layout` `1.1.0-rc.2` (prerelease on NuGet) |
| **PdfPig** | `0.1.16` (Apache-2.0 — popular .NET PDF parser & text extractor) |
| **PDFsharp** | `6.2.4` (MIT — latest pure-MIT release prior to `6.5.x` runtime license key checks) |

---

## Methodology & Fixtures

- **Timing & Allocations:** Each scenario executes warmup iterations first (to settle Tiered JIT compilation and validate output invariants), forces a full GC (`GC.Collect` + `WaitForPendingFinalizers` + `GC.Collect`), and then runs 7–35 measured iterations depending on workload weight. Latency is recorded via `Stopwatch.GetTimestamp()` (**Median**, **Mean**, **P95**); managed allocations are recorded per iteration via `GC.GetAllocatedBytesForCurrentThread()` (median bytes).
- **Deterministic Fixtures:** All fixtures are valid PDF 1.7 documents with Flate-compressed streams, shared Standard-14 font resources (`/F1` Helvetica, `/F2` Helvetica-Bold, `/F3` Courier), and `/Info` metadata generated once before timing starts:

| Fixture | Size | Pages | Description |
|---|---:|---:|---|
| `Invoice10Pages` | 11.5 KB | 10 | Structured invoice bundle (26 line items/page, vector rules) |
| `Report100Pages` | 100.0 KB | 100 | Structured telemetry & financial report (30 rows/page) |
| `Document250Pages` | 239.1 KB | 250 | Large multi-chapter reference manual (28 lines/page) |
| `BinaryHeavy10Pages` | 4.00 MB | 10 | 10-page document carrying a 4 MB incompressible embedded binary stream |
| `TextHeavy50Pages` | 54.3 KB | 50 | Dense prose (36 lines/page, ~204,000 total characters) |
| `MergeInputs10x10` | 108.7 KB | 10 × 10 | 10 distinct 10-page invoice packets merged into one 100-page PDF |
| `PiiAndFakeRedaction50Pages` | 32.7 KB | 50 | 150 PII strings (SSNs + emails) + 10 planted "fake redaction" leaks |
| `EncryptedAes128_20Pages` | 12.9 KB | 20 | Standard Security Handler V=4, R=4, AES-128 encrypted document |

---

## Executive Scorecard

| Workload | Latency Winner | Memory Winner | PdfX Result |
|---|---|---|---|
| **1a. Parse & Inspect (10p)** | **PdfX** (`0.296 ms`) | **Broadside** (`40.6 KB`) | 1.44x–1.69x faster; allocates 1.65x more than Broadside |
| **1b. Parse & Inspect (100p)** | **PdfX** (`2.09 ms`) | **Broadside** (`311.3 KB`) | 1.40x–1.87x faster; allocates 1.79x more than Broadside |
| **1c. Parse & Inspect (250p)** | **PdfX** (`4.65 ms`) | **Broadside** (`719.4 KB`) | 1.35x–2.06x faster median; PDFsharp tighter P95; allocates 1.81x more than Broadside |
| **1d. Parse & Inspect (4 MB Binary)** | **Broadside** (`0.363 ms`) | **Broadside** (`40.6 KB`) | **PdfX loses decisively:** 5.76x slower & **198x more memory** than Broadside |
| **2. Text Extraction (50p, ~204k chars)** | **PdfX** (`36.95 ms`) | **PdfX** (`11.36 MB`) | **2.64x faster / 7.4x less memory** than PdfPig; **3.07x faster / 4.0x less memory** than Broadside |
| **3. Document Merge (10 × 10p → 100p)** | **PdfX** (`2.42 ms`) | **Broadside** (`1.35 MB`) | 1.64x faster than Broadside, 4.32x faster than PDFsharp; allocates 16% more than Broadside |
| **4. Incremental Save (1p edit on 100p)** | **PdfX** (`0.658 ms`) | **Broadside** (`714.0 KB`) | 1.94x faster than Broadside Inc, 10.1x faster than PDFsharp; smallest delta (`+1.1 KB`) |
| **5. Redaction + Audit (50p PII)** | **PdfX** (`17.41 ms`) | **PdfX** (`7.09 MB`) | 6.92x faster than Broadside (run-level vs glyph-level; see scope caveats); unique `4.67 ms` leak audit |
| **6. Declarative Layout (50p tables)** | **PdfX.Layout** (`38.16 ms`) | **PdfX.Layout** (`7.04 MB`) | 12.7x faster / 9.9x less memory (Standard-14 single-pass vs full typographic flow engine) |
| **7. AES-128 Decrypt + Open (20p)** | **PdfX** (`0.478 ms`) | **PDFsharp** (`263.6 KB`*) | 2.13x–3.70x faster; PDFsharp allocates 3.5% less (*without text extraction) |

---

## Detailed Results

### 1. Parse & Inspect (Open + Page Count + Metadata)

#### 1a. Small — 10-page Invoice (`11.5 KB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **0.296 ms** | 0.326 ms | 0.458 ms | 67.1 KB | 3,383 ops/s | 1.00x (baseline) | Eager full-object parse + copy |
| Broadside | 0.425 ms | 0.817 ms | 0.841 ms | **40.6 KB** | 2,352 ops/s | 1.44x (1.44x slower) | Lazy XRef/catalog parse |
| PDFsharp | 0.461 ms | 0.551 ms | 0.991 ms | 83.8 KB | 2,168 ops/s | 1.56x (1.56x slower) | Import mode (eager xref + objects) |
| PdfPig | 0.499 ms | 0.528 ms | 0.693 ms | 81.4 KB | 2,006 ops/s | 1.69x (1.69x slower) | Lazy page-tree parse |

#### 1b. Medium — 100-page Report (`100.0 KB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **2.09 ms** | 2.15 ms | 2.32 ms | 556.5 KB | 478.5 ops/s | 1.00x (baseline) | Eager full-object parse + copy |
| PDFsharp | 2.92 ms | 3.36 ms | 4.64 ms | 613.6 KB | 342.4 ops/s | 1.40x (1.40x slower) | Import mode (eager xref + objects) |
| Broadside | 3.83 ms | 3.88 ms | 4.69 ms | **311.3 KB** | 261.0 ops/s | 1.83x (1.83x slower) | Lazy XRef/catalog parse |
| PdfPig | 3.91 ms | 4.15 ms | 5.82 ms | 501.3 KB | 255.9 ops/s | 1.87x (1.87x slower) | Lazy page-tree parse |

#### 1c. Large — 250-page Document (`239.1 KB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **4.65 ms** | 5.51 ms | 10.33 ms | 1.27 MB | 215.2 ops/s | 1.00x (baseline) | Eager full-object parse + copy |
| PDFsharp | 6.29 ms | 6.30 ms | **6.63 ms** | 1.47 MB | 158.9 ops/s | 1.35x (1.35x slower) | Import mode (eager xref + objects) |
| Broadside | 7.14 ms | 7.85 ms | 10.88 ms | **719.4 KB** | 140.0 ops/s | 1.54x (1.54x slower) | Lazy XRef/catalog parse |
| PdfPig | 9.55 ms | 10.16 ms | 15.28 ms | 1.11 MB | 104.7 ops/s | 2.06x (2.06x slower) | Lazy page-tree parse |

#### 1d. Binary-Heavy — 10-page Document + 4 MB Stream Payload (`4.00 MB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| PdfX | 2.09 ms | 3.08 ms | 3.58 ms | 8.05 MB | 477.9 ops/s | 1.00x (baseline) | Eager full-object parse + copy |
| **Broadside** | **0.363 ms** | 0.396 ms | 0.582 ms | **40.6 KB** | **2,754 ops/s** | **0.17x (5.76x faster)** | Lazy XRef/catalog parse |
| PdfPig | 0.483 ms | 0.499 ms | 0.544 ms | 84.2 KB | 2,071 ops/s | 0.23x (4.33x faster) | Lazy page-tree parse |
| PDFsharp | 1.35 ms | 2.25 ms | 3.11 ms | 4.08 MB | 739.3 ops/s | 0.65x (1.55x faster) | Import mode (eager xref + objects) |

---

### 2. Text Extraction / Interpretation (50-page Text-Heavy Document)

End-to-end **Open + Extract All 50 Pages** (`TextHeavy50Pages`, `54.3 KB` compressed, ~204,000 characters). PDFsharp does not provide a built-in text extraction API.

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Extracted / Pages/sec |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **36.95 ms** | 40.24 ms | 77.27 ms | **11.36 MB** | **27.1 ops/s** | 1.00x (baseline) | 204,071 chars (**1,353 pg/s**) |
| PdfPig | 97.37 ms | 97.12 ms | 106.8 ms | 84.59 MB | 10.3 ops/s | 2.64x (2.64x slower) | 202,123 chars (514 pg/s) |
| Broadside | 113.6 ms | 111.3 ms | 126.4 ms | 45.53 MB | 8.81 ops/s | 3.07x (3.07x slower) | 204,023 chars (440 pg/s) |

---

### 3. Document Merge (10 × 10-page PDFs → 100-page Output)

End-to-end **Open all 10 source PDFs + Merge into 100-page PDF + Serialize to bytes**. PdfPig does not provide a document page-import merger.

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Output Size |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **2.42 ms** | 3.55 ms | 8.55 ms | 1.57 MB | **412.7 ops/s** | 1.00x (baseline) | 106.5 KB output |
| Broadside | 3.97 ms | 5.01 ms | 9.57 ms | **1.35 MB** | 251.9 ops/s | 1.64x (1.64x slower) | 108.5 KB output |
| PDFsharp | 10.46 ms | 13.60 ms | 24.64 ms | 2.89 MB | 95.6 ops/s | 4.32x (4.32x slower) | 109.1 KB output |

---

### 4. Incremental Save vs Full Rewrite (Modify 1 Page of 100-page PDF)

#### 4a. End-to-End (Open 100-page PDF + Stamp/Modify Page 1 + Save)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX (Incremental) | Written / Appended Bytes |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX (Incremental)** | **0.658 ms** | 0.671 ms | 0.852 ms | 816.5 KB | **1,519 ops/s** | 1.00x (baseline) | **+1.1 KB appended** (101.1 KB total) |
| Broadside (Incremental) | 1.28 ms | 1.67 ms | 1.74 ms | **714.0 KB** | 784.2 ops/s | 1.94x (1.94x slower) | +2.3 KB appended (102.3 KB total) |
| PdfX (Full Rewrite) | 1.78 ms | 1.82 ms | 2.00 ms | 1.09 MB | 560.6 ops/s | 2.71x (2.71x slower) | 100.0 KB rewritten |
| Broadside (Full Rewrite) | 2.04 ms | 2.07 ms | 2.31 ms | 873.3 KB | 490.6 ops/s | 3.10x (3.10x slower) | 101.7 KB rewritten |
| PDFsharp (Full Rewrite) | 6.63 ms | 7.01 ms | 8.12 ms | 1.90 MB | 150.8 ops/s | 10.08x (10.08x slower) | 104.4 KB rewritten |

#### 4b. Save-Only Isolation (Pre-Opened & Modified 100-page PdfX Document)

| Mode | Median | Mean | P95 | Allocated | Throughput | vs Incremental | Serialization Delta |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX Incremental Save** | **0.100 ms** | 0.101 ms | 0.137 ms | **220.5 KB** | **10,030 ops/s** | 1.00x (baseline) | **+1.1 KB appended** (orig 100.0 KB copied verbatim) |
| PdfX Full Rewrite Save | 1.55 ms | 1.57 ms | 1.67 ms | 519.8 KB | 644.2 ops/s | 15.57x (15.57x slower) | 100.0 KB re-serialized (mark-and-sweep GC + XRef rebuild) |

---

### 5. Content-Stream Redaction & Fake-Redaction Audit (50-page PII Document)

Audit & permanently excise 150 regex PII matches (100 SSNs + 50 emails) across 50 pages (`PiiAndFakeRedaction50Pages`), plus detect 10 planted "fake redactions" (opaque black rectangles drawn over surviving text runs). Both PdfX and Broadside are verified post-save to ensure zero surviving PII text remains extractable.

| Library / Operation | Median | Mean | P95 | Allocated | Throughput | vs PdfX (PII Redact + Save) | Verified Findings / Redactions |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX (Fake-Redaction Audit)** | **4.67 ms** | 5.53 ms | 8.22 ms | **5.41 MB** | **214.3 ops/s** | 0.27x (3.73x faster) | 10 leaks caught (10 dark rects) |
| **PdfX (PII Redact + Save)** | **17.41 ms** | 17.18 ms | 25.14 ms | **7.09 MB** | **57.4 ops/s** | 1.00x (baseline) | 150 PII runs excised |
| PdfX (Audit + PII Redact + Save) | 17.82 ms | 18.83 ms | 23.64 ms | 12.27 MB | 56.1 ops/s | 1.02x (1.02x slower) | 10 leaks + 150 PII runs excised |
| Broadside (PII Redact + Save) | 120.5 ms | 116.8 ms | 133.9 ms | 26.80 MB | 8.30 ops/s | 6.92x (6.92x slower) | 2,800 glyphs excised |

---

### 6. Declarative Layout Composition (Multi-Table Ledger Report, 1,580 Rows)

Generate a ~50-page report consisting of 10 sections, each with a heading, intro paragraph, and a 158-row × 5-column auto-paginating table with repeating headers, then serialize to `byte[]`.

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX.Layout | Pages & Output Size |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX.Layout** | **38.16 ms** | 38.88 ms | 50.08 ms | **7.04 MB** | **26.2 ops/s** | 1.00x (baseline) | 50 pages, 111.3 KB (Standard-14) |
| Broadside.Layout (Untagged) | 484.5 ms | 488.1 ms | 538.0 ms | 69.70 MB | 2.06 ops/s | 12.70x (12.70x slower) | 48 pages, 150.7 KB (Flow layout) |

---

### 7. AES-128 Decryption + Open & Inspect (20-page Encrypted PDF)

Unlock a Standard Security Handler V=4, R=4, AES-128 encrypted 20-page PDF with user password, verify page count, and extract page 1 text (PDFsharp verifies `/Info.Title` instead since it has no text extractor).

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Scope / Notes |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **0.478 ms** | 0.492 ms | 0.542 ms | 273.1 KB | **2,092 ops/s** | 1.00x (baseline) | Eager full-doc decrypt + p1 text |
| PDFsharp | 1.02 ms | 1.13 ms | 1.80 ms | **263.6 KB** | 984.3 ops/s | 2.13x (2.13x slower) | Decrypt + inspect (no text extractor) |
| Broadside | 1.14 ms | 1.39 ms | 2.19 ms | 590.9 KB | 879.1 ops/s | 2.38x (2.38x slower) | Lazy decrypt + p1 text |
| PdfPig | 1.77 ms | 1.80 ms | 2.05 ms | 1.06 MB | 565.9 ops/s | 3.70x (3.70x slower) | Lazy decrypt + p1 text |

---

## Honest Analysis: Where PdfX Loses & Where PdfX Wins

### Where PdfX Loses (and Why)

1. **Binary-Heavy / Scanned PDF Inspection (`1d`: 10 pages + 4 MB stream) — Major Loss**
   - **Result:** Broadside (`0.363 ms`, `40.6 KB`) is **5.76x faster** and allocates **198x less memory** than PdfX (`2.09 ms`, `8.05 MB`). PdfPig (`0.483 ms`, `84.2 KB`) is **4.33x faster** and allocates **96x less memory**. Even PDFsharp (`1.35 ms`, `4.08 MB`) beats PdfX by 1.55x on speed and 2x on memory.
   - **Root cause:** `PdfDocument.Open` in [PdfDocument.cs](../src/PdfX.Core/Document/PdfDocument.cs#L86-L111) makes two eager full-file allocations:
     1. It calls `parser.ParseAll()`, which eagerly resolves every indirect object in the XRef table — including copying the 4 MB binary stream into a `byte[]` even though the caller only asked for `PageCount` and `Title`.
     2. It copies the entire input span via `_originalBytes = pdfBytes.ToArray()` (another 4 MB) up front so that `Save(Incremental = true)` can later preserve original bytes.
   - **Impact:** On multi-megabyte scanned PDFs or PDFs with large embedded attachments, if you only need metadata, page counts, or to touch a single page, **Broadside and PdfPig are dramatically better choices today**.

2. **Managed Memory Footprint Across Structural Read/Write Workloads (`1a`–`1c`, `3`, `4`)**
   - **Result:** **Broadside allocates less managed memory than PdfX on every Parse & Inspect size** (`40.6 KB` vs `67.1 KB` at 10p; `311.3 KB` vs `556.5 KB` at 100p; `719.4 KB` vs `1.27 MB` at 250p), on **10 × 10-page Merge** (`1.35 MB` vs `1.57 MB`), and on **100-page Incremental Save** (`714.0 KB` vs `816.5 KB`). **PdfPig** also allocates less than PdfX on 100p and 250p Parse & Inspect (`501.3 KB` and `1.11 MB`).
   - **Root cause:** Beyond eager parsing and `_originalBytes`, `PdfPageOperations.Merge` deep-clones every reachable indirect object (`CloneGraph`) and copies each stream's `RawBytes.ToArray()`, whereas Broadside streams raw object payloads lazily out of the source backing memory.

3. **P95 Tail Latency on 250-page Parse (`1c`)**
   - **Result:** While PdfX leads median latency (`4.65 ms` vs PDFsharp `6.29 ms` and Broadside `7.14 ms`), **PDFsharp delivers a tighter P95** (`6.63 ms` vs PdfX `10.33 ms`) because PdfX's eager `1.27 MB` per-open allocation triggers more frequent GC cycles under sustained single-thread pressure.

4. **Important Scope Differences Where Faster Numbers Reflect Narrower Feature Scope**
   - **Declarative Layout (`6`):** PdfX.Layout's 12.7x speedup (`38.16 ms` vs `484.5 ms`) and 9.9x lower allocations (`7.04 MB` vs `69.70 MB`) reflect a deliberate architectural split, not apples-to-apples feature parity. `PdfX.Layout` is a single-pass, Standard-14 (Helvetica) line-wrapper and table generator with no TrueType font embedding/subsetting, complex script shaping, BiDi, hyphenation, or PDF/UA structure tagging. `Broadside.Layout` is a full typographic flow engine doing significantly deeper layout and font work.
   - **Redaction (`5`):** PdfX's 6.92x speedup (`17.41 ms` vs `120.5 ms`) reflects **text-run-level excision** (`Tj`/`TJ` operators matching a regex are excised and replaced as runs), whereas Broadside performs **glyph-level geometric redaction** (computing exact quad-point bounds and splitting partial runs, excising 2,800 individual glyphs with full graphics/annotation sanitization). If a single `Tj` operator contains both non-sensitive prose and a mid-run PII token, PdfX excises the whole run while Broadside splits at glyph boundaries.

---

### Where PdfX Wins (and Why)

1. **Text Extraction Throughput & Memory Efficiency (`2`)**
   - **Result:** `36.95 ms` (**1,353 pages/sec**, `11.36 MB`) for 50 pages (~204k chars) — **2.64x faster** and **7.4x less memory than PdfPig** (`97.37 ms`, `84.59 MB`), and **3.07x faster** and **4.0x less memory than Broadside** (`113.6 ms`, `45.53 MB`).
   - **Why:** `PdfLexer` operates directly on `ReadOnlySpan<byte>` without intermediate token objects, and `PdfTextInterpreter` emits decoded `PdfTextRun` records instead of allocating one heap object per character (unlike PdfPig's per-glyph `Letter` model).

2. **Incremental Save Latency & Minimal Appended Delta (`4a` & `4b`)**
   - **Result:** End-to-end 1-page stamp + incremental save on a 100-page PDF runs in **`0.658 ms`** (`1,519 ops/s`) — **1.94x faster than Broadside Incremental** (`1.28 ms`), **2.71x faster than PdfX Full Rewrite** (`1.78 ms`), and **10.1x faster than PDFsharp** (`6.63 ms`) — appending just **`+1.1 KB`** (less than half Broadside's `+2.3 KB`).
   - In save-only isolation (`4b`), PdfX Incremental Save takes **`0.100 ms`** (`10,030 ops/s`, `220.5 KB`) vs **`1.55 ms`** for Full Rewrite (**15.6x faster**), copying the original `100.0 KB` verbatim so prior digital signatures remain cryptographically intact.

3. **Document Merge Throughput (`3`)**
   - **Result:** `2.42 ms` (`412.7 ops/s`) to open, merge, and serialize 10 × 10-page PDFs (100 pages total) — **1.64x faster than Broadside** (`3.97 ms`) and **4.32x faster than PDFsharp** (`10.46 ms`), while preserving nested outline trees, AcroForm field collision renaming, OCG layers, and embedded attachments.

4. **Built-In Fake-Redaction Security Auditing (`5`)**
   - **Result:** `PdfRedactor.AuditFakeRedactions` inspects all 50 pages for opaque dark rectangles painted over surviving text in **`4.67 ms`** (`214 docs/sec`, `5.41 MB`), reliably catching all 10 planted leaks. None of the other benchmarked libraries ship a built-in covered-text security auditor.

5. **AES-128 Decryption (`7`)**
   - **Result:** `0.478 ms` (`2,092 ops/s`, `273.1 KB`) — **2.13x faster than PDFsharp**, **2.38x faster than Broadside**, and **3.70x faster than PdfPig**, even though PdfX eagerly decrypts all 20 pages up front while Broadside and PdfPig decrypt lazily.

6. **Lightweight Server & WebAssembly (`NetWasm`) Report Generation (`6`)**
   - **Result:** `38.16 ms` (`7.04 MB`, `111.3 KB` PDF output) for a 50-page, 1,580-row multi-table report with zero reflection, zero native dependencies, and full `net10.0-netwasm` compatibility.

---

## Concrete Optimization Targets Revealed by This Suite

Publishing honest losses directly informs what to optimize next in `PdfX.Core`:

1. **Lazy Object Loading & Zero-Copy Stream Slices (fixes `1d` and cuts `1a`–`1c`, `4` allocations):**
   `PdfParser` already implements on-demand `ResolveObject(int objNum)`, yet `PdfDocument.Open` calls `ParseAll()` eagerly and clones `_originalBytes = pdfBytes.ToArray()`. Keeping the caller's `ReadOnlyMemory<byte>` (or slicing stream payloads lazily as `ReadOnlyMemory<byte>`) and resolving objects on demand will bring `1d` binary-heavy parse memory from `8.05 MB` down toward `< 100 KB`.
2. **Cached Page Tree (`GetPageRefs()`):**
   Currently `PdfDocument.PageCount` and `GetPageContentBytes(int)` traverse `/Pages` on every call; caching the flattened page list (invalidated on page mutations) eliminates redundant tree walks in tight page loops.
3. **Zero-Copy Stream Transfer in `PdfPageOperations.Merge`:**
   Sharing immutable `ReadOnlyMemory<byte>` stream buffers instead of `stm.RawBytes.ToArray()` in `CloneGraph` will close the 16% allocation gap with Broadside on Merge (`3`).

---

## Caveats & Limitations

- **Synthetic vs. real-world PDFs:** Deterministic generated fixtures use clean Standard-14 Type1 fonts, Flate streams, and classic XRef tables. Real-world enterprise PDFs frequently contain subsetted TrueType/CFF/Type0 CJK fonts, large `ToUnicode` CMaps, deep Form XObject trees, PDF 1.5+ compressed `/ObjStm` & `/XRef` streams, JPEG2000/JBIG2 images, and damaged cross-reference tables. Performance ratios can shift substantially on messy corpora.
- **Single-threaded execution:** All measurements run single-threaded on one Windows x64 laptop with Server GC. Concurrent multi-tenant server throughput, GC pause behavior under memory pressure, and WebAssembly (`NetWasm`) AOT performance are not measured here.
- **Prerelease comparison target:** `Broadside 1.1.0-rc.2` is a release candidate and `PdfX 0.8.0-preview.1` is a preview release; both libraries are actively evolving and future versions should be re-benchmarked using the command at the top of this document.
