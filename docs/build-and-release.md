# Build and distribution

The repository produces the following distributions from the same source and the version in `Directory.Build.props`:

1. `sealforge` local/global .NET tool package (`sealforge` command)
2. Self-contained single-file binaries for Windows x64 (`sealforge.exe`), Linux x64, Linux ARM64, and macOS ARM64 (`sealforge`)

All of them use the same entry point, help, version output, configuration rules, commands, and exit codes. `SealForge.Client` is a project reference carried inside the tool package.

## Build from a checkout

Use the SDK selected by `global.json`:

```powershell
dotnet --info
if ($LASTEXITCODE -ne 0) { throw 'dotnet SDK check failed.' }
dotnet restore SealForge.sln
if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed.' }
dotnet build SealForge.sln -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed.' }
dotnet test SealForge.sln -c Release --no-build
if ($LASTEXITCODE -ne 0) { throw 'dotnet test failed.' }
```

## Produce all distributions

Set `<VersionPrefix>` (and optionally `<VersionSuffix>`) in `Directory.Build.props`; that file is the single version source. The release build script reads it and builds every distribution with it:

```powershell
pwsh ./scripts/build-release.ps1
if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }
```

Equivalent commands (MSBuild reads `Directory.Build.props` automatically):

```powershell
$project = 'src/SealForge.Cli/SealForge.Cli.csproj'
dotnet pack $project -c Release -o artifacts/tool
if ($LASTEXITCODE -ne 0) { throw 'Tool paketi üretilemedi.' }
foreach ($rid in 'win-x64', 'linux-x64', 'linux-arm64', 'osx-arm64') {
    dotnet publish $project -c Release -r $rid --self-contained true -p:PackAsTool=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded -o "artifacts/$rid"
    if ($LASTEXITCODE -ne 0) { throw "Standalone binary build failed for $rid." }
}
```

Outputs:

- `artifacts/tool/sealforge.<version>.nupkg` — tool package with `SealForge.Client.dll` in its payload; `<version>` is the evaluated version from `Directory.Build.props`
- `artifacts/win-x64/sealforge.exe`, `artifacts/linux-x64/sealforge`, `artifacts/linux-arm64/sealforge`, `artifacts/osx-arm64/sealforge` — self-contained single-file binaries
- `artifacts/SHA256SUMS.txt` — checksums for all of the above (written by the script)

GitHub Releases attach the same files under flat platform-suffixed names (`sealforge.<version>.nupkg`, `sealforge-win-x64.exe`, `sealforge-linux-x64`, `sealforge-linux-arm64`, `sealforge-osx-arm64`) with a matching `SHA256SUMS.txt`; see [Release and CI](release.md).

The standalone binaries do not require a .NET installation on the target machine. The tool package targets `net10.0` and requires the .NET 10 runtime.

## Install the local tool from a trusted feed

Keep an existing manifest and use an approved NuGet configuration and the version produced by the build. Add the tool only when it is missing; restore it when already registered. Use the approved NuGet configuration for both operations:

```powershell
$version = '<version>'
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
    dotnet tool install sealforge --local --version $version --configfile "$NuGetConfig"
}
if ($LASTEXITCODE -ne 0) { throw 'SealForge tool setup failed; sign was not run.' }
dotnet tool run sealforge configure
if ($LASTEXITCODE -ne 0) { throw 'SealForge configure failed; sign was not run.' }
```

`dotnet new tool-manifest` is needed only when the consumer has no manifest. `configure` is needed only for first use or after changing the Windows account or server; do not continue to signing when `configure` fails. Do not put an API key in the manifest or package source configuration.

## Daily use

Restore the registered local tool from the approved NuGet configuration, check the exit code, then sign:

```powershell
$NuGetConfig = 'C:\path\to\approved\NuGet.Config'
dotnet tool restore --configfile "$NuGetConfig"
if ($LASTEXITCODE -ne 0) { throw 'SealForge tool restore failed; sign was not run.' }
dotnet tool run sealforge sign "MyApp.exe" --in-place
```

For the standalone binary, configure once on Windows and then sign; on Linux and macOS, set the `SEALFORGE_*` environment variables instead of configuring. Stop when `configure` fails, and do not run `sign`:

```powershell
.\sealforge.exe configure
if ($LASTEXITCODE -ne 0) { throw 'SealForge configure failed; sign was not run.' }
```

With the standalone binary for your platform on `PATH`:

```powershell
sealforge sign "MyApp.exe" --in-place
```

## Package README

The NuGet package includes a short plain-Markdown README so its package page does not depend on GitHub-specific HTML, images, or relative links. The root repository README is for the GitHub/developer view and is not embedded in the package.

## Package metadata

`src/SealForge.Cli/SealForge.Cli.csproj` carries the package presentation: `PackageIcon` (`assets/brand/icon-128.png`, a Rev. 12 export packed at the package root), `PackageProjectUrl`, `RepositoryUrl`/`RepositoryType`, and `PackageTags`. The same project sets `ApplicationIcon` (`assets/brand/sealforge.ico`) so the Windows executable embeds the Rev. 12 icon at every size from 16 to 256 px.
