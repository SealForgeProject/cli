# Build and distribution

The repository produces two distributions from the same source and version:

1. `SealForge.Cli` local/global .NET tool package (`sealforge` command)
2. Standalone self-contained Windows x64 single-file executable (`sealforge.exe`)

Both use the same entry point, help, version output, configuration rules, commands, and exit codes. `SealForge.Client` is a project reference carried inside the tool package.

## Build from a checkout

Use the SDK selected by `global.json`:

```powershell
dotnet --info
dotnet restore SealForge.sln
dotnet build SealForge.sln -c Release --no-restore
dotnet test SealForge.sln -c Release --no-build
```

## Produce both distributions

Pass one version to the release build script:

```powershell
pwsh ./scripts/build-release.ps1 -Version <version>
```

Equivalent commands:

```powershell
$project = 'src/SealForge.Cli/SealForge.Cli.csproj'
$version = '<version>'
dotnet pack $project -c Release -p:Version=$version -o artifacts/tool
if ($LASTEXITCODE -ne 0) { throw 'Tool paketi üretilemedi.' }
dotnet publish $project -c Release -r win-x64 --self-contained true -p:Version=$version -p:PackAsTool=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded -o artifacts/win-x64
if ($LASTEXITCODE -ne 0) { throw 'Windows EXE üretilemedi.' }
```

Outputs:

- `artifacts/tool/SealForge.Cli.<version>.nupkg` — tool package with `SealForge.Client.dll` in its payload
- `artifacts/win-x64/sealforge.exe` — self-contained single-file Windows x64 executable

The Windows EXE does not require a .NET installation on the target machine. The tool package targets `net10.0` and requires the .NET 10 runtime.

## Install the local tool from a trusted feed

Keep an existing manifest and use an approved NuGet configuration and the version produced by the build. Add the tool only when it is missing; restore it when already registered. Use the approved NuGet configuration for both operations:

```powershell
$version = '1.1.0'
$nugetConfig = '<approved-NuGet.Config>'
$manifest = '.config/dotnet-tools.json'
if (-not (Test-Path $manifest) -and (Test-Path 'dotnet-tools.json')) {
    $manifest = 'dotnet-tools.json'
}
if (-not (Test-Path $manifest)) {
    dotnet new tool-manifest --output .config
}
$registered = (Get-Content $manifest -Raw | ConvertFrom-Json).tools.PSObject.Properties.Name -contains 'SealForge.Cli'
if ($registered) {
    dotnet tool restore --configfile $nugetConfig
} else {
    dotnet tool install SealForge.Cli --local --version $version --configfile $nugetConfig
}
if ($LASTEXITCODE -ne 0) { throw 'SealForge tool setup failed; sign was not run.' }
dotnet tool run sealforge configure
if ($LASTEXITCODE -ne 0) { throw 'SealForge configure failed; sign was not run.' }
```

`dotnet new tool-manifest` is needed only when the consumer has no manifest. `configure` is needed only for first use or after changing the Windows account or server; do not continue to signing when `configure` fails. In daily builds, use `dotnet tool restore --configfile $nugetConfig` for an already registered tool and then `dotnet tool run sealforge sign <artifact> --in-place`. Do not put an API key in the manifest or package source configuration.

## Package README

The NuGet package includes a short plain-Markdown README so its package page does not depend on GitHub-specific HTML, images, or relative links. The root repository README is for the GitHub/developer view and is not embedded in the package.
