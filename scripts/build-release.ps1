[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Push-Location $repoRoot
try {
    $project = 'src/SealForge.Cli/SealForge.Cli.csproj'
    $version = $Version
    $toolOutput = 'artifacts/tool'
    $winOutput = 'artifacts/win-x64'

    if (Test-Path $toolOutput) { Remove-Item -Recurse -Force $toolOutput }
    if (Test-Path $winOutput) { Remove-Item -Recurse -Force $winOutput }

    dotnet pack $project -c Release "-p:Version=$version" -o $toolOutput
    if ($LASTEXITCODE -ne 0) { throw 'Tool paketi üretilemedi.' }

    dotnet publish $project -c Release -r win-x64 --self-contained true "-p:Version=$version" -p:PackAsTool=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded -o $winOutput
    if ($LASTEXITCODE -ne 0) { throw 'Windows EXE üretilemedi.' }
}
finally {
    Pop-Location
}
