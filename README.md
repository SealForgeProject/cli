<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/brand/logo-on-dark.svg">
  <img src="assets/brand/logo-on-light.svg" alt="SealForge" width="330">
</picture>

# SealForge CLI

[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Platform](https://img.shields.io/badge/platform-Windows%20x64%20%7C%20.NET%20tool-2f6f4f)](#system-requirements)

[SealForge](https://getsealforge.com) · [Technical docs](https://github.com/SealForgeProject/sealforge/blob/main/docs/README.md) · [Configuration](docs/configuration.md) · [MSBuild](docs/msbuild.md) · [Jenkins](docs/jenkins.md)

SealForge CLI signs one Windows artifact at a time through a compatible SealForge server. It verifies the selected signing permission, waits for the job, checks the downloaded output against `outputSha256`, and replaces the original file atomically only after verification.

## Quick start

Signing has two phases: first-time configuration and daily signing. If `configure` fails, stop and do not run `sign`.

### First-time setup

On Windows, configure stores the server URL and selected signing permission in the user profile and keeps the API key in Windows Credential Manager.

Standalone EXE:

```powershell
.\sealforge.exe configure
if ($LASTEXITCODE -ne 0) { throw 'SealForge configure failed; sign was not run.' }
```

Local .NET tool from an approved NuGet configuration. Keep an existing tool manifest, add `SealForge.Cli` with `--version 1.1.0` only when it is missing, and restore it when already registered. Use the approved NuGet configuration for both install and restore:

```powershell
$NuGetConfig = 'C:\path\to\approved\NuGet.Config'
$manifest = '.config/dotnet-tools.json'
if (-not (Test-Path $manifest) -and (Test-Path 'dotnet-tools.json')) {
    $manifest = 'dotnet-tools.json'
}
if (-not (Test-Path $manifest)) {
    dotnet new tool-manifest --output .config
    if ($LASTEXITCODE -ne 0) { throw 'SealForge tool manifest creation failed; sign was not run.' }
}
$registered = (Get-Content $manifest -Raw | ConvertFrom-Json).tools.PSObject.Properties.Name -contains 'SealForge.Cli'
if ($registered) {
    dotnet tool restore --configfile "$NuGetConfig"
} else {
    dotnet tool install SealForge.Cli --local --version 1.1.0 --configfile "$NuGetConfig"
}
if ($LASTEXITCODE -ne 0) { throw 'SealForge tool setup failed; sign was not run.' }
dotnet tool run sealforge configure
if ($LASTEXITCODE -ne 0) { throw 'SealForge configure failed; sign was not run.' }
```

Choose one distribution. `configure` is needed only on first use or when the account or server changes.

### Daily signing

Standalone EXE:

```powershell
.\sealforge.exe sign "MyApp.exe" --in-place
```

Local .NET tool:

```powershell
$NuGetConfig = 'C:\path\to\approved\NuGet.Config'
dotnet tool restore --configfile "$NuGetConfig"
if ($LASTEXITCODE -ne 0) { throw 'SealForge tool restore failed; sign was not run.' }
dotnet tool run sealforge sign "MyApp.exe" --in-place
```

### Advanced: build from a Git checkout

Use a .NET SDK compatible with [`global.json`](global.json), then build, test, and produce both distributions from one version parameter:

```powershell
dotnet restore SealForge.sln
if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed.' }
dotnet build SealForge.sln -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed.' }
dotnet test SealForge.sln -c Release --no-build
if ($LASTEXITCODE -ne 0) { throw 'dotnet test failed.' }
pwsh ./scripts/build-release.ps1 -Version 1.1.0
if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }
```

Outputs:

- `artifacts/tool/SealForge.Cli.1.1.0.nupkg`
- `artifacts/win-x64/sealforge.exe`

See [build and distribution](docs/build-and-release.md) for details.

## System requirements

- **Standalone EXE:** Windows x64; self-contained single file, no .NET installation required.
- **Local or global .NET tool:** .NET 10 runtime/SDK compatible with `net10.0`; command `sealforge`.
- **Server:** a compatible SealForge server reachable at an HTTPS root URL. The client appends `/api/v1` once. TLS validation stays enabled.
- **API client:** scopes `submit`, `status`, and `download`; an explicit non-zero signing permission UUID (`assignmentId`) is required.
- **Verified output:** the live `ReadyForDownload` status response must provide a valid 64-character lowercase hexadecimal `outputSha256`. Without it, the CLI exits with code 6, reports the job ID, and does not download or replace the file.
- **Windows profile:** `configure` uses `%LOCALAPPDATA%\SealForge\config.json` for the URL and assignment ID and Windows Credential Manager for the API key. Headless and non-Windows hosts use the three environment variables instead.

## Features

- **In-place signing:** `.exe`, `.dll`, `.msi`, and `.nupkg` inputs; one artifact per invocation.
- **Verified output:** streaming SHA-256 check against `outputSha256`, complete-transfer check, and atomic replacement.
- **Job handling:** permission check, status polling, wait states, cancellation, timeouts, and cleanup.
- **NUPKG inner signing:** extension selection or exact package paths, with server-side limits and approval decisions surfaced safely.

## For developers

Configuration source priority is fixed:

1. If any of `SEALFORGE_URL`, `SEALFORGE_ASSIGNMENT_ID`, `SEALFORGE_API_KEY_FILE` is defined, even empty, all three are required and the Windows profile is not read.
2. Otherwise on Windows, the URL and assignment ID come from `sealforge configure` and the API key from Windows Credential Manager.
3. Otherwise the command exits with code 2. There is no fallback between sources.

In CI, check all three values and the credential file before the build. Never put the API key in arguments, project files, manifests, logs, or example output.

```text
sealforge sign <artifact> --in-place [--timeout <hh:mm:ss>] [--correlation-id <value>]
sealforge sign <package.nupkg> --in-place --inner-extensions .dll,.exe
sealforge sign <package.nupkg> --in-place --inner-entry <zip-path> [--inner-entry <zip-path> ...]
sealforge --help
sealforge --version
```

Existing target command replacement (`SealForgeCommand` is defined in [samples/msbuild/Directory.Build.targets](samples/msbuild/Directory.Build.targets) and described in [MSBuild integration](docs/msbuild.md)):

```xml
<Exec Command='$(SealForgeCommand) sign "$(TargetPath)" --in-place'
      WorkingDirectory="$(MSBuildProjectDirectory)" />
```

Exit codes:

| Code | Meaning |
|---:|---|
| 0 | Verified signed output replaced the input |
| 2 | Usage or configuration error |
| 3 | Authentication or permission error |
| 4 | API/transport error or ambiguous submission |
| 5 | Job failed, rejected, cancelled, or expired |
| 6 | Integrity or local file error; can also occur after a successful replacement when confirmation output fails |
| 7 | Timeout |
| 130 | User cancellation |

See [MSBuild integration](docs/msbuild.md), [Jenkins CI](docs/jenkins.md), [configuration](docs/configuration.md), and [signing flow](docs/signing-flow.md).

## Documentation

- [Configuration](docs/configuration.md)
- [Signing flow and file safety](docs/signing-flow.md)
- [Build and distribution](docs/build-and-release.md)
- [MSBuild integration](docs/msbuild.md)
- [Jenkins CI](docs/jenkins.md)
- [MSBuild sample](samples/msbuild/Directory.Build.targets) and [sample consumer](samples/msbuild/SampleConsumer/SampleConsumer.csproj)
- [Jenkins samples](samples/jenkins) and [Windows command script sample](samples/windows/sign-artifact.cmd)
- [SealForge technical documentation](https://github.com/SealForgeProject/sealforge/blob/main/docs/README.md) and [product usage guide](https://getsealforge.com/usage.html)

## Security and license

- Store the API key only in Windows Credential Manager or in the file referenced by `SEALFORGE_API_KEY_FILE`. Never place it in command-line arguments, project files, MSBuild properties, tool manifests, or logs.
- Install the tool only from a trusted NuGet source. Use a dedicated, least-privileged CI client and a Jenkins Secret file credential; never bind production keys to pull-request builds.
- TLS validation remains enabled and redirects are disabled for credential-bearing requests. Verify the `outputSha256` requirement above before release use; the CLI does not claim local certificate-chain verification.
- Report suspected vulnerabilities privately as described in the [SealForge security policy](https://github.com/SealForgeProject/sealforge/blob/main/SECURITY.md): `security [at] getsealforge [dot] com`. Do not open a public issue.
- Licensed under the Apache License, Version 2.0; see [LICENSE](LICENSE).
