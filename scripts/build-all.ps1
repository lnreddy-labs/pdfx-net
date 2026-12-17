$ErrorActionPreference = "Stop"
Write-Host "==> 1. Running xUnit test suite (.NET 10 — Phases 1 + 2)..." -ForegroundColor Cyan
dotnet test tests/PdfX.Tests/PdfX.Tests.csproj -c Release

Write-Host "==> 2. Packing NuGet packages (PdfX.Core + PdfX.Layout)..." -ForegroundColor Cyan
dotnet pack src/PdfX.Core/PdfX.Core.csproj -c Release -o artifacts/nuget
dotnet pack src/PdfX.Layout/PdfX.Layout.csproj -c Release -o artifacts/nuget

Write-Host "==> 3. Publishing NativeAOT PdfX.Cli (CLI + --compact MCP Server)..." -ForegroundColor Cyan
dotnet publish src/PdfX.Cli/PdfX.Cli.csproj -c Release -o artifacts/cli

Write-Host "==> 4. Compiling NetWasm C# Web Worker (Release)..." -ForegroundColor Cyan
dotnet publish src/PdfX.Wasm/PdfX.Wasm.csproj -c Release -o artifacts/wasm

Write-Host "==> 5. Wiring compiled NetWasm worker into demo/wasm and packages/pdfx-wasm/wasm..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path "demo/wasm", "packages/pdfx-wasm/wasm" | Out-Null
Copy-Item -Recurse -Force "artifacts/wasm/*" "demo/wasm/"
Copy-Item -Recurse -Force "artifacts/wasm/*" "packages/pdfx-wasm/wasm/"

Write-Host "==> Done! Serve ./demo over localhost to run PdfX Studio v0.7 on the real NetWasm worker." -ForegroundColor Green
