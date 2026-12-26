param(
    [Parameter(Mandatory = $true)][string]$SourceDir,
    [Parameter(Mandatory = $true)][string]$OutFile
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

if (-not (Test-Path -LiteralPath $SourceDir -PathType Container)) {
    throw "Source directory not found: $SourceDir"
}
if (-not $OutFile.EndsWith('.vsto.zip', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'Output file must end with .vsto.zip'
}

$source = (Resolve-Path -LiteralPath $SourceDir).Path.TrimEnd(
    [char[]]@([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar))
$outPath = [System.IO.Path]::GetFullPath($OutFile)
$sourcePrefix = $source + [System.IO.Path]::DirectorySeparatorChar
if ($outPath.StartsWith($sourcePrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'Output file must be outside SourceDir'
}

$files = @(Get-ChildItem -LiteralPath $source -Recurse -File)
if ($files.Count -eq 0) {
    throw "Source directory has no files: $source"
}
$outDir = [System.IO.Path]::GetDirectoryName($outPath)
if ($outDir -and -not (Test-Path -LiteralPath $outDir)) {
    [System.IO.Directory]::CreateDirectory($outDir) | Out-Null
}
if (Test-Path -LiteralPath $outPath) {
    Remove-Item -LiteralPath $outPath -Force
}

$zip = [System.IO.Compression.ZipFile]::Open($outPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($source.Length + 1).Replace('\', '/')
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, $file.FullName, $relative, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally {
    $zip.Dispose()
}

Write-Output ("wrote {0} ({1} bytes, {2} files, forward-slash entry names)" -f $outPath, (Get-Item -LiteralPath $outPath).Length, $files.Count)
