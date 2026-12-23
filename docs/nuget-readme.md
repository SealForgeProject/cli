# SealForge CLI

`SealForge.Cli` is the .NET tool package for signing one artifact through a self-hosted SealForge server. It signs `.exe`, `.dll`, `.msi`, and `.nupkg` files in place after downloading and verifying the signed output against `outputSha256`.

## Use

```text
sealforge configure
sealforge sign "MyApp.exe" --in-place
```

`sign` replaces the input file atomically only after the server returns a verified signed output. On failure the original file is preserved.

Use `sealforge --help` for commands and options, including timeout, correlation ID, and NUPKG inner file selection.

## Configuration

Environment variables are selected together when any of these names is defined:

- `SEALFORGE_URL` — HTTPS server root
- `SEALFORGE_ASSIGNMENT_ID` — non-zero UUID of the signing permission
- `SEALFORGE_API_KEY_FILE` — readable file containing only the Bearer API key

If none is defined on Windows, `sealforge configure` stores the server URL and assignment ID in `%LOCALAPPDATA%\SealForge\config.json` and keeps the API key in Windows Credential Manager. There is no fallback between sources. Running a compatible server with `outputSha256` is required.

## Security

Never put the API key in command-line arguments, project files, a tool manifest, or logs. TLS validation stays enabled, redirects are disabled for credential-bearing requests, and the downloaded bytes are verified before replacement.
