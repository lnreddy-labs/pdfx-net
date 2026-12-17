# PdfX.Fuzz

SharpFuzz + in-process mutation fuzzing harness for `PdfX.Core`.

## Targets

- `lexer`: `PdfLexer` token scanning + `DecodeName`, `DecodeLiteralString`, `DecodeHexString`, `ParseInt`, `ParseDouble`.
- `parser`: `PdfParser.ParseAll()`, `PdfDocument.Open()`, page/metadata/font/security inspection, and `ToArray()` round-trip.
- `stream`: `PdfStream.GetDecodedBytes()` across Flate/PNG predictors, ASCIIHex, ASCII85, LZW, RunLength, chained filters, plus embedded streams in full PDFs.
- `redaction`: `PdfRedactor.AuditFakeRedactions()` and `PdfRedactor.Redact()` on full PDFs and raw content streams.

Graceful rejections (`FormatException`, `InvalidDataException`, `NotSupportedException`, and `PdfX.*` exceptions) are accepted; unexpected exceptions (`NullReferenceException`, `IndexOutOfRangeException`, `InvalidCastException`, `ArgumentOutOfRangeException`, etc.) are treated as crashes.

## 1. Populate Seed Corpus

```bash
dotnet run --project tests/PdfX.Fuzz/PdfX.Fuzz.csproj -c Release -- --emit-seeds tests/PdfX.Fuzz/seeds
```

## 2. Run In-Process Mutation Fuzzer (Linux / macOS / Windows)

```bash
# Run all targets for 60 seconds
dotnet run --project tests/PdfX.Fuzz/PdfX.Fuzz.csproj -c Release -- --mutate --target all --duration 60

# Run a single target for 50,000 iterations
dotnet run --project tests/PdfX.Fuzz/PdfX.Fuzz.csproj -c Release -- --mutate --target parser --iterations 50000
```

Unique crash reproducers are written to `tests/PdfX.Fuzz/crashes/` (gitignored). Replay any reproducer with:

```bash
dotnet run --project tests/PdfX.Fuzz/PdfX.Fuzz.csproj -c Release -- --repro parser tests/PdfX.Fuzz/crashes/<file>.bin
```

## 3. Coverage-Guided Fuzzing with SharpFuzz + libFuzzer

### Linux

1. Install the `sharpfuzz` instrumentation CLI and download `libfuzzer-dotnet`:
   ```bash
   dotnet tool install --global SharpFuzz.CommandLine
   # Download libfuzzer-dotnet from https://github.com/Metalnem/libfuzzer-dotnet/releases
   chmod +x ./libfuzzer-dotnet
   ```
2. Publish `PdfX.Fuzz` and instrument `PdfX.Core.dll`:
   ```bash
   dotnet publish tests/PdfX.Fuzz/PdfX.Fuzz.csproj -c Release -o tests/PdfX.Fuzz/bin/fuzz
   sharpfuzz tests/PdfX.Fuzz/bin/fuzz/PdfX.Core.dll
   ```
3. Generate seeds and launch `libfuzzer-dotnet` against a target (`lexer`, `parser`, `stream`, or `redaction`):
   ```bash
   dotnet run --project tests/PdfX.Fuzz/PdfX.Fuzz.csproj -c Release -- --emit-seeds tests/PdfX.Fuzz/seeds
   ./libfuzzer-dotnet --target_path=dotnet --target_arg="tests/PdfX.Fuzz/bin/fuzz/PdfX.Fuzz.dll --sharpfuzz parser" tests/PdfX.Fuzz/seeds
   ```

### Windows

- **Option A (Recommended): WSL2** — Follow the Linux steps above inside WSL2 using the `.NET 10` Linux SDK for best libFuzzer throughput.
- **Option B: Native Windows** — Install `SharpFuzz.CommandLine`, download `libfuzzer-dotnet-windows.exe` from the `Metalnem/libfuzzer-dotnet` releases, publish and instrument `PdfX.Core.dll`, then run:
  ```powershell
  dotnet publish tests/PdfX.Fuzz/PdfX.Fuzz.csproj -c Release -o tests/PdfX.Fuzz/bin/fuzz
  sharpfuzz tests/PdfX.Fuzz/bin/fuzz/PdfX.Core.dll
  .\libfuzzer-dotnet-windows.exe --target_path=dotnet --target_arg="tests/PdfX.Fuzz/bin/fuzz/PdfX.Fuzz.dll --sharpfuzz parser" tests/PdfX.Fuzz/seeds
  ```
