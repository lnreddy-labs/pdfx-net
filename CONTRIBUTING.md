# Contributing to PdfX

Thank you for your interest in contributing to PdfX! This guide covers local setup, testing, and coding standards.

## Prerequisites

- **.NET 10 SDK** (`10.0.303` or newer — pinned in [`global.json`](global.json)).
- **NetWasm SDK** (`NetWasm.Sdk 0.16.1` — resolved automatically from NuGet via [`global.json`](global.json) when building `PdfX.Core`, `PdfX.Layout`, and `PdfX.Wasm`).
- **Node.js 22+** (for building the TypeScript wrapper in `packages/pdfx-wasm`).
- **qpdf** (recommended for independent structural verification of generated PDFs):
  - Ubuntu/Debian: `sudo apt-get install -y qpdf`
  - macOS: `brew install qpdf`
  - Windows: `winget install qpdf.qpdf` or `choco install qpdf`
- **NativeAOT prerequisites** (only needed if publishing `PdfX.Cli` with `-p:PublishAot=true`):
  - Windows: Visual Studio C++ Build Tools
  - Linux: `clang` and `zlib1g-dev`
  - macOS: Xcode Command Line Tools

## Repository Layout

| Path | Description |
| --- | --- |
| `src/PdfX.Core` | Core PDF parser, writer, redactor, AcroForms, security, signing, PDF/A-2b (`net10.0;net10.0-netwasm`) |
| `src/PdfX.Layout` | Declarative fluent C# and JSON `DocumentSpec` layout-to-PDF compiler (`net10.0;net10.0-netwasm`) |
| `src/PdfX.Cli` | NativeAOT CLI and sandboxed `--mcp` stdio server (`net10.0`) |
| `src/PdfX.Wasm` | NetWasm JavaScript Web Worker entrypoint (`net10.0-netwasm`) |
| `packages/pdfx-wasm` | `@pdfx/wasm` npm TypeScript wrapper |
| `tests/PdfX.Tests` | xUnit test suite |
| `demo/` | PdfX Studio static web app (GitHub Pages) |
| `scripts/` | Cross-platform build/pack scripts (`build-all.ps1`, `build-all.sh`) |

## Building & Testing

### Run the xUnit Test Suite
```bash
dotnet test tests/PdfX.Tests/PdfX.Tests.csproj -c Release
```

### Full Local Build (Tests + NuGet Pack + NativeAOT CLI + NetWasm Worker)
```powershell
# Windows
./scripts/build-all.ps1
```
```bash
# macOS / Linux
./scripts/build-all.sh
```

### Structural Verification with `qpdf`
After generating, stamping, or redacting a PDF with the CLI, verify its cross-reference table and object structure with `qpdf`:
```bash
dotnet run --project src/PdfX.Cli/PdfX.Cli.csproj -c Release -- compose spec.json out.pdf --root ./tmp
qpdf --check ./tmp/out.pdf
```

### Build the `@pdfx/wasm` npm Package
```bash
dotnet publish src/PdfX.Wasm/PdfX.Wasm.csproj -c Release -o artifacts/wasm
mkdir -p packages/pdfx-wasm/wasm
cp -r artifacts/wasm/* packages/pdfx-wasm/wasm/
cd packages/pdfx-wasm
npm install
npm run build
```

## Coding Standards

- **Zero-Reflection & AOT/Trim Safe:** All projects enable `IsAotCompatible`, `IsTrimmable`, `EnableTrimAnalyzer`, and `EnableAotAnalyzer`. Use `System.Text.Json` source generators (`[JsonSerializable]`) rather than reflection-based serialization.
- **Dual-Target Compatibility:** Code in `PdfX.Core` and `PdfX.Layout` must compile and run cleanly on both `net10.0` and `net10.0-netwasm`. Avoid platform-specific P/Invokes or unsupported APIs in shared libraries.
- **Span-First I/O:** Prefer `ReadOnlySpan<byte>` / `Span<byte>` in lexing, parsing, and stream decoding hot paths to minimize allocations.
- **Nullable Reference Types:** Keep `<Nullable>enable</Nullable>` clean without introducing avoidable null-forgiving operators (`!`).
- **Keep Dependencies Minimal:** Avoid adding third-party runtime dependencies to `PdfX.Core` without prior discussion.

## Pull Request Checklist

1. Run `dotnet test tests/PdfX.Tests/PdfX.Tests.csproj -c Release` and confirm all tests pass with no new AOT/trim warnings.
2. Verify any new PDF output format changes with `qpdf --check` (and `veraPDF` for PDF/A-2b changes).
3. Add or update unit tests covering new behavior and edge cases.
4. Update `CHANGELOG.md` (under `[Unreleased]`) and relevant docs for user-facing changes.
5. Keep commits focused and scoped to a single concern.
