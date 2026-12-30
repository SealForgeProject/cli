# SealForge CLI

**Sign code, keep your keys.**

`sealforge` is the .NET tool package for signing one artifact through a self-hosted SealForge server. It signs `.exe`, `.dll`, `.msi`, `.nupkg`, and `.vsto.zip` files after downloading and verifying the signed output against `outputSha256`; `--in-place` replaces the input file and `--output <path>` writes a separate signed file while leaving the input unchanged.

Requires the .NET 10 SDK or runtime and runs on Windows, Linux, and macOS. SealForge CLI 1.x supports SealForge Server 1.x over `/api/v1`; see [Compatibility](https://github.com/SealForgeProject/cli/blob/main/docs/compatibility.md).

## Use

Signing has two phases: first-time configuration and daily signing. If `configure` fails, stop and do not run `sign`.

### First-time setup

Install the tool from an approved NuGet configuration. Keep an existing tool manifest, install `sealforge` only when it is missing, and restore it when already registered. Use the approved NuGet configuration for both install and restore:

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
$registered = (Get-Content $manifest -Raw | ConvertFrom-Json).tools.PSObject.Properties.Name -contains 'sealforge'
if ($registered) {
    dotnet tool restore --configfile "$NuGetConfig"
} else {
    dotnet tool install sealforge --local --configfile "$NuGetConfig"
}
if ($LASTEXITCODE -ne 0) { throw 'SealForge tool setup failed; sign was not run.' }
dotnet tool run sealforge configure
if ($LASTEXITCODE -ne 0) { throw 'SealForge configure failed; sign was not run.' }
```

`configure` is Windows-only. It stores the server URL and selected signing permission in `%LOCALAPPDATA%\SealForge\config.json` and keeps the API key in Windows Credential Manager. On Linux and macOS, skip it and set the `SEALFORGE_URL`, `SEALFORGE_ASSIGNMENT_ID`, and `SEALFORGE_API_KEY_FILE` environment variables described under Configuration below. `configure` is needed only on first use or when the account or server changes.

### Daily signing

Restore an already registered local tool from the approved NuGet configuration, then sign:

```powershell
$NuGetConfig = 'C:\path\to\approved\NuGet.Config'
dotnet tool restore --configfile "$NuGetConfig"
if ($LASTEXITCODE -ne 0) { throw 'SealForge tool restore failed; sign was not run.' }
dotnet tool run sealforge sign "MyApp.exe" --in-place
```

Use `--in-place` or `--output <path>`, exactly one per invocation. Use `sealforge --help` for commands and options, including timeout, correlation ID, and NUPKG inner file selection.

For a VSTO/ClickOnce add-in, sign its `.vsto.zip` bundle with the same command:

```powershell
dotnet tool run sealforge sign "AddIn.vsto.zip" --in-place
```

The selected permission must use an RSA certificate; the server rejects non-RSA permissions with HTTP 400 before creating a job. Pack publish files with forward-slash ZIP entry names and sign payload binaries before packing; see [VSTO / ClickOnce](https://github.com/SealForgeProject/cli/blob/main/docs/vsto.md).

## MSBuild

Replace only the local signing command in an existing target:

```xml
<Exec Command='$(SealForgeCommand) sign "$(TargetPath)" --in-place'
      WorkingDirectory="$(MSBuildProjectDirectory)" />
```

`SealForgeCommand` is defined in the [minimal MSBuild targets](https://github.com/SealForgeProject/cli/blob/main/src/SealForge.Cli/Templates/SealForge.Sign.targets) and explained in [MSBuild integration](https://github.com/SealForgeProject/cli/blob/main/docs/msbuild.md). The direct `Exec` form works with the Windows profile. `sealforge msbuild init` writes the same minimal targets file into your repository.

## Configuration

Environment variables are selected together when any of these names is defined:

- `SEALFORGE_URL` — HTTPS server root
- `SEALFORGE_ASSIGNMENT_ID` — non-zero UUID of the signing permission
- `SEALFORGE_API_KEY_FILE` — readable file containing only the Bearer API key

If none is defined, the `sealforge configure` profile (Windows only) supplies the server URL and assignment ID from `%LOCALAPPDATA%\SealForge\config.json` and the API key from Windows Credential Manager. There is no fallback between sources. Running a compatible server with `outputSha256` is required.

## Security

Never put the API key in command-line arguments, project files, a tool manifest, or logs. TLS validation stays enabled, redirects are disabled for credential-bearing requests, and the downloaded bytes are verified before writing the destination. Failure before the atomic write preserves the input file and any existing output file; if confirmation output fails after a successful write, the command returns exit code 6 and the verified signed file remains in place.

## License

Licensed under the Apache License, Version 2.0.
