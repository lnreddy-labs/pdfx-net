#!/usr/bin/env bash
set -euo pipefail

echo "==> 1. Running xUnit test suite (.NET 10 — Phases 1 + 2)..."
dotnet test tests/PdfX.Tests/PdfX.Tests.csproj -c Release

echo "==> 2. Packing NuGet packages..."
dotnet pack src/PdfX.Core/PdfX.Core.csproj -c Release -o artifacts/nuget
dotnet pack src/PdfX.Layout/PdfX.Layout.csproj -c Release -o artifacts/nuget

echo "==> 3. Publishing NativeAOT PdfX.Cli (CLI + --compact MCP Server)..."
dotnet publish src/PdfX.Cli/PdfX.Cli.csproj -c Release -o artifacts/cli

echo "==> 4. Compiling NetWasm C# Web Worker (Release)..."
dotnet publish src/PdfX.Wasm/PdfX.Wasm.csproj -c Release -o artifacts/wasm

echo "==> 5. Wiring compiled NetWasm worker into demo/wasm and packages/pdfx-wasm/wasm..."
mkdir -p demo/wasm packages/pdfx-wasm/wasm
cp -r artifacts/wasm/* demo/wasm/
cp -r artifacts/wasm/* packages/pdfx-wasm/wasm/

echo "==> Done! Start static server with: python3 -m http.server 8080 --directory demo"
