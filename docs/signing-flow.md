# Signing flow

The CLI signs one input file per invocation:

- `.exe`, `.dll`, `.msi`, `.nupkg`, `.vsto.zip`
- Exactly one destination option: `--in-place` replaces the input file; `--output <path>` writes a separate signed file and leaves the input unchanged
- The destination is written only after the signed output has been verified

## Protocol

All endpoints are under `/api/v1`:

- `GET /api/v1/signing-permissions` — verifies the selected assignment and advertises optional idempotency support
- `POST /api/v1/jobs` — submits one multipart artifact
- `GET /api/v1/jobs/{jobId}` — polls the same live job
- `GET /api/v1/jobs/{jobId}/download` — downloads the signed bytes
- `POST /api/v1/jobs/{jobId}/cancel` — used at most once when cancelling or timing out an active known job

The multipart form contains one `artifact` file part using only the file name and bytes, one canonical `assignmentId`, optional `clientCorrelationId`, and either repeated `innerExtensions`/`innerEntries` selector fields or neither. `artifactType` is never sent. No `/health` request is made before signing. When `--correlation-id` is supplied, the CLI echoes it in the job-accepted line, the final success line, and any later error summary; status poll lines print only the job ID.

## Destination

- `--in-place` and `--output <path>` are mutually exclusive; exactly one is required.
- `--output` must name a file in an existing directory and must differ from the input path. The input file is never modified; an existing output file is replaced atomically only after verification.

## Retries and rate limits

- HTTP 429 honors `Retry-After` and the API rate-limit error. A valid wait longer than the current bounded backoff is honored in full; missing or invalid values use increasing delays from 2 to 10 seconds.
- A submission uses an `Idempotency-Key` only when the permissions response advertises `SealForge-Job-Idempotency: v1`. Without that support, `POST /api/v1/jobs` is sent once, including for 429 and ambiguous transport results.
- With idempotency support, retries reuse the same key, file name, bytes, fields, and correlation value. A `200` replay must carry `Idempotency-Replayed: true` and a matching `Location`. `409 IDEMPOTENCY_IN_PROGRESS` waits and retries the same request; `422 IDEMPOTENCY_KEY_REUSED` is a definite failure. A new invocation generates a new key.
- HTTP 401 and 403 stop immediately without retrying.
- Safe GET requests retry limited transport failures and 502/503/504 responses.
- If an error response body cannot be read after status and headers arrive, status and `Retry-After` are preserved; it is not turned into a generic transport result. A 429 is reported as a rate-limit error with its available `Retry-After` information.
- Definitive submission errors (400, 404, 413, 415, 507, and others) are shown without changing the content, permission, or target. An ambiguous submission without idempotency support is reported as unknown and is not retried.

## Job statuses

| Status | Action |
|---|---|
| `Created`, `Queued`, `Processing` | Keep polling the same job. |
| `PendingApproval` | Show that administrator approval is pending and poll the same job. |
| `AwaitingPin` | Show that administrator intervention is required. Never prompt for a PIN. |
| `BlockedByTokenState` | Show that intervention is required and wait on the same job. |
| `ReadyForDownload` | Validate `outputSha256`, then download and verify. |
| `Failed`, `Rejected`, `Cancelled`, `Expired` | Stop without downloading; show the safe error code and failure reason. |

Unknown statuses, malformed responses, missing job IDs, and mismatched job IDs fail closed.

## Output verification and destination write

When the live status is `ReadyForDownload`, `outputSha256` must be a 64-character lowercase hexadecimal SHA-256 value. It is read only from that status response. If it is missing or invalid, the command exits with code 6, reports the known `jobId`, does not download, does not create another job, and leaves the input file and any existing output file unchanged.

The download must be HTTP 200 with `application/octet-stream` and a complete binary body. The client streams the bytes through SHA-256, checks `Content-Length` when present, rejects empty, partial, wrong-type, or mismatched downloads, and never keeps the whole file in memory. This verifies the downloaded bytes against `outputSha256`; it does not claim local certificate-chain verification.

The verified output is written to a unique temporary file beside the destination without overwriting an existing file. Before writing the destination, the input is checked again against the uploaded stream hash and size. The write is a single atomic move to the input (`--in-place`) or output path (`--output`); the destination is not deleted first. Temporary files are cleaned up on failure. A failure before the atomic move leaves the input file (or an external change to it) and any existing output file untouched, and the failure type determines the exit code; a local file or integrity error returns code 6, while configuration, permission, API, job, timeout, and cancellation failures keep their documented exit codes. If the atomic move succeeds and writing the success confirmation then fails, the command can also return code 6 while the verified signed output remains in place; it does not claim the destination was preserved. Zero is returned only after a successful write and confirmation write.

Concurrent CLI operations on the same target (the input for `--in-place`, the output path for `--output`) are excluded with a cross-process lock held for the whole asynchronous operation. The lock file lives in the current user's local application data directory, not the TEMP/TMPDIR location, so processes with different temporary directory settings still share the same target lock. A second invocation exits with code 6 before making HTTP requests. The lock is released by the operating system if a process crashes. Different targets remain independent, and unrelated lock file errors are not reported as lock contention.

On user cancellation or total timeout, an active known job gets at most one cancellation request with a short independent cleanup timeout. The result reports whether cancellation was confirmed; a conflict or failed cleanup does not replace the original timeout or cancellation reason.

## Total timeout

The single timeout budget starts before the permission request and covers upload, polling, waits, download, and local verification and writing the destination. The default is `00:15:00`. A wait that cannot fit in the remaining budget fails with timeout behavior.

## Exit codes

| Code | Meaning |
|---:|---|
| 0 | Verified signed output written to the selected destination |
| 2 | Usage or configuration error |
| 3 | Authentication or permission error |
| 4 | API/transport error or ambiguous submission |
| 5 | Job failed, rejected, cancelled, or expired |
| 6 | Integrity or local file error; can also occur after a successful write when confirmation output fails |
| 7 | Timeout |
| 130 | User cancellation |

## VSTO / ClickOnce bundles

- A `.vsto.zip` input is accepted by the compound suffix on the full file name. A plain `.zip` is rejected locally and by the server; inner-signing options remain valid only for `.nupkg`.
- A `.vsto.zip` input is uploaded through the same flow as other artifacts. The selected permission's certificate must be RSA; the server rejects a non-RSA permission with HTTP 400 before creating a job, and the command exits with code 4 without writing the destination.
- The CLI treats the bundle as one opaque artifact: it uploads the bytes unchanged, polls the job, checks the downloaded `outputSha256`, and writes the verified output to the chosen destination (`--in-place` replaces the input; `--output <path>` leaves the input unchanged). It does not pack folders, parse ZIP entries, or verify XML manifests locally.
- The server worker signs both manifests, updates payload hashes and the deployment manifest dependency, adds RFC 3161 timestamps, and verifies the result before `ReadyForDownload`. See [VSTO / ClickOnce](vsto.md) for preparing the bundle.

## NUPKG inner signing

- No selector: package-only signing; neither selector field is sent.
- `--inner-extensions`: comma-separated `.exe`/`.dll` values are normalized, deduplicated, and sent as separate `innerExtensions` fields.
- `--inner-entry`: repeatable exact ZIP paths are sent as separate `innerEntries` fields in input order. Paths are case-sensitive, relative, at most 512 characters, use forward slashes, and must not be absolute, contain backslashes, empty segments, `.` or `..`, control characters, glob characters, colons, or duplicates.
- The two selector modes cannot be combined and are valid only for `.nupkg` inputs.
- The CLI rejects more than 256 exact inner entries locally as request validation. This is a client-side limit; it does not encode server thresholds or approval policy. If the server rejects a selection, show its safe error without truncating, splitting, retrying as package-only, or changing the selection.
- Server-side rules for already-signed files and exact entries are not duplicated by the CLI.
