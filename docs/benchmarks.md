# PdfX Performance Benchmarks

This report documents reproducible, head-to-head benchmarks comparing **PdfX** against three open-source .NET PDF libraries — **Broadside**, **PdfPig**, and **PDFsharp** — across parsing, text extraction, merging, incremental saves, glyph-level content-stream redaction, declarative layout composition, and AES-128 decryption.

> **Benchmarking philosophy:** Benchmarks are only useful if they are reproducible, validated for correctness, and honest about trade-offs and losses. Every fixture is generated deterministically in code, every iteration validates its output (page counts, extracted character counts, zero surviving PII after redaction), and we explicitly report both where PdfX leads and where it loses or trades throughput for precision (including the before/after impact of moving PdfX from eager parsing to lazy zero-copy parsing).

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
| **PdfX** | `0.8.0-preview.1+` (`main` with lazy XRef parsing, zero-copy `ReadOnlyMemory<byte>` stream slicing, cached page tree, and glyph-level redaction; MIT) |
| **Broadside** | `1.1.0-rc.2` + `Broadside.Layout` `1.1.0-rc.2` (MIT prerelease on NuGet) |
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
| **1a. Parse & Inspect (10p)** | **PdfX** (`0.258 ms`) | **PdfX** (`27.2 KB`) | **1.52x–2.25x faster**; **1.49x–3.08x less memory** than all peers |
| **1b. Parse & Inspect (100p)** | **PdfX** (`1.39 ms`) | **PdfX** (`222.2 KB`) | **2.47x–3.31x faster**; **1.40x–2.76x less memory** than all peers |
| **1c. Parse & Inspect (250p)** | **PdfX** (`3.09 ms`) | **PdfX** (`524.6 KB`) | **1.94x–3.07x faster** (P95 `4.93 ms` also best); **1.37x–2.80x less memory** |
| **1d. Parse & Inspect (4 MB Binary)** | **PdfX** (`0.169 ms`) | **PdfX** (`27.1 KB`) | **3.70x faster & 1.50x less memory than Broadside** (flipped from a 5.76x / 198x loss!) |
| **2. Text Extraction (50p, ~204k chars)** | **PdfX** (`33.56 ms`) | **PdfX** (`10.10 MB`) | **2.90x faster / 8.4x less memory** than PdfPig; **3.44x faster / 4.5x less memory** than Broadside |
| **3. Document Merge (10 × 10p → 100p)** | **PdfX** (`2.86 ms`) | **PdfX** (`1.24 MB`) | **1.43x faster & 8% less memory** than Broadside; **3.81x faster & 2.3x less memory** than PDFsharp |
| **4a. Incremental Save (1p edit on 100p)** | **PdfX** (`0.478 ms`) | **PdfX** (`444.9 KB`) | **2.63x faster & 1.60x less memory** than Broadside Inc; smallest delta (`+1.1 KB`). *(Full Rewrite loses slightly to Broadside: `2.29 ms` vs `2.04 ms`.)* |
| **5. Glyph-Level Redact + Audit (50p)** | **PdfX** (`40.78 ms`) | **PdfX** (`20.22 MB`) | **2.81x faster & 25% less memory** than Broadside with true sub-run glyph splitting; unique `9.68 ms` glyph-level leak audit |
| **6. Declarative Layout (50p tables)** | **PdfX.Layout** (`30.77 ms`) | **PdfX.Layout** (`6.85 MB`) | 16.1x faster / 10.2x less memory *(narrower scope: Standard-14 single-pass vs full typographic flow engine)* |
| **7. AES-128 Decrypt + Open (20p)** | **PdfX** (`0.562 ms`) | **PdfX** (`245.8 KB`) | **1.62x–2.64x faster** and lowest memory across all peers |

---

## Before vs. After: Impact of Lazy Parsing, Zero-Copy Streams & Glyph-Level Redaction

This suite previously exposed major losses when `PdfDocument.Open` eagerly parsed all indirect objects and copied `_originalBytes = pdfBytes.ToArray()`. Replacing eager parsing with lazy XRef-only open, `ReadOnlyMemory<byte>` zero-copy stream slicing, and a cached page tree produced the following real deltas on this exact machine:

| Workload | PdfX Before (Eager + Copy) | PdfX After (Lazy + Zero-Copy) | Delta |
|---|---:|---:|---|
| **1d. 4 MB Binary Parse** | `2.09 ms` / `8.05 MB` *(lost 5.76x & 198x to Broadside)* | **`0.169 ms` / `27.1 KB`** *(beats Broadside 3.70x & 1.50x)* | **12.4x faster, 297x less memory** |
| **1a. 10p Parse** | `0.296 ms` / `67.1 KB` | **`0.258 ms` / `27.2 KB`** | **1.15x faster, 2.47x less memory** |
| **1b. 100p Parse** | `2.09 ms` / `556.5 KB` | **`1.39 ms` / `222.2 KB`** | **1.50x faster, 2.50x less memory** |
| **1c. 250p Parse** | `4.65 ms` (P95 `10.33 ms`) / `1.27 MB` | **`3.09 ms` (P95 `4.93 ms`) / `524.6 KB`** | **1.50x faster (2.1x P95), 2.48x less memory** |
| **3. Merge 10 × 10p** | `2.42 ms` / `1.57 MB` | **`2.86 ms` / `1.24 MB`** | **21% less memory** *(minor lazy-lookup latency overhead)* |
| **4a. Incremental Save 100p** | `0.658 ms` / `816.5 KB` | **`0.478 ms` / `444.9 KB`** | **1.38x faster, 1.84x less memory** |
| **5. PII Redact + Save 50p** | `17.41 ms` / `7.09 MB` *(whole-run excision)* | **`40.78 ms` / `20.22 MB`** *(glyph-level sub-run splitting)* | **2.34x slower / 2.85x more memory** *(intentional accuracy upgrade; still 2.81x faster than Broadside)* |

---

## Detailed Results

### 1. Parse & Inspect (Open + Page Count + Metadata)

#### 1a. Small — 10-page Invoice (`11.5 KB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **0.258 ms** | 0.261 ms | **0.295 ms** | **27.2 KB** | **3,883 ops/s** | 1.00x (baseline) | Lazy XRef + zero-copy streams |
| PDFsharp | 0.393 ms | 0.462 ms | 0.822 ms | 83.8 KB | 2,548 ops/s | 1.52x (1.52x slower) | Import mode (eager xref + objects) |
| PdfPig | 0.516 ms | 0.555 ms | 0.692 ms | 81.4 KB | 1,938 ops/s | 2.00x (2.00x slower) | Lazy page-tree parse |
| Broadside | 0.578 ms | 0.579 ms | 0.627 ms | 40.6 KB | 1,729 ops/s | 2.25x (2.25x slower) | Lazy XRef/catalog parse |

#### 1b. Medium — 100-page Report (`100.0 KB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **1.39 ms** | 1.44 ms | **1.66 ms** | **222.2 KB** | **717.4 ops/s** | 1.00x (baseline) | Lazy XRef + zero-copy streams |
| Broadside | 3.44 ms | 3.49 ms | 3.79 ms | 311.3 KB | 290.7 ops/s | 2.47x (2.47x slower) | Lazy XRef/catalog parse |
| PDFsharp | 3.54 ms | 4.05 ms | 4.08 ms | 613.6 KB | 282.2 ops/s | 2.54x (2.54x slower) | Import mode (eager xref + objects) |
| PdfPig | 4.61 ms | 4.84 ms | 6.50 ms | 501.3 KB | 216.9 ops/s | 3.31x (3.31x slower) | Lazy page-tree parse |

#### 1c. Large — 250-page Document (`239.1 KB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **3.09 ms** | 3.47 ms | **4.93 ms** | **524.6 KB** | **323.7 ops/s** | 1.00x (baseline) | Lazy XRef + zero-copy streams |
| PDFsharp | 5.99 ms | 6.13 ms | 7.35 ms | 1.47 MB | 167.0 ops/s | 1.94x (1.94x slower) | Import mode (eager xref + objects) |
| Broadside | 7.04 ms | 8.24 ms | 10.37 ms | 719.4 KB | 142.1 ops/s | 2.28x (2.28x slower) | Lazy XRef/catalog parse |
| PdfPig | 9.50 ms | 10.19 ms | 15.52 ms | 1.11 MB | 105.3 ops/s | 3.07x (3.07x slower) | Lazy page-tree parse |

#### 1d. Binary-Heavy — 10-page Document + 4 MB Stream Payload (`4.00 MB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **0.169 ms** | 0.190 ms | **0.301 ms** | **27.1 KB** | **5,928 ops/s** | 1.00x (baseline) | Lazy XRef + zero-copy streams |
| PdfPig | 0.508 ms | 0.548 ms | 0.735 ms | 84.2 KB | 1,967 ops/s | 3.01x (3.01x slower) | Lazy page-tree parse |
| Broadside | 0.624 ms | 0.777 ms | 1.13 ms | 40.6 KB | 1,603 ops/s | 3.70x (3.70x slower) | Lazy XRef/catalog parse |
| PDFsharp | 1.27 ms | 2.34 ms | 4.76 ms | 4.08 MB | 786.2 ops/s | 7.54x (7.54x slower) | Import mode (eager xref + objects) |

---

### 2. Text Extraction / Interpretation (50-page Text-Heavy Document)

End-to-end **Open + Extract All 50 Pages** (`TextHeavy50Pages`, `54.3 KB` compressed, ~204,000 characters). PDFsharp does not provide a built-in text extraction API.

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Extracted / Pages/sec |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **33.56 ms** | 45.10 ms | **83.06 ms** | **10.10 MB** | **29.8 ops/s** | 1.00x (baseline) | 204,071 chars (**1,490 pg/s**) |
| PdfPig | 97.22 ms | 98.02 ms | 109.2 ms | 84.59 MB | 10.3 ops/s | 2.90x (2.90x slower) | 202,123 chars (514 pg/s) |
| Broadside | 115.5 ms | 115.5 ms | 131.5 ms | 45.53 MB | 8.66 ops/s | 3.44x (3.44x slower) | 204,023 chars (433 pg/s) |

---

### 3. Document Merge (10 × 10-page PDFs → 100-page Output)

End-to-end **Open all 10 source PDFs + Merge into 100-page PDF + Serialize to bytes**. PdfPig does not provide a document page-import merger.

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Output Size |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **2.86 ms** | 4.12 ms | **9.70 ms** | **1.24 MB** | **349.7 ops/s** | 1.00x (baseline) | 106.5 KB output |
| Broadside | 4.10 ms | 5.48 ms | 11.46 ms | 1.35 MB | 244.0 ops/s | 1.43x (1.43x slower) | 108.5 KB output |
| PDFsharp | 10.91 ms | 12.72 ms | 17.83 ms | 2.88 MB | 91.7 ops/s | 3.81x (3.81x slower) | 109.1 KB output |

---

### 4. Incremental Save vs Full Rewrite (Modify 1 Page of 100-page PDF)

#### 4a. End-to-End (Open 100-page PDF + Stamp/Modify Page 1 + Save)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX (Incremental) | Written / Appended Bytes |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX (Incremental)** | **0.478 ms** | 0.609 ms | **1.13 ms** | **444.9 KB** | **2,091 ops/s** | 1.00x (baseline) | **+1.1 KB appended** (101.1 KB total) |
| Broadside (Incremental) | 1.26 ms | 1.68 ms | 1.73 ms | 714.0 KB | 794.4 ops/s | 2.63x (2.63x slower) | +2.3 KB appended (102.3 KB total) |
| Broadside (Full Rewrite) | 2.04 ms | 2.15 ms | 2.66 ms | 873.3 KB | 489.5 ops/s | 4.27x (4.27x slower) | 101.7 KB rewritten |
| PdfX (Full Rewrite) | 2.29 ms | 3.12 ms | 2.77 ms | 891.1 KB | 437.3 ops/s | 4.78x (4.78x slower) | 100.0 KB rewritten |
| PDFsharp (Full Rewrite) | 6.64 ms | 7.29 ms | 11.66 ms | 1.89 MB | 150.5 ops/s | 13.89x (13.89x slower) | 104.4 KB rewritten |

#### 4b. Save-Only Isolation (Pre-Opened & Modified 100-page PdfX Document)

| Mode | Median | Mean | P95 | Allocated | Throughput | vs Incremental | Serialization Delta |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX Incremental Save** | **0.123 ms** | 0.130 ms | **0.186 ms** | **208.5 KB** | **8,137 ops/s** | 1.00x (baseline) | **+1.1 KB appended** (orig 100.0 KB copied verbatim) |
| PdfX Full Rewrite Save | 1.66 ms | 1.82 ms | 2.33 ms | 557.1 KB | 601.7 ops/s | 13.52x (13.52x slower) | 100.0 KB re-serialized (mark-and-sweep GC + XRef rebuild) |

---

### 5. Content-Stream Redaction & Fake-Redaction Audit (50-page PII Document)

Audit & permanently excise 150 regex PII matches (100 SSNs + 50 emails) across 50 pages (`PiiAndFakeRedaction50Pages`), plus detect 10 planted "fake redactions" (opaque black rectangles drawn over surviving text runs). Both PdfX and Broadside perform **glyph/sub-run-level excision** (preserving surrounding non-sensitive text in the same operator) and are verified post-save to ensure zero surviving PII text remains extractable.

| Library / Operation | Median | Mean | P95 | Allocated | Throughput | vs PdfX (PII Redact + Save) | Verified Findings / Redactions |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX (Fake-Redaction Audit)** | **9.68 ms** | 9.78 ms | **11.68 ms** | **6.80 MB** | **103.3 ops/s** | 0.24x (4.21x faster) | 10 leaks caught (10 dark rects) |
| **PdfX (PII Redact + Save)** | **40.78 ms** | 41.96 ms | **50.00 ms** | **20.22 MB** | **24.5 ops/s** | 1.00x (baseline) | 150 PII sub-runs excised |
| PdfX (Audit + PII Redact + Save) | 50.03 ms | 50.87 ms | 58.84 ms | 26.87 MB | 20.0 ops/s | 1.23x (1.23x slower) | 10 leaks + 150 PII sub-runs excised |
| Broadside (PII Redact + Save) | 114.8 ms | 122.2 ms | 154.8 ms | 26.80 MB | 8.71 ops/s | 2.81x (2.81x slower) | 2,800 glyphs excised |

---

### 6. Declarative Layout Composition (Multi-Table Ledger Report, 1,580 Rows)

Generate a ~50-page report consisting of 10 sections, each with a heading, intro paragraph, and a 158-row × 5-column auto-paginating table with repeating headers, then serialize to `byte[]`.

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX.Layout | Pages & Output Size |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX.Layout** | **30.77 ms** | 31.13 ms | **37.98 ms** | **6.85 MB** | **32.5 ops/s** | 1.00x (baseline) | 50 pages, 111.3 KB (Standard-14) |
| Broadside.Layout (Untagged) | 495.3 ms | 509.6 ms | 569.5 ms | 69.70 MB | 2.02 ops/s | 16.10x (16.10x slower) | 48 pages, 150.7 KB (Flow layout) |

---

### 7. AES-128 Decryption + Open & Inspect (20-page Encrypted PDF)

Unlock a Standard Security Handler V=4, R=4, AES-128 encrypted 20-page PDF with user password, verify page count, and extract page 1 text (PDFsharp verifies `/Info.Title` instead since it has no text extractor).

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Scope / Notes |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **0.562 ms** | 0.588 ms | **0.741 ms** | **245.8 KB** | **1,778 ops/s** | 1.00x (baseline) | Full-doc decrypt + p1 text |
| PDFsharp | 0.914 ms | 1.16 ms | 2.19 ms | 263.6 KB | 1,094 ops/s | 1.62x (1.62x slower) | Decrypt + inspect (no text extractor) |
| Broadside | 1.12 ms | 1.33 ms | 2.36 ms | 590.9 KB | 894.5 ops/s | 1.99x (1.99x slower) | Lazy decrypt + p1 text |
| PdfPig | 1.48 ms | 1.54 ms | 1.78 ms | 1.06 MB | 673.8 ops/s | 2.64x (2.64x slower) | Lazy decrypt + p1 text |

---

## Honest Analysis: Remaining Trade-Offs, Losses & Scope Caveats

Even after fixing the lazy-parsing bottleneck, there are still places where PdfX loses or trades speed against deeper feature scope:

1. **Full Rewrite of a 100-Page PDF (`4a` Full Rewrite) — Slight Loss to Broadside**
   - **Result:** `Broadside (Full Rewrite)` (`2.04 ms`, `873.3 KB`) edges out `PdfX (Full Rewrite)` (`2.29 ms`, `891.1 KB`) by **1.12x on latency** and **2% on memory**.
   - **Why:** When rewriting all 100 pages non-incrementally, PdfX resolves every reachable indirect object on demand through `TryGetObject` and runs a mark-and-sweep reachability pass plus deterministic dictionary key sorting. (For edits on existing PDFs, PdfX's `Incremental = true` path at `0.478 ms` / `444.9 KB` is **4.8x faster**.)

2. **Glyph-Level Redaction Cost vs. Whole-Run Excision (`5`)**
   - Upgrading `PdfRedactor` from whole-run excision (`17.41 ms`, `7.09 MB`) to true **glyph-boundary sub-run splitting** (`40.78 ms`, `20.22 MB`) and glyph-level fake-redaction auditing (`4.67 ms` → `9.68 ms`) increased per-glyph bookkeeping allocations. While PdfX remains **2.81x faster and 25% leaner than Broadside** (`114.8 ms`, `26.80 MB`), pooling per-glyph buffers (`ArrayPool` / struct lists) is a straightforward future win.
   - Note also: Broadside's redactor additionally sanitizes overlapping vector graphics paths and image regions clipped by redaction boxes; PdfX currently targets text glyphs, `/Redact` annotations, metadata, AcroForm values, annotations, bookmarks, and `/PieceInfo`.

3. **Declarative Layout Scope Difference (`6`)**
   - `PdfX.Layout`'s **16.1x speedup** (`30.77 ms` vs `495.3 ms`) and **10.2x lower memory** (`6.85 MB` vs `69.70 MB`) reflect a narrower layout scope, not feature parity. `PdfX.Layout` is a single-pass, Standard-14 (Helvetica) line-wrapper and table generator with no TrueType font embedding/subsetting, complex script shaping, BiDi, hyphenation, or PDF/UA structure tagging. `Broadside.Layout` is a full typographic flow engine doing significantly deeper layout and font work.

4. **Remaining Optimization Opportunities**
   - **Pooled glyph buffers in `PdfRedactor`:** Replacing per-glyph `byte[]` slices with `(int Start, int Length)` offsets into the raw token buffer can cut redaction allocations by ~50%.
   - **Fast-path full-rewrite dictionary sorting:** Avoiding transient LINQ/list allocations when sorting dictionary keys during full rewrites will close the small 12% full-rewrite gap with Broadside.

---

## Caveats & Limitations

- **Synthetic vs. real-world PDFs:** Deterministic generated fixtures use clean Standard-14 Type1 fonts, Flate streams, and classic XRef tables. Real-world enterprise PDFs frequently contain subsetted TrueType/CFF/Type0 CJK fonts, large `ToUnicode` CMaps, deep Form XObject trees, PDF 1.5+ compressed `/ObjStm` & `/XRef` streams, JPEG2000/JBIG2 images, and damaged cross-reference tables. Performance ratios can shift substantially on messy corpora.
- **Single-threaded execution:** All measurements run single-threaded on one Windows x64 laptop with Server GC. Concurrent multi-tenant server throughput, GC pause behavior under memory pressure, and WebAssembly (`NetWasm`) AOT performance are not measured here.
- **Prerelease comparison target:** `Broadside 1.1.0-rc.2` is a release candidate and `PdfX 0.8.0-preview.1+` is on `main`; both libraries are actively evolving and future versions should be re-benchmarked using the command at the top of this document.
