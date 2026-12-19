# Security Policy

## Supported Versions

PdfX is currently in pre-release preview. Security fixes are applied to the latest preview line on `main`:

| Version | Supported |
| --- | --- |
| `0.8.x-preview` | Yes |
| `0.7.x-preview` | Best effort (upgrade to `0.8.x-preview`) |

## Reporting a Vulnerability

Please **do not** open a public GitHub issue for suspected security vulnerabilities.

Instead, report vulnerabilities privately through [GitHub Security Advisories](https://github.com/lnreddy-labs/pdfx-net/security/advisories/new) on this repository. Include:

- A description of the vulnerability and its impact (e.g., crash, memory exhaustion, sandbox escape, redaction bypass, signature verification bypass).
- A minimal proof-of-concept PDF, CLI command, or C# snippet reproducing the issue.
- The PdfX version and target runtime (`.NET 10`, `NativeAOT CLI`, or `NetWasm`).

We aim to acknowledge reports within **72 hours** and provide a remediation plan or coordinated disclosure timeline within **14 days**.

---

## Threat Model

PdfX is designed to process untrusted PDFs and to be invoked by automated agents via CLI or MCP. Understanding its security boundaries is essential when deploying it in production.

### 1. Hostile & Malformed PDFs
Untrusted PDFs are a classic attack surface for parsers. Key threats include:
- **Decompression bombs:** Small `FlateDecode` / `LZWDecode` streams expanding to gigabytes of memory.
- **Structural DoS:** Deeply nested arrays/dictionaries causing stack overflows, cyclic `/Pages` trees or indirect object references, and huge xref tables.
- **Malformed offsets & lengths:** Truncated streams, negative lengths, or corrupted `/ByteRange` arrays.

**Mitigations in PdfX:**
- Zero-reflection, `Span<byte>`-based lexer and parser with no dynamic code loading or AcroJS execution.
- Configurable parser resource limits (object count, nesting depth, and decompressed stream size caps) and xref recovery bounds.
- Continuous fuzzing via SharpFuzz against the parser and stream decoders.

**Caller responsibilities:**
- Run untrusted PDF processing with OS memory/CPU limits and timeouts appropriate to your workload.
- Keep PdfX updated to pick up newly discovered parser hardening fixes.

### 2. Redaction Boundaries
`PdfRedactor.Redact` parses page content streams (with `ToUnicode`/CID decoding and CTM tracking), excises matching text runs, and optionally scrubs `/Info` and XMP metadata.

**Important limitations:**
- **Rasterized/scanned text** embedded inside images (e.g., JPEG/PNG scans) is **not** OCR'd or redacted.
- **Incremental saves preserve previous revisions:** Always write redacted documents as a full rewrite (the default for `pdf_redact`) rather than an incremental update, otherwise prior bytes remain in the file.
- Always run `pdf_audit_redactions` and independently inspect annotations, attachments, and form fields for sensitive data before releasing a redacted document.

### 3. CLI & MCP Server Sandboxing (`--root`)
`PdfX.Cli` enforces filesystem isolation through `SandboxPathGuard`:
- Every input and output path resolved by CLI commands, `--script` batch files, and `--mcp` tool calls is canonicalized via `Path.GetFullPath` and verified to reside strictly inside `--root`.
- Path traversal (`..`), rooted paths outside `--root`, and cross-drive escapes throw `UnauthorizedAccessException`.
- Output files are written atomically via a temporary file in the target directory and moved into place.

**Deployment recommendations:**
- **Always pass an explicit `--root <dir>`** when running `pdfx --mcp` (if omitted, `--root` defaults to the current working directory).
- Do not place symlinks inside `--root` that point outside the intended sandbox directory; run the MCP process under a least-privilege OS account.
- **Never pass certificate passwords as CLI arguments** (which can leak via process lists or shell history). Use `--password-env <VAR>` to supply PFX passwords via environment variables.

### 4. Digital Signatures & Encryption
- Signature verification validates the cryptographic integrity of the signed `/ByteRange` and CMS/PKCS#7 structure. Certificate chain trust and revocation (OCSP/CRL) decisions depend on the host trust store and application policy.
- Legacy RC4-40/128 encryption is supported for interoperability with existing documents only; prefer AES-128 (or stronger) for new encrypted documents and do not rely on PDF permissions flags (`/P`) as a cryptographic access control.
