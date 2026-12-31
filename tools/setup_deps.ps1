<#
.SYNOPSIS
    Restore or verify VocalTrace Windows build dependencies and optional DirectML/runtime assets.
.DESCRIPTION
    Windows PowerShell 5.1 compatible.
    Default mode downloads NAudio 1.10.0 and NVorbis 0.10.5 from NuGet to the project root
    and verifies SHA-256 hashes.
    Use -Verify to audit local files without downloading or modifying anything.
    Use -IncludeDirectML to also fetch DirectML GPU DLLs into engine\dml\.
#>
[CmdletBinding()]
param(
    [switch]$Verify,
    [switch]$IncludeDirectML,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

$CompileDeps = @(
    @{
        Name    = 'NAudio.dll'
        RelPath = 'NAudio.dll'
        PkgId   = 'NAudio'
        Version = '1.10.0'
        Entry   = 'lib/net35/NAudio.dll'
        Sha256  = 'BC4BACC3B8B28D898F1671B79F216CCA439F95EB60CD32D3E3ECAFBECAC42780'
    },
    @{
        Name    = 'NVorbis.dll'
        RelPath = 'NVorbis.dll'
        PkgId   = 'NVorbis'
        Version = '0.10.5'
        Entry   = 'lib/net45/NVorbis.dll'
        Sha256  = '2C6C2281C29344679C97DF33A283897AB60C6A676C858D7C675209195315E982'
    }
)

$DirectMLDeps = @(
    @{
        Name        = 'DirectML ONNX Runtime (1.24.4)'
        RelPath     = 'engine\dml\onnxruntime.dll'
        PkgId       = 'Microsoft.ML.OnnxRuntime.DirectML'
        Version     = '1.24.4'
        EntrySuffix = 'win-x64/native/onnxruntime.dll'
        Sha256      = 'E7EEDEC6A6F26DC39DC948276A75EF6D2BEE3FFF944D874CEED0BBD3B97BFF40'
    },
    @{
        Name        = 'DirectML (1.15.4)'
        RelPath     = 'engine\dml\DirectML.dll'
        PkgId       = 'Microsoft.AI.DirectML'
        Version     = '1.15.4'
        EntrySuffix = 'x64-win/DirectML.dll'
        Sha256      = '9C9E6D822561C6C41B90E6994B3E8857CF1D66DBFB1E0C4C799C7C89B4E92DA1'
    }
)

$RuntimeAudit = @(
    @{ RelPath = 'engine\onnxruntime.dll'; Sha256 = '9AB1E925C610B42410B1EBACC61306436282522221BF3B3C6EA5950D000D44BE'; Group = 'core-engine' },
    @{ RelPath = 'engine\dml\onnxruntime.dll'; Sha256 = 'E7EEDEC6A6F26DC39DC948276A75EF6D2BEE3FFF944D874CEED0BBD3B97BFF40'; Group = 'core-engine' },
    @{ RelPath = 'engine\dml\DirectML.dll'; Sha256 = '9C9E6D822561C6C41B90E6994B3E8857CF1D66DBFB1E0C4C799C7C89B4E92DA1'; Group = 'core-engine' },
    @{ RelPath = 'engine\flac.exe'; Sha256 = 'FF23D9CBC11D18C02F262C3EE455830EA13FBE8D9876249F0BDF101E3AD66709'; Group = 'core-engine' },
    @{ RelPath = 'engine\libFLAC.dll'; Sha256 = 'F93499172875FC2C0DF80B57086F32E3F39E835283952EE2A59A3D4FFB097644'; Group = 'core-engine' },
    @{ RelPath = 'engine\mac.exe'; Sha256 = '810A4BD2F2DDD511705EB49D45BE7D8B9D81863243069213F34D6D48CCAD01D8'; Group = 'core-engine' },
    @{ RelPath = 'engine\sherpa-onnx-offline-source-separation.exe'; Sha256 = 'CA48C6231C13C49CD411901D0EFADF4A874E8DC397CA2788E5780362EF9B8629'; Group = 'optional-fallback' },
    @{ RelPath = 'engine\onnxruntime_providers_shared.dll'; Sha256 = '3EF52275F70976FD0AC83F6A4E516CAD045622851D5D4CE692F0926333CC8062'; Group = 'optional-fallback' },
    @{ RelPath = 'models\Kim_Vocal_2.onnx'; Sha256 = 'CE74EF3B6A6024CE44211A07BE9CF8BC6D87728CC852A68AB34EB8E58CDE9C8B'; Group = 'core-model' },
    @{ RelPath = 'models\rmvpe_int8_static.onnx'; Sha256 = 'C0279E7FF13A255A1442FA0234913AE9B4ED70FB71C7ADEB7D16EAE7225D5FDB'; Group = 'core-model' },
    @{ RelPath = 'models\swift-f0.onnx'; Sha256 = '6385E8C2EBC3872E82C9FF5946228DE44CD3BE77A750EA53698B7DBFE94B0A22'; Group = 'core-model' },
    @{ RelPath = 'models\sense-voice\model.int8.onnx'; Sha256 = 'C71F0CE00BEC95B07744E116345E33D8CBBE08CEF896382CF907BF4B51A2CD51'; Group = 'core-model' },
    @{ RelPath = 'models\sense-voice\tokens.txt'; Sha256 = 'F449EB28DC567533D7FA59BE34E2ABCA8784F771850C78A47FB731A31429A1DC'; Group = 'core-model' },
    @{ RelPath = 'models\crepe-tiny.onnx'; Sha256 = '197C3615038022B99430995E191BA539AFD5361F013D2F4D3590348F443C4666'; Group = 'optional-fallback' },
    @{ RelPath = 'models\vocals.fp16.onnx'; Sha256 = '24CEF84AEDCD1FE87C0B743EF3370AD34DC1FABF6C9014D6128A75A538C7B668'; Group = 'optional-fallback' },
    @{ RelPath = 'models\accompaniment.fp16.onnx'; Sha256 = 'D14CEA55793CC531A5875F5F4DA08207D1C5AB9292E8E0099A104EECB014FCC0'; Group = 'optional-fallback' }
)

function Get-FileSha256([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToUpperInvariant()
}

function Restore-NuGetDll($Item) {
    $dest = Join-Path $Root $Item.RelPath
    if ((Test-Path -LiteralPath $dest) -and (-not $Force)) {
        $cur = Get-FileSha256 $dest
        if ($cur -eq $Item.Sha256) {
            Write-Output "[OK]      $($Item.RelPath) (already present, SHA-256 verified)"
            return
        }
        Write-Warning "Hash mismatch for existing $($Item.RelPath) ($cur); re-downloading."
    }

    $url = "https://www.nuget.org/api/v2/package/$($Item.PkgId)/$($Item.Version)"
    $tempZip = Join-Path ([IO.Path]::GetTempPath()) ("vt-" + $Item.PkgId + "-" + [guid]::NewGuid().ToString('N') + ".nupkg")
    try {
        Write-Output "[FETCH]   $($Item.PkgId) $($Item.Version) -> $($Item.RelPath)"
        Invoke-WebRequest -Uri $url -OutFile $tempZip -UseBasicParsing
        $zip = [IO.Compression.ZipFile]::OpenRead($tempZip)
        try {
            $entry = $null
            if ($Item.ContainsKey('Entry')) {
                $entry = $zip.GetEntry($Item.Entry)
            } else {
                foreach ($e in $zip.Entries) {
                    $norm = $e.FullName.Replace('\', '/')
                    if ($norm.EndsWith($Item.EntrySuffix, [StringComparison]::OrdinalIgnoreCase)) {
                        $entry = $e
                        break
                    }
                }
            }
            if ($null -eq $entry) {
                throw "Expected entry not found in package $($Item.PkgId) $($Item.Version)."
            }
            $destDir = Split-Path -Parent $dest
            if (-not (Test-Path -LiteralPath $destDir)) {
                New-Item -ItemType Directory -Path $destDir -Force | Out-Null
            }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dest, $true)
        } finally {
            $zip.Dispose()
        }
        $actual = Get-FileSha256 $dest
        if ($actual -ne $Item.Sha256) {
            Remove-Item -LiteralPath $dest -Force -ErrorAction SilentlyContinue
            throw "SHA-256 mismatch for $($Item.RelPath): expected $($Item.Sha256), got $actual"
        }
        Write-Output "[VERIFIED] $($Item.RelPath)"
    } finally {
        if (Test-Path -LiteralPath $tempZip) {
            Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue
        }
    }
}

if ($Verify) {
    $compileOk = $true
    $mismatch = $false

    Write-Output '=== Compile Dependencies ==='
    foreach ($item in $CompileDeps) {
        $p = Join-Path $Root $item.RelPath
        if (-not (Test-Path -LiteralPath $p)) {
            Write-Output "[MISSING] $($item.RelPath)"
            $compileOk = $false
        } else {
            $h = Get-FileSha256 $p
            if ($h -eq $item.Sha256) {
                Write-Output "[OK]      $($item.RelPath)"
            } else {
                Write-Output "[MISMATCH] $($item.RelPath) (got $h)"
                $compileOk = $false
                $mismatch = $true
            }
        }
    }

    Write-Output '=== Runtime Engines & Models ==='
    $missingCore = 0
    foreach ($item in $RuntimeAudit) {
        $p = Join-Path $Root $item.RelPath
        if (-not (Test-Path -LiteralPath $p)) {
            $tag = if ($item.Group -eq 'optional-fallback') { '[ABSENT]' } else { '[MISSING]' }
            if ($item.Group -ne 'optional-fallback') { $missingCore++ }
            Write-Output "$tag $($item.RelPath) ($($item.Group))"
        } else {
            $h = Get-FileSha256 $p
            if ($h -eq $item.Sha256) {
                Write-Output "[OK]      $($item.RelPath) ($($item.Group))"
            } else {
                Write-Output "[MISMATCH] $($item.RelPath) (got $h)"
                $mismatch = $true
            }
        }
    }

    if (-not $compileOk) {
        Write-Error 'One or more compile dependencies (NAudio.dll / NVorbis.dll) are missing or invalid. Run tools\setup_deps.ps1 without -Verify.'
        exit 1
    }
    if ($mismatch) {
        Write-Error 'One or more present runtime/model files failed SHA-256 verification.'
        exit 1
    }
    if ($missingCore -gt 0) {
        Write-Output "INFO: Compile deps verified. $missingCore core runtime/model file(s) not present (see engine\README.md and models\README.md)."
    } else {
        Write-Output 'PASS: All compile dependencies, core engines, models, and present optional files match expected SHA-256 hashes.'
    }
    exit 0
}

foreach ($item in $CompileDeps) {
    Restore-NuGetDll $item
}
if ($IncludeDirectML) {
    foreach ($item in $DirectMLDeps) {
        Restore-NuGetDll $item
    }
}
Write-Output 'Done.'
