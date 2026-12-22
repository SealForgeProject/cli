# SealForge CLI

.NET 10 client and command-line tool for signing one artifact through a self-hosted SealForge server. It signs `.exe`, `.dll`, `.msi`, and `.nupkg` inputs, waits for the selected job, downloads the signed output, verifies `outputSha256`, and atomically replaces the original file only after verification.

The repository contains two deliverables built from the same project/commit and version:

- `SealForge.Cli` NuGet Tool package (`PackAsTool`, command `sealforge`). The package carries `SealForge.Client.dll` inside the tool payload; no separate `SealForge.Client` package is published or required.
- Standalone self-contained Windows x64 single-file EXE (`sealforge.exe`), requiring no .NET installation on the target Windows machine.

Both use the same entry point, version output, configuration rules, commands, and exit codes.

## Repository layout

- `src/SealForge.Client` — class library (`IsPackable=false`):
  permission listing, HTTP contract, multipart submission, polling, retries, cancellation cleanup, streamed download, and SHA-256 verification. It has no console, profile, environment, or MSBuild coupling.
- `src/SealForge.Cli` — CLI executable: argument parsing, environment/profile source selection, credential access, temporary file management, atomic replacement, console output, and exit codes.
- `tests/SealForge.Client.Tests` — fake HTTP, controlled time, stream, multipart, retry, timeout/cancel, and integrity tests.
- `tests/SealForge.Cli.Tests` — CLI/config/configure/sign/file-safety, controlled-time, and MSBuild sample integration tests.
- `samples/msbuild`, `samples/jenkins`, `samples/windows` — consumer integration examples.
- `scripts/build-release.ps1` — reproducible pack + publish script taking the version once.

## Build and test

Requires .NET SDK 10.0.301 (see `global.json`).

```powershell
dotnet build SealForge.sln -c Release
dotnet test tests/SealForge.Client.Tests/SealForge.Client.Tests.csproj -c Release
dotnet test tests/SealForge.Cli.Tests/SealForge.Cli.Tests.csproj -c Release
```

Produce both distributions with the same version and source:

```powershell
pwsh ./scripts/build-release.ps1 -Version 0.1.0
```

Equivalent commands:

```powershell
$project = 'src/SealForge.Cli/SealForge.Cli.csproj'
$version = '0.1.0'
dotnet pack $project -c Release -p:Version=$version -o artifacts/tool
if ($LASTEXITCODE -ne 0) { throw 'Tool paketi üretilemedi.' }
dotnet publish $project -c Release -r win-x64 --self-contained true -p:Version=$version -p:PackAsTool=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded -o artifacts/win-x64
if ($LASTEXITCODE -ne 0) { throw 'Windows EXE üretilemedi.' }
```

Expected outputs:

- `artifacts/tool/SealForge.Cli.0.1.0.nupkg` — installable locally or from a local/trusted feed; payload contains `tools/net10.0/any/SealForge.Client.dll`.
- `artifacts/win-x64/sealforge.exe` — self-contained single-file Windows x64 executable.

`SealForge.Client` has `IsPackable=false`; do not publish a separate Client package.

## Commands

```text
sealforge configure
sealforge sign "MyApp.exe" --in-place
sealforge sign "MySetup.msi" --in-place --timeout 00:15:00 --correlation-id build-42
sealforge sign "Package.nupkg" --in-place
sealforge sign "Package.nupkg" --in-place --inner-extensions .dll,.exe
sealforge sign "Package.nupkg" --in-place --inner-entry "lib/net10.0/A.dll" --inner-entry "tools/B.exe"
sealforge --help
sealforge --version
```

### `sign`

- `--in-place` is mandatory. If it is missing, the file is not sent and a usage error is returned.
- `--timeout` is positive and defaults to `00:15:00`. The single budget starts before permission listing and covers upload, polling, download, and local verification/replace.
- `--correlation-id` is optional, at most 255 characters.
- The input path must exist, be readable, be a non-empty file, and have a supported extension (`.exe`, `.dll`, `.msi`, `.nupkg`, case-insensitive).
- Local validation failures happen before any HTTP request. The original file is preserved on every failure.
- Exit code `0` is returned only after the verified output atomically replaces the input.

NUPKG inner signing selection:

- No selector: package-only signing; neither inner field is sent.
- `--inner-extensions`: comma-separated `.exe`/`.dll` values; normalized, deduplicated, and sent as separate `innerExtensions` fields.
- `--inner-entry`: repeatable exact ZIP paths; case is preserved, sent as separate `innerEntries` fields in input order. Paths must be relative, at most 512 characters, use `/`, and must not be absolute, contain backslashes, empty segments, `.` or `..`, control characters, glob characters, colons, or duplicates.
- Extension and entry selectors cannot be combined, and neither is valid for non-`.nupkg` inputs.
- Up to 256 exact entries are accepted locally and sent to the server; 257 or more is rejected locally. The default server threshold is 64 and the technical ceiling is 256; values 65–256 are left to the server permission/approval policy. If an older server rejects 65 entries, its `NUPKG_INNER_LIMIT_EXCEEDED` error is shown. The client never splits the package, truncates selection, retries with package-only signing, or inspects ZIP limits locally.
- Extension mode preserves matched already-signed files and exact mode rejects already-signed entries on the server; these decisions are not duplicated in the CLI.

### Exit codes

| Code | Meaning |
|---:|---|
| 0 | Success; verified output installed |
| 2 | Usage or configuration error |
| 3 | Authentication or permission error (401/403, missing/unavailable assignment) |
| 4 | API/transport error, malformed response, or ambiguous submission |
| 5 | Job failed, rejected, cancelled, or expired |
| 6 | Integrity or local file error (digest, incomplete download, source change, lock/replace failure) |
| 7 | Total timeout |
| 130 | User cancellation (Ctrl+C) |

Failures write one concise summary line to stderr. Raw response bodies, response headers, API keys, and full idempotency keys are never printed.

## Configuration

Sources are checked in a fixed order. There is no mode switch, CI auto-detection, or fallback between sources.

### 1. Environment variables (headless/non-Windows)

Only these three names are checked for presence:

| Variable | Content |
|---|---|
| `SEALFORGE_URL` | HTTPS server root, e.g. `https://sealforge.example.com` (the client appends `/api/v1` once) |
| `SEALFORGE_ASSIGNMENT_ID` | Non-zero UUID of the assigned signing permission |
| `SEALFORGE_API_KEY_FILE` | Path to a readable file containing only the Bearer API key |

If any of the three names is defined—even with an empty value—the environment source is selected and the profile is never read. All three must be valid together. Errors name the problematic setting without printing its value or the key. The key file's single trailing line ending (CRLF, LF, or CR) is removed; empty, whitespace-only, invalid, or multi-line keys are rejected.

### 2. Windows user profile (`sealforge configure`)

Used only when none of the three environment names is defined and the host is Windows with secure credential storage available.

`sealforge configure`:

1. Prompts for an HTTPS server root.
2. Prompts for the API key without echoing it.
3. Lists the API key's available signing permissions with name and certificate label/thumbprint.
4. Requires an explicit selection; it never auto-selects or uses a default.
5. Verifies permissions first, then stores:
   - `%LOCALAPPDATA%\SealForge\config.json` — server URL and `assignmentId` only.
   - Windows Credential Manager — the API key, bound to the current Windows user and the verified normalized server address.

An empty permission list, invalid API key, invalid input, or cancelled prompt leaves existing working settings unchanged. Credential Manager failures never fall back to a plaintext profile. Changing the server address uses the new server's credential target; the old server's key is never sent to the new address.

On non-Windows hosts, profile/credential storage is unavailable; use the three environment variables. `configure` fails without writing plaintext credentials.

Signing never switches sources on error: a network error, 401/403, missing permission, or any other failure does not retry with the other source.

### Security behavior

- TLS certificate validation remains enabled; automatic HTTP redirects are disabled on credential-bearing requests.
- The API key is never accepted as a CLI argument, MSBuild property, project file value, tool manifest value, log line, or error body output.
- Requests use only URLs built from the validated server root; server-supplied file names are never used as target paths.
- The API key is sent as `Authorization: Bearer` only to `/api/v1` endpoints of the selected server.

## Signing protocol and compatibility

All endpoints are under `/api/v1`. A sign flow requests only:

- `GET /api/v1/signing-permissions` (checks the selected assignment is present; learns retry support)
- `POST /api/v1/jobs` (multipart: one `artifact` file part, one canonical `assignmentId`, optional `clientCorrelationId`, optional inner selection fields; never `artifactType`)
- `GET /api/v1/jobs/{jobId}` (live status; requires the same `jobId` in every response)
- `GET /api/v1/jobs/{jobId}/download` (HTTP 200, `application/octet-stream`, complete binary body)
- `POST /api/v1/jobs/{jobId}/cancel` only for timeout/user cancellation of an active known job, at most once with a short separate cleanup timeout

No `/health` pre-check is made. Permissions, status, and download access are left to the server scopes (`submit`, `status`, `download`).

### Rate limits and retries

- HTTP 429 plus `Retry-After` and `API_RATE_LIMITED` are honored. A valid `Retry-After` larger than the bounded backoff range is waited in full; invalid/missing values use bounded increasing delays (initial 2 seconds, up to 10 seconds). If the wait cannot fit in the remaining total budget, the command fails with timeout behavior.
- HTTP 401 and 403 stop immediately and are never treated as 429, even if a body contains a rate-limit code.
- Safe GET requests retry limited transient transport errors and 502/503/504 (three total attempts including the first).
- Status polling is serial and ramps from 2 seconds toward 10 seconds.
- 400/404/413/415/507 and other definite API errors are displayed safely and are not retried with changed content, permission, or target.

### Safe submission retries and `outputSha256`

Two server capabilities are detected independently:

1. **Idempotent submission** — advertised only by the expected `GET /api/v1/signing-permissions` response header `SealForge-Job-Idempotency: v1`. Missing, conflicting, or invalid headers mean no support. When supported, each logical submission generates a new UUID and sends `Idempotency-Key: "<uuid>"` with quotes; retries reuse the same key, multipart fields, accepted file name, and exact source bytes, reopening a fresh stream and building a new HTTP message each attempt. An ambiguous submission is retried only with that support. Responses handled:
   - `201 Created`: first submission, extract `jobId` and poll live status.
   - `200` with `Idempotency-Replayed: true` and a consistent `Location`: same job info; poll live status.
   - `409` with `IDEMPOTENCY_IN_PROGRESS`: wait and retry the same key/content (only with support).
   - `422 IDEMPOTENCY_KEY_REUSED`: definite failure; never generates a new key automatically.
   - Without support: no header is sent and an ambiguous POST/timeout/server failure is not retried.
   The full key is never logged. Each deliberate invocation (for example EXE and MSI jobs in one build) gets a different key; retries inside one invocation share it. This gives no guarantee across a restarted pipeline process.

2. **Signed output digest** — required. When live status is `ReadyForDownload`, `outputSha256` must match `^[0-9a-f]{64}$`. It is taken only from that status response (never from submission/replay/cancel responses or the input hash). The downloaded bytes are streamed through SHA-256, compared with `Content-Length` when present, and accepted only when the digest matches. There is no option to skip this verification.

**Compatibility transition condition:** a new client cannot replace the original file using a server that does not return `outputSha256`. It fails with the known `jobId`, shows the error, preserves the original file, and does not start a new job. The server may have completed the signing job; resolve or inspect that job before starting a deliberate new submission. Idempotency support and `outputSha256` support are independent: a server may support one without the other, and the client tests both intermediate cases and the full four-stage API. Before real release use, verify the fourth API stage (`outputSha256`) on the actual server.

The downloaded bytes are written to a unique temporary file in the target directory without overwriting any existing file. After digest verification, the source file is re-checked against the uploaded stream hash and length; only then is it atomically replaced without deleting the target first. Temporary files are removed on failure and the original/external file changes are preserved. Concurrent CLI operations on the same target fail safely. This verifies output integrity against `outputSha256`; it does not claim local certificate trust-chain validation.

### Job statuses

- `Created`, `Queued`, `Processing`: continue polling the same job.
- `PendingApproval`: show that administrator approval is awaited; poll same job.
- `AwaitingPin`: show that administrator intervention is needed; never prompts for a PIN.
- `BlockedByTokenState`: show that intervention is needed and wait on the same job; never opens a new job automatically.
- `ReadyForDownload`: validate `outputSha256`, then download and verify.
- `Failed`, `Rejected`, `Cancelled`, `Expired`: stop without downloading; show safe `errorCode`/`failureReason`.
- Unknown statuses, mismatched job IDs, and malformed responses fail closed.

On Ctrl+C or total timeout, an active known job gets at most one cancellation request using a short independent cleanup timeout. A 200 `Cancelled` response confirms cancellation; a 409 or failed/unconfirmed attempt reports that the job may still be processing or terminal on the server and includes the job ID, while preserving the original timeout/cancellation reason.

## Consumer setup (local Tool)

When a real Tool version is available on a trusted BaGetter or local package feed, run from the consuming repository root while keeping an existing manifest:

```powershell
if (-not (Test-Path '.config/dotnet-tools.json') -and -not (Test-Path 'dotnet-tools.json')) {
    # --output .config keeps the conventional manifest path even on SDKs whose
    # template default is the repository root dotnet-tools.json.
    dotnet new tool-manifest --output .config
}
dotnet tool install SealForge.Cli --local --version 0.1.0
dotnet tool restore
dotnet tool run sealforge configure
```

`configure` is needed only on first use or when the account/server changes. After a fresh checkout, run `dotnet tool restore`. The manifest contains only package/version resolution and no API key.

## MSBuild example

`samples/msbuild/Directory.Build.targets` is a drop-in snippet for a consumer's common targets. It selects the local tool command by default and uses a quoted standalone `SealForgeExe` path when that property is set; it never silently falls back to the other tool if the selected one is missing.

`samples/msbuild/SampleConsumer/SampleConsumer.csproj` includes a packaging target after `Build`. The sample signing target:

- runs only when `SealForgeEnabled=true`;
- keeps the existing target name/order/conditions/BeforeTargets/AfterTargets/dependencies/file selection when applied to an existing project—only the local command is replaced;
- hooks one explicit packaging target, not every Build/Publish phase;
- skips design-time builds and the outer multi-target build;
- does not swallow Exec failures, so packaging does not run after a signing failure;
- uses an incremental stamp so repeated builds of unchanged output do not submit twice.

Build the sample (on a machine with the tool installed or by providing `SealForgeExe`):

```powershell
dotnet build samples/msbuild/SampleConsumer/SampleConsumer.csproj -c Release -p:SealForgeEnabled=true
```

`tests/SealForge.Cli.Tests/MsBuildSampleTests.cs` exercises real MSBuild with a deterministic stand-in signer: success packages the replaced bytes, repeated incremental build submits once, failure stops packaging, disabled signing skips the target, and design-time build skips both.

## Jenkins example

- `samples/jenkins/Jenkinsfile.tool` — local Tool flow with `dotnet tool restore`, `dotnet restore`, pre-check of the three required values and credential file, Jenkins Secret file credential binding, and one build step with `-p:SealForgeEnabled=true`.
- `samples/jenkins/Jenkinsfile.exe` — standalone EXE flow without `dotnet tool restore`, passing the trusted agent path via `-p:SealForgeExe=C:\Tools\SealForge\sealforge.exe`.

Pre-checks verify that all three environment values are present and that the credential file exists, is a file, and is non-empty. The CLI reads the key from the file content. Use a dedicated, least-scoped CI API client and a trusted Windows release job/isolated agent; never bind production keys in PR builds or archive the credential file. Do not run `configure` or install a personal Windows profile on the Jenkins agent; the job supplies the three environment values. Do not wrap the signing step in an unconditional retry loop. On agents using Visual Studio MSBuild.exe, invoke the existing MSBuild path with the same credential scope and properties; open `dir` only inside the credential block if packaging needs a listing.

## Windows shared script example

`samples/windows/sign-artifact.cmd` preserves the artifact and additional options, runs `dotnet tool run sealforge sign ... --in-place` without changing the working directory (so the local tool manifest remains discoverable), and returns `exit /b %ERRORLEVEL%`.

## Inspected server revision and remaining API notes

Client compatibility was checked against server source/main at `18cc2fd` and its API documentation. At that revision:

- `/api/v1/signing-permissions`, `/api/v1/jobs`, status, cancel, and download endpoints exist with the documented fields; `POST /jobs` multipart uses `artifact`, `assignmentId`, optional `clientCorrelationId`, `innerExtensions`, and `innerEntries`.
- The status DTO has no `outputSha256` field.
- The permissions response does not advertise `SealForge-Job-Idempotency: v1`.
- Rate-limit quota rejection appears as 401 at that revision rather than 429/`API_RATE_LIMITED` with `Retry-After`.

The client treats the expected header/value and four API-stage behavior from the task specification as the target contract. The older server can still be used to list permissions and attempt a job, but a job cannot replace the file without `outputSha256`, and an ambiguous submission is never automatically retried without the advertised idempotency header. Verify the actual server branch/deployment before release use.
