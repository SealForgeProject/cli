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

Keep an existing manifest and use a trusted NuGet source configuration and the version produced by the build:

```powershell
if (-not (Test-Path '.config/dotnet-tools.json') -and -not (Test-Path 'dotnet-tools.json')) {
    dotnet new tool-manifest --output .config
}
dotnet tool install SealForge.Cli --local --version <version>
dotnet tool restore
dotnet tool run sealforge configure
```

`dotnet new tool-manifest` is needed only when the consumer has no manifest. `configure` is needed only for first use or after changing the Windows account or server. Do not put an API key in the manifest or package source configuration.

## Package README

The NuGet package includes a short plain-Markdown README so its package page does not depend on GitHub-specific HTML, images, or relative links. The root repository README is for the GitHub/developer view and is not embedded in the package.
