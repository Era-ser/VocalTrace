<#
.SYNOPSIS
    Package a portable Windows x64 VocalTrace release archive for GitHub Releases.
.DESCRIPTION
    Windows PowerShell 5.1 compatible.
    Stages VocalTrace.exe, managed DLLs, docs, licenses, core engine runtime, and core ONNX models
    into dist\VocalTrace-v<Version>-win-x64.zip.
    Use -DryRun to preview included files and total uncompressed size without creating the archive.
#>
[CmdletBinding()]
param(
    [string]$Version = '2.3.0',
    [switch]$IncludeLegacyFallbacks,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

$CoreFiles = @(
    'VocalTrace.exe',
    'NAudio.dll',
    'NVorbis.dll',
    'README.md',
    'LICENSE',
    'docs\USAGE.md',
    'engine\onnxruntime.dll',
    'engine\dml\onnxruntime.dll',
    'engine\dml\DirectML.dll',
    'engine\flac.exe',
    'engine\libFLAC.dll',
    'engine\mac.exe',
    'models\Kim_Vocal_2.onnx',
    'models\rmvpe_int8_static.onnx',
    'models\swift-f0.onnx',
    'models\sense-voice\model.int8.onnx',
    'models\sense-voice\tokens.txt',
    'models\sense-voice\LICENSE',
    'models\sense-voice\README.md'
)

$LegacyFiles = @(
    'engine\sherpa-onnx-offline-source-separation.exe',
    'engine\onnxruntime_providers_shared.dll',
    'models\crepe-tiny.onnx',
    'models\vocals.fp16.onnx',
    'models\accompaniment.fp16.onnx'
)

$Files = New-Object 'System.Collections.Generic.List[string]'
foreach ($rel in $CoreFiles) { $Files.Add($rel) }
if ($IncludeLegacyFallbacks) {
    foreach ($rel in $LegacyFiles) { $Files.Add($rel) }
}

$licDir = Join-Path $Root 'licenses'
if (Test-Path -LiteralPath $licDir) {
    Get-ChildItem -LiteralPath $licDir -File | Sort-Object Name | ForEach-Object {
        $Files.Add('licenses\' + $_.Name)
    }
}

$missing = @()
$entries = @()
[long]$totalBytes = 0
foreach ($rel in $Files) {
    $full = Join-Path $Root $rel
    if (-not (Test-Path -LiteralPath $full)) {
        $missing += $rel
    } else {
        $fi = Get-Item -LiteralPath $full
        $totalBytes += $fi.Length
        $entries += [pscustomobject]@{
            RelPath = $rel
            Full    = $full
            Bytes   = $fi.Length
        }
    }
}

if ($missing.Count -gt 0) {
    Write-Error ("Missing required release file(s):`n  " + ($missing -join "`n  "))
    exit 1
}

$totalMB = [math]::Round($totalBytes / 1MB, 2)
$outDir = Join-Path $Root 'dist'
$zipName = "VocalTrace-v$Version-win-x64.zip"
$zipPath = Join-Path $outDir $zipName
$prefix = "VocalTrace-v$Version-win-x64"

if ($DryRun) {
    Write-Output "=== DRY RUN: $zipName ==="
    foreach ($e in $entries) {
        $mb = [math]::Round($e.Bytes / 1MB, 2)
        "{0,8:N2} MB  {1}" -f $mb, $e.RelPath
    }
    Write-Output "-----------------------------------------"
    Write-Output ("Files: {0} | Total uncompressed: {1:N2} MB" -f $entries.Count, $totalMB)
    exit 0
}

if (-not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

Write-Output "Packing $($entries.Count) files ($totalMB MB uncompressed) -> $zipPath"
$zip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($e in $entries) {
        $entryName = ($prefix + '/' + $e.RelPath.Replace('\', '/'))
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip,
            $e.Full,
            $entryName,
            [IO.Compression.CompressionLevel]::Optimal
        ) | Out-Null
    }
} finally {
    $zip.Dispose()
}

$zipMB = [math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 2)
Write-Output "Created $zipPath ($zipMB MB)"
