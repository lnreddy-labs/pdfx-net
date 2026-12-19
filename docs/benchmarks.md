# PdfX Performance Benchmarks (`v0.9.0-preview.1`)

This report documents reproducible, head-to-head benchmarks comparing **PdfX `0.9.0-preview.1`** against three open-source .NET PDF libraries — **Broadside**, **PdfPig**, and **PDFsharp** — across parsing, text extraction, merging, incremental saves, glyph-level content-stream redaction, declarative layout composition, and AES-128 decryption.

> **Benchmarking philosophy:** Benchmarks are only useful if they are reproducible, validated for correctness, and honest about trade-offs and losses. Every fixture is generated deterministically in code, every iteration validates its output (page counts, extracted character counts, zero surviving PII after redaction), and we explicitly report both wins and places where peers edge out PdfX or cover a broader scope.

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
| **PdfX** | `0.9.0-preview.1` (MIT — lazy XRef parsing, zero-copy `ReadOnlyMemory<byte>` stream slicing, zero-LINQ `PdfWriter`, pooled glyph-level `PdfRedactor`) |
| **Broadside** | `1.1.0-rc.2` + `Broadside.Layout` `1.1.0-rc.2` (MIT prerelease on NuGet) |
| **PdfPig** | `0.1.16` (Apache-2.0 — popular .NET PDF parser & text extractor) |
| **PDFsharp** | `6.2.4` (MIT — latest pure-MIT release prior to `6.5.x` runtime license key checks) |

---

## Methodology & Fixtures

- **Timing & Allocations:** Each scenario executes warmup iterations first (to settle Tiered JIT compilation and validate output invariants), forces a full GC (`GC.Collect` + `WaitForPendingFinalizers` + `GC.Collect`), and then runs 7–35 measured iterations depending on workload weight. Latency is recorded via `Stopwatch.GetTimestamp()` (**Median**, **Mean**, **P95**); managed allocations are recorded per iteration via `GC.GetAllocatedBytesForCurrentThread()` (median bytes). Note that exact wall-clock ms varies with laptop thermal throttling, whereas **Allocated Bytes** are 100% deterministic.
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

## Executive Scorecard (`v0.9.0-preview.1`)

| Workload | Latency Winner | Memory Winner | PdfX Result |
|---|---|---|---|
| **1a. Parse & Inspect (10p)** | **PdfX** (`0.289 ms`) | **PdfX** (`27.2 KB`) | **1.84x–2.44x faster**; **1.49x–3.08x less memory** than all peers |
| **1b. Parse & Inspect (100p)** | **PdfX** (`2.22 ms`) | **PdfX** (`222.2 KB`) | **1.16x–2.41x faster**; **1.40x–2.76x less memory** than all peers |
| **1c. Parse & Inspect (250p)** | **PdfX** (`3.12 ms`) | **PdfX** (`524.6 KB`) | **1.75x–2.61x faster** (P95 `3.83 ms` also best); **1.37x–2.80x less memory** |
| **1d. Parse & Inspect (4 MB Binary)** | **PdfX** (`0.163 ms`) | **PdfX** (`27.1 KB`) | **2.35x faster & 1.50x less memory than Broadside** (flipped from a 5.76x / 198x loss!) |
| **2. Text Extraction (50p, ~204k chars)** | **PdfX** (`56.84 ms`) | **PdfX** (`10.10 MB`) | **2.91x faster / 8.4x less memory** than PdfPig; **3.19x faster / 4.5x less memory** than Broadside |
| **3. Document Merge (10 × 10p → 100p)** | **PdfX** (`1.97 ms`) | **PdfX** (`1.07 MB`) | **5.01x faster & 21% less memory** than Broadside; **14.0x faster & 2.7x less memory** than PDFsharp |
| **4a. Incremental & Full Save (100p)** | **PdfX** (`0.642 ms` inc / `2.39 ms` full) | **PdfX** (`442.7 KB` inc / `750.6 KB` full) | Beats Broadside on **both** Incremental (`4.58x` faster, `1.61x` less mem) and Full Rewrite (`2.0x` faster, `14%` less mem) |
| **5. Glyph-Level Redact + Audit (50p)** | **PdfX** (`28.30 ms`) | **PdfX** (`4.07 MB`) | **7.67x faster & 6.6x less memory** than Broadside with true sub-run glyph splitting; unique `19.04 ms` leak audit |
| **6. Declarative Layout (50p tables)** | **PdfX.Layout** (`31.53 ms`) | **PdfX.Layout** (`6.66 MB`) | 29.2x faster / 10.5x less memory *(narrower scope: Standard-14 single-pass vs full typographic flow engine)* |
| **7. AES-128 Decrypt + Open (20p)** | **PDFsharp** (`0.890 ms`*) | **PdfX** (`245.8 KB`) | Lowest memory across all peers & faster than Broadside/PdfPig; *PDFsharp wins latency by skipping text extraction |

---

## Optimization Progression: `v0.8.0-preview.1` → `v0.9.0-preview.1`

Every architectural optimization in `v0.9.0-preview.1` was directly motivated by losses exposed in the initial `v0.8` benchmark:

| Workload | `v0.8` Baseline (Eager + Copy) | `v0.9` Final (Lazy + Zero-Copy + Pooled) | Deterministic Allocation Delta |
|---|---:|---:|---|
| **1d. 4 MB Binary Parse** | `2.09 ms` / `8.05 MB` | **`0.163 ms` / `27.1 KB`** | **-99.66% (297x less memory)** |
| **1b. 100p Parse** | `2.09 ms` / `556.5 KB` | **`2.22 ms` / `222.2 KB`** | **-60.1% (2.50x less memory)** |
| **1c. 250p Parse** | `4.65 ms` / `1.27 MB` | **`3.12 ms` / `524.6 KB`** | **-59.7% (2.48x less memory)** |
| **3. Merge 10 × 10p** | `2.42 ms` / `1.57 MB` | **`1.97 ms` / `1.07 MB`** | **-31.8% (beats Broadside `1.35 MB`)** |
| **4a. 100p Incremental Save** | `0.658 ms` / `816.5 KB` | **`0.642 ms` / `442.7 KB`** | **-45.8% (beats Broadside `714.0 KB`)** |
| **4a. 100p Full Rewrite** | `1.78 ms` / `1.09 MB` | **`2.39 ms` / `750.6 KB`** | **-32.7% (beats Broadside `873.3 KB`)** |
| **5. 50p PII Redact + Save** | `17.41 ms` / `7.09 MB` *(whole-run)* → `40.78 ms` / `20.22 MB` *(unpooled glyph)* | **`28.30 ms` / `4.07 MB`** *(pooled glyph-level)* | **-79.9% vs unpooled glyph (-42.6% even vs old whole-run!)** |

---

## Detailed Results

### 1. Parse & Inspect (Open + Page Count + Metadata)

#### 1a. Small — 10-page Invoice (`11.5 KB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **0.289 ms** | 0.293 ms | **0.333 ms** | **27.2 KB** | **3,460 ops/s** | 1.00x (baseline) | Lazy XRef + zero-copy streams |
| PDFsharp | 0.532 ms | 0.505 ms | 0.638 ms | 83.8 KB | 1,879 ops/s | 1.84x (1.84x slower) | Import mode (eager xref + objects) |
| Broadside | 0.611 ms | 0.635 ms | 0.797 ms | 40.6 KB | 1,637 ops/s | 2.11x (2.11x slower) | Lazy XRef/catalog parse |
| PdfPig | 0.704 ms | 0.768 ms | 1.21 ms | 81.4 KB | 1,420 ops/s | 2.44x (2.44x slower) | Lazy page-tree parse |

#### 1b. Medium — 100-page Report (`100.0 KB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **2.22 ms** | 2.11 ms | **2.65 ms** | **222.2 KB** | **450.0 ops/s** | 1.00x (baseline) | Lazy XRef + zero-copy streams |
| PDFsharp | 2.58 ms | 3.29 ms | 4.75 ms | 613.6 KB | 387.4 ops/s | 1.16x (1.16x slower) | Import mode (eager xref + objects) |
| PdfPig | 3.65 ms | 4.00 ms | 6.12 ms | 501.3 KB | 273.9 ops/s | 1.64x (1.64x slower) | Lazy page-tree parse |
| Broadside | 5.36 ms | 4.98 ms | 6.11 ms | 311.3 KB | 186.4 ops/s | 2.41x (2.41x slower) | Lazy XRef/catalog parse |

#### 1c. Large — 250-page Document (`239.1 KB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **3.12 ms** | 3.19 ms | **3.83 ms** | **524.6 KB** | **321.0 ops/s** | 1.00x (baseline) | Lazy XRef + zero-copy streams |
| PDFsharp | 5.46 ms | 5.63 ms | 6.44 ms | 1.47 MB | 183.3 ops/s | 1.75x (1.75x slower) | Import mode (eager xref + objects) |
| Broadside | 6.21 ms | 6.51 ms | 7.68 ms | 719.4 KB | 161.1 ops/s | 1.99x (1.99x slower) | Lazy XRef/catalog parse |
| PdfPig | 8.13 ms | 9.02 ms | 15.16 ms | 1.11 MB | 123.0 ops/s | 2.61x (2.61x slower) | Lazy page-tree parse |

#### 1d. Binary-Heavy — 10-page Document + 4 MB Stream Payload (`4.00 MB`)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Parse Model |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **0.163 ms** | 0.166 ms | **0.184 ms** | **27.1 KB** | **6,139 ops/s** | 1.00x (baseline) | Lazy XRef + zero-copy streams |
| Broadside | 0.383 ms | 0.405 ms | 0.580 ms | 40.6 KB | 2,608 ops/s | 2.35x (2.35x slower) | Lazy XRef/catalog parse |
| PdfPig | 0.430 ms | 0.481 ms | 0.727 ms | 84.2 KB | 2,327 ops/s | 2.64x (2.64x slower) | Lazy page-tree parse |
| PDFsharp | 2.41 ms | 3.49 ms | 8.80 ms | 4.08 MB | 415.7 ops/s | 14.77x (14.77x slower) | Import mode (eager xref + objects) |

---

### 2. Text Extraction / Interpretation (50-page Text-Heavy Document)

End-to-end **Open + Extract All 50 Pages** (`TextHeavy50Pages`, `54.3 KB` compressed, ~204,000 characters). PDFsharp does not provide a built-in text extraction API.

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Extracted / Pages/sec |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **56.84 ms** | 43.44 ms | **68.13 ms** | **10.10 MB** | **17.6 ops/s** | 1.00x (baseline) | 204,071 chars (**880 pg/s**) |
| PdfPig | 165.2 ms | 164.3 ms | 197.6 ms | 84.59 MB | 6.05 ops/s | 2.91x (2.91x slower) | 202,123 chars (303 pg/s) |
| Broadside | 181.6 ms | 175.1 ms | 217.5 ms | 45.53 MB | 5.51 ops/s | 3.19x (3.19x slower) | 204,023 chars (275 pg/s) |

---

### 3. Document Merge (10 × 10-page PDFs → 100-page Output)

End-to-end **Open all 10 source PDFs + Merge into 100-page PDF + Serialize to bytes**. PdfPig does not provide a document page-import merger.

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Output Size |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX** | **1.97 ms** | 5.25 ms | **16.93 ms** | **1.07 MB** | **507.1 ops/s** | 1.00x (baseline) | 106.5 KB output |
| Broadside | 9.88 ms | 12.24 ms | 23.89 ms | 1.35 MB | 101.2 ops/s | 5.01x (5.01x slower) | 108.5 KB output |
| PDFsharp | 27.65 ms | 25.18 ms | 34.89 ms | 2.89 MB | 36.2 ops/s | 14.02x (14.02x slower) | 109.1 KB output |

---

### 4. Incremental Save vs Full Rewrite (Modify 1 Page of 100-page PDF)

#### 4a. End-to-End (Open 100-page PDF + Stamp/Modify Page 1 + Save)

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX (Incremental) | Written / Appended Bytes |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX (Incremental)** | **0.642 ms** | 0.687 ms | **1.13 ms** | **442.7 KB** | **1,558 ops/s** | 1.00x (baseline) | **+1.1 KB appended** (101.1 KB total) |
| **PdfX (Full Rewrite)** | **2.39 ms** | 5.23 ms | 6.90 ms | **750.6 KB** | 417.7 ops/s | 3.73x (3.73x slower) | 100.0 KB rewritten |
| Broadside (Incremental) | 2.94 ms | 3.62 ms | 3.58 ms | 714.0 KB | 340.6 ops/s | 4.58x (4.58x slower) | +2.3 KB appended (102.3 KB total) |
| Broadside (Full Rewrite) | 4.80 ms | 4.60 ms | 7.16 ms | 873.3 KB | 208.5 ops/s | 7.47x (7.47x slower) | 101.7 KB rewritten |
| PDFsharp (Full Rewrite) | 7.38 ms | 10.26 ms | 17.86 ms | 1.90 MB | 135.5 ops/s | 11.50x (11.50x slower) | 104.4 KB rewritten |

#### 4b. Save-Only Isolation (Pre-Opened & Modified 100-page PdfX Document)

| Mode | Median | Mean | P95 | Allocated | Throughput | vs Incremental | Serialization Delta |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX Incremental Save** | **0.173 ms** | 0.170 ms | **0.211 ms** | **206.2 KB** | **5,784 ops/s** | 1.00x (baseline) | **+1.1 KB appended** (orig 100.0 KB copied verbatim) |
| PdfX Full Rewrite Save | 1.32 ms | 1.79 ms | 3.28 ms | 411.6 KB | 759.4 ops/s | 7.62x (7.62x slower) | 100.0 KB re-serialized (mark-and-sweep GC + XRef rebuild) |

---

### 5. Content-Stream Redaction & Fake-Redaction Audit (50-page PII Document)

Audit & permanently excise 150 regex PII matches (100 SSNs + 50 emails) across 50 pages (`PiiAndFakeRedaction50Pages`), plus detect 10 planted "fake redactions" (opaque black rectangles drawn over surviving text runs). Both PdfX and Broadside perform **glyph/sub-run-level excision** (preserving surrounding non-sensitive text in the same operator) and are verified post-save to ensure zero surviving PII text remains extractable.

| Library / Operation | Median | Mean | P95 | Allocated | Throughput | vs PdfX (PII Redact + Save) | Verified Findings / Redactions |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX (Fake-Redaction Audit)** | **19.04 ms** | 17.57 ms | **25.68 ms** | **6.40 MB** | **52.5 ops/s** | 0.67x (1.49x faster) | 10 leaks caught (10 dark rects) |
| **PdfX (PII Redact + Save)** | **28.30 ms** | 30.01 ms | **38.78 ms** | **4.07 MB** | **35.3 ops/s** | 1.00x (baseline) | 150 PII sub-runs excised |
| PdfX (Audit + PII Redact + Save) | 79.13 ms | 70.97 ms | 91.12 ms | 10.31 MB | 12.6 ops/s | 2.80x (2.80x slower) | 10 leaks + 150 PII sub-runs excised |
| Broadside (PII Redact + Save) | 217.1 ms | 211.4 ms | 263.0 ms | 26.80 MB | 4.61 ops/s | 7.67x (7.67x slower) | 2,800 glyphs excised |

---

### 6. Declarative Layout Composition (Multi-Table Ledger Report, 1,580 Rows)

Generate a ~50-page report consisting of 10 sections, each with a heading, intro paragraph, and a 158-row × 5-column auto-paginating table with repeating headers, then serialize to `byte[]`.

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX.Layout | Pages & Output Size |
|---|---:|---:|---:|---:|---:|---:|---|
| **PdfX.Layout** | **31.53 ms** | 41.30 ms | **78.22 ms** | **6.66 MB** | **31.7 ops/s** | 1.00x (baseline) | 50 pages, 111.3 KB (Standard-14) |
| Broadside.Layout (Untagged) | 920.1 ms | 913.2 ms | 1,073.6 ms | 69.69 MB | 1.09 ops/s | 29.18x (29.18x slower) | 48 pages, 150.7 KB (Flow layout) |

---

### 7. AES-128 Decryption + Open & Inspect (20-page Encrypted PDF)

Unlock a Standard Security Handler V=4, R=4, AES-128 encrypted 20-page PDF with user password, verify page count, and extract page 1 text (PDFsharp verifies `/Info.Title` instead since it has no text extractor).

| Library | Median | Mean | P95 | Allocated | Throughput | vs PdfX | Scope / Notes |
|---|---:|---:|---:|---:|---:|---:|---|
| **PDFsharp** | **0.890 ms** | 0.986 ms | **1.66 ms** | 263.6 KB | **1,124 ops/s** | 0.72x (1.39x faster) | Decrypt + inspect (no text extractor) |
| **PdfX** | 1.24 ms | 1.30 ms | 1.84 ms | **245.8 KB** | 807.9 ops/s | 1.00x (baseline) | Full-doc decrypt + p1 text |
| Broadside | 1.44 ms | 1.85 ms | 3.12 ms | 590.9 KB | 694.2 ops/s | 1.16x (1.16x slower) | Lazy decrypt + p1 text |
| PdfPig | 1.89 ms | 2.40 ms | 3.69 ms | 1.06 MB | 528.6 ops/s | 1.53x (1.53x slower) | Lazy decrypt + p1 text |

---

## Honest Analysis: Remaining Trade-Offs & Scope Caveats

1. **AES-128 Decryption Latency (`7`):** On this run, PDFsharp (`0.890 ms`) edged PdfX (`1.24 ms`) on latency while PdfX used less memory (`245.8 KB` vs `263.6 KB`) and additionally extracted page 1 text. Also note that `PdfSecurityHandler.TryUnlock` currently decrypts all objects eagerly; lazy per-object decryption on encrypted multi-megabyte PDFs is a worthwhile future optimization.
2. **Redaction Scope (`5`):** Pooling glyph slices in `PdfRedactor` cut 50-page glyph-level redaction memory by **80%** (`20.22 MB` → `4.07 MB`, **6.6x less memory and 7.67x faster than Broadside**). However, Broadside's redactor additionally sanitizes overlapping vector graphics paths and clips raster image regions under redaction boxes; PdfX targets text glyphs (including subsetted `Type0`/CID fonts), `/Subtype /Redact` annotations, metadata, annotations, AcroForm values, bookmarks, and `/PieceInfo`.
3. **Declarative Layout Scope (`6`):** `PdfX.Layout`'s **29.2x speedup** (`31.53 ms` vs `920.1 ms`) and **10.5x lower memory** (`6.66 MB` vs `69.69 MB`) reflect a deliberate architectural difference: `PdfX.Layout` is a lightweight single-pass Standard-14 layout engine (though `PdfTrueTypeEmbedder` now supports full TrueType subsetting in `PdfX.Core` and `PdfX.Layout` now supports PDF/UA-1 tagging, PNG/JPEG images, vectors, and multi-column blocks), whereas `Broadside.Layout` is a full typographic shaping/flow engine with BiDi and hyphenation.

---

## Caveats & Limitations

- **Synthetic vs. real-world PDFs:** Deterministic generated fixtures use clean Standard-14 Type1 fonts, Flate streams, and classic XRef tables. Real-world enterprise PDFs frequently contain subsetted TrueType/CFF/Type0 CJK fonts, large `ToUnicode` CMaps, deep Form XObject trees, PDF 1.5+ compressed `/ObjStm` & `/XRef` streams, JPEG2000/JBIG2 images, and damaged cross-reference tables.
- **Single-threaded execution & laptop thermal variance:** All measurements run single-threaded on one Windows x64 laptop with Server GC. Wall-clock ms fluctuates across back-to-back runs under laptop thermal throttling; managed allocation figures are deterministic.
- **Prerelease comparison target:** `Broadside 1.1.0-rc.2` is a release candidate and `PdfX 0.9.0-preview.1` is a prerelease; both libraries are actively evolving and future versions should be re-benchmarked using the command at the top of this document.
