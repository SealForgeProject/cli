<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/brand/logo-on-dark.svg">
  <img src="assets/brand/logo-on-light.svg" alt="SealForge" width="330">
</picture>

# SealForge CLI

[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Platform](https://img.shields.io/badge/platform-Windows%20x64%20%7C%20.NET%20tool-2f6f4f)](#requirements)

[SealForge](https://getsealforge.com) · [Technical docs](https://github.com/SealForgeProject/sealforge/blob/main/docs/README.md) · [Configuration](docs/configuration.md) · [MSBuild](docs/msbuild.md) · [Jenkins](docs/jenkins.md)

SealForge CLI signs one Windows artifact through a compatible SealForge server. It verifies the selected signing permission, waits for the job, checks the downloaded output against `outputSha256`, and replaces the original file atomically only after verification.

Supported inputs: `.exe`, `.dll`, `.msi`, and `.nupkg`; one artifact per invocation.

## Quick start

Signing has two phases: first-time configuration and daily signing. If `configure` fails, stop and do not run `sign`.

### First-time setup

On Windows, `configure` stores the server URL and selected signing permission in the user profile and keeps the API key in Windows Credential Manager. On other hosts, use the `SEALFORGE_*` environment variables described in [Configuration](docs/configuration.md).

Standalone EXE:

```powershell
.\sealforge.exe configure
if ($LASTEXITCODE -ne 0) { throw 'SealForge configure failed; sign was not run.' }
```

Local .NET tool from an approved NuGet configuration:

```powershell
dotnet tool install SealForge.Cli --local --configfile "C:\path\to\approved\NuGet.Config"
if ($LASTEXITCODE -ne 0) { throw 'SealForge tool setup failed; sign was not run.' }
dotnet tool run sealforge configure
if ($LASTEXITCODE -ne 0) { throw 'SealForge configure failed; sign was not run.' }
```

Choose one distribution. `configure` is needed only on first use or after changing the Windows account or server. To preserve an existing tool manifest, restore registered tools, or run setup in CI, see [Build and distribution](docs/build-and-release.md) and [Jenkins CI](docs/jenkins.md).

### Daily signing

Standalone EXE:

```powershell
.\sealforge.exe sign "MyApp.exe" --in-place
```

Local .NET tool:

```powershell
dotnet tool restore --configfile "C:\path\to\approved\NuGet.Config"
if ($LASTEXITCODE -ne 0) { throw 'SealForge tool restore failed; sign was not run.' }
dotnet tool run sealforge sign "MyApp.exe" --in-place
```

`--in-place` is required: the verified signed output replaces the input file. Use `sealforge --help` for timeout, correlation ID, and NUPKG inner-signing options.

## Requirements

- **Standalone EXE:** Windows x64; no .NET installation required.
- **Local or global .NET tool:** .NET 10 runtime/SDK; command `sealforge`.
- **Server:** compatible SealForge server at an HTTPS root URL. The client appends `/api/v1` once and keeps TLS validation enabled.
- **API client:** `submit`, `status`, and `download` scopes plus an explicit non-zero signing permission UUID (`assignmentId`).
- **Verified output:** live `ReadyForDownload` status must provide a valid 64-character lowercase hexadecimal `outputSha256`. Without it, the CLI exits with code 6, reports the job ID, and does not download or replace the file.

## Documentation

- [Configuration](docs/configuration.md): profile, environment variables, and credential rules
- [Signing flow](docs/signing-flow.md): retries, statuses, verification, file safety, and exit codes
- [Build and distribution](docs/build-and-release.md): build from source, release packaging, and tool installation
- [MSBuild integration](docs/msbuild.md): targets, state, and packaging guard
- [Jenkins CI](docs/jenkins.md): Jenkins samples and release binding
- [MSBuild sample](samples/msbuild/Directory.Build.targets), [sample consumer](samples/msbuild/SampleConsumer/SampleConsumer.csproj), and [Windows command script](samples/windows/sign-artifact.cmd)
- [SealForge technical documentation](https://github.com/SealForgeProject/sealforge/blob/main/docs/README.md) and [product usage guide](https://getsealforge.com/usage.html)

## Security and license

- Store the API key only in Windows Credential Manager or the file referenced by `SEALFORGE_API_KEY_FILE`. Never place it in command-line arguments, project files, MSBuild properties, tool manifests, or logs.
- Install the tool only from a trusted NuGet source. Use a dedicated, least-privileged CI client; never bind production keys to pull-request builds.
- Report suspected vulnerabilities privately as described in the [SealForge security policy](https://github.com/SealForgeProject/sealforge/blob/main/SECURITY.md): `security [at] getsealforge [dot] com`. Do not open a public issue.
- Licensed under the Apache License, Version 2.0; see [LICENSE](LICENSE).
