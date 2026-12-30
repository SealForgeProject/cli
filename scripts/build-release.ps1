[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Push-Location $repoRoot
try {
    $project = 'src/SealForge.Cli/SealForge.Cli.csproj'
    $props = [xml](Get-Content -LiteralPath (Join-Path $repoRoot 'Directory.Build.props') -Raw)
    $prefixValue = $props.Project.PropertyGroup | ForEach-Object { $_.VersionPrefix } | Where-Object { $_ } | Select-Object -First 1
    $suffixValue = $props.Project.PropertyGroup | ForEach-Object { $_.VersionSuffix } | Where-Object { $_ } | Select-Object -First 1
    $prefix = if ($null -eq $prefixValue) { '' } else { ([string]$prefixValue).Trim() }
    $suffix = if ($null -eq $suffixValue) { '' } else { ([string]$suffixValue).Trim() }
    if ([string]::IsNullOrWhiteSpace($prefix)) { throw 'Directory.Build.props must define VersionPrefix.' }
    $version = if ([string]::IsNullOrWhiteSpace($suffix)) { $prefix } else { "$prefix-$suffix" }
    $artifactsRoot = 'artifacts'
    $toolOutput = "$artifactsRoot/tool"
    $targets = @(
        @{ Rid = 'win-x64';     File = 'sealforge.exe' },
        @{ Rid = 'linux-x64';   File = 'sealforge' },
        @{ Rid = 'linux-arm64'; File = 'sealforge' },
        @{ Rid = 'osx-arm64';   File = 'sealforge' }
    )

    if (Test-Path $artifactsRoot) { Remove-Item -Recurse -Force $artifactsRoot }

    dotnet pack $project -c Release -o $toolOutput
    if ($LASTEXITCODE -ne 0) { throw 'Tool paketi üretilemedi.' }

    foreach ($target in $targets) {
        $output = "$artifactsRoot/$($target.Rid)"
        dotnet publish $project -c Release -r $target.Rid --self-contained true -p:PackAsTool=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded -o $output
        if ($LASTEXITCODE -ne 0) { throw "Standalone binary build failed for $($target.Rid)." }
        if (-not (Test-Path "$output/$($target.File)")) { throw "Standalone binary output missing for $($target.Rid)." }
    }

    $entries = @("tool/sealforge.$version.nupkg")
    foreach ($target in $targets) { $entries += "$($target.Rid)/$($target.File)" }
    $lines = foreach ($entry in $entries) {
        $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath "$artifactsRoot/$entry").Hash.ToLowerInvariant()
        "$hash  $entry"
    }
    [System.IO.File]::WriteAllText(
        (Join-Path $repoRoot "$artifactsRoot/SHA256SUMS.txt"),
        (($lines -join "`n") + "`n"))
}
finally {
    Pop-Location
}
