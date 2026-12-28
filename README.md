<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/brand/logo-on-dark.svg">
  <img src="assets/brand/logo-on-light.svg" alt="SealForge" width="330">
</picture>

# SealForge CLI

**Sign code, keep your keys.**

[![NuGet](https://img.shields.io/nuget/v/sealforge?label=NuGet&logo=nuget&logoColor=white&style=flat-square&labelColor=243033&color=316b73)](https://www.nuget.org/packages/sealforge)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20macOS-2f6f4f)](#requirements)

[SealForge](https://getsealforge.com) · [Technical docs](https://github.com/SealForgeProject/sealforge/blob/main/docs/README.md) · [Configuration](docs/configuration.md) · [MSBuild](docs/msbuild.md) · [Jenkins](docs/jenkins.md)

SealForge CLI signs one Windows artifact through a compatible SealForge server. It verifies the selected signing permission, waits for the job, checks the downloaded output against `outputSha256`, and replaces the original file atomically only after verification.

Supported inputs: `.exe`, `.dll`, `.msi`, `.nupkg`, and `.vsto.zip` (VSTO/ClickOnce manifest bundles); one artifact per invocation.

## Quick start

Signing has two phases: first-time configuration and daily signing. If `configure` fails, stop and do not run `sign`.

### First-time setup

On Windows, `configure` stores the server URL and selected signing permission in the user profile and keeps the API key in Windows Credential Manager. On other hosts, use the `SEALFORGE_*` environment variables described in [Configuration](docs/configuration.md).

Standalone binary:

```powershell
.\sealforge.exe configure
```

Local .NET tool:

```powershell
dotnet tool install sealforge --local
dotnet tool run sealforge configure
```

Choose one distribution. `configure` is needed only on first use or after changing the Windows account or server. If `configure` fails, stop and do not run `sign`. For approved NuGet configuration, existing manifests, restore steps, and CI setup, see [Build and distribution](docs/build-and-release.md) and [Jenkins CI](docs/jenkins.md).

### Daily signing

Standalone binary:

```powershell
sealforge sign "MyApp.exe" --in-place
```

Local .NET tool:

```powershell
dotnet tool run sealforge sign "MyApp.exe" --in-place
```

For standalone use, run the binary for your platform from its folder or with `sealforge` on `PATH`. `--in-place` is required: the verified signed output replaces the input file. Use `sealforge --help` for timeout, correlation ID, and NUPKG inner-signing options. For a VSTO/ClickOnce add-in, sign its `.vsto.zip` bundle the same way; see [VSTO / ClickOnce](docs/vsto.md).

## Requirements

- **Standalone binaries:** self-contained single-file binaries for Windows x64, Linux x64, Linux ARM64, and macOS ARM64; no .NET installation required.
- **Local or global .NET tool:** .NET 10 runtime/SDK; command `sealforge`.
- **Server:** compatible SealForge server at an HTTPS root URL. The client appends `/api/v1` once and keeps TLS validation enabled.
- **API client:** `submit`, `status`, and `download` scopes plus an explicit non-zero signing permission UUID (`assignmentId`).
- **VSTO bundles:** the server must support `.vsto.zip` signing, and the selected permission must use an RSA certificate; the server rejects a non-RSA permission with HTTP 400 before creating a job. The CLI uploads `.vsto.zip` unchanged and verifies `outputSha256`; the server worker signs and verifies the manifests.
- **Verified output:** live `ReadyForDownload` status must provide a valid 64-character lowercase hexadecimal `outputSha256`. Without it, the CLI exits with code 6, reports the job ID, and does not download or replace the file.

## Documentation

- [Configuration](docs/configuration.md): profile, environment variables, and credential rules
- [Signing flow](docs/signing-flow.md): retries, statuses, verification, file safety, and exit codes
- [VSTO / ClickOnce](docs/vsto.md): bundle layout, packing, permission requirements, and signing flow
- [Build and distribution](docs/build-and-release.md): build from source, release packaging, and tool installation
- [Release and CI](docs/release.md): CI, tag-triggered release, NuGet trusted publishing, and repository settings
- [MSBuild integration](docs/msbuild.md): minimal targets, `sealforge msbuild init`, and the optional incremental reference
- [Jenkins CI](docs/jenkins.md): Jenkins samples and release binding
- [MSBuild target template](src/SealForge.Cli/Templates/SealForge.Sign.targets), [incremental reference](samples/msbuild/SealForge.Incremental.targets), [sample consumer](samples/msbuild/SampleConsumer/SampleConsumer.csproj), [VSTO pack script](samples/vsto/pack-vsto.ps1), and [Windows command script](samples/windows/sign-artifact.cmd)
- [SealForge technical documentation](https://github.com/SealForgeProject/sealforge/blob/main/docs/README.md) and [product usage guide](https://getsealforge.com/usage.html)

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Committers and reviewers: [SealForgeProject owners](https://github.com/orgs/SealForgeProject/people?query=role%3Aowner) ([@semihkiroglu](https://github.com/semihkiroglu))
- Approvers: [SealForgeProject owners](https://github.com/orgs/SealForgeProject/people?query=role%3Aowner) ([@semihkiroglu](https://github.com/semihkiroglu))

The CLI sends information only to the SealForge server you configure and collects no telemetry. See [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md) for the full policy, including the privacy policy.

## Security and license

- Store the API key only in Windows Credential Manager or the file referenced by `SEALFORGE_API_KEY_FILE`. Never place it in command-line arguments, project files, MSBuild properties, tool manifests, or logs.
- Install the tool only from a trusted NuGet source. Use a dedicated, least-privileged CI client; never bind production keys to pull-request builds.
- Report suspected vulnerabilities privately as described in the [SealForge security policy](https://github.com/SealForgeProject/sealforge/blob/main/SECURITY.md): `security [at] getsealforge [dot] com`. Do not open a public issue.
- Licensed under the Apache License, Version 2.0; see [LICENSE](LICENSE).
