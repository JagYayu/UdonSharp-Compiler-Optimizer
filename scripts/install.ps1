<#
.SYNOPSIS
    Install or revert the UdonSharp Compiler Optimizer patch in a Unity project.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1 -Project "D:\MyVRChatWorld"

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1 -Project "D:\MyVRChatWorld" -Revert
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Project,

    [switch]$Revert,

    [switch]$Force
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$source   = Join-Path $repoRoot 'dist\Packages'

$relativeRoot = 'Packages\com.vrchat.worlds\Integrations\UdonSharp'
$targetRoot   = Join-Path $Project $relativeRoot
$packageJson  = Join-Path $Project 'Packages\com.vrchat.worlds\package.json'
$expectedVersion = '3.10.6'

$files = @(
    'Editor\Compiler\Emit\ValueTable.cs',
    'Editor\Compiler\Assembly\AssemblyModule.cs',
    'Editor\Compiler\UdonSharpIncrementalCache.cs',
    'Editor\Compiler\UdonSharpCompilerV1.cs',
    'Editor\Compiler\CompilationContext.cs',
    'Editor\UdonSharpProgramAsset.cs',
    'Editor\Editors\UdonSharpSettings.cs'
)

$legacyFiles = @(
    'Editor\Compiler\DshIncremental.cs',
    'Editor\Compiler\DshIncremental.cs.meta'
)

Write-Host ''
Write-Host 'UdonSharp Compiler Optimizer' -ForegroundColor Cyan
Write-Host "  project : $Project"
Write-Host "  mode    : $(if ($Revert) { 'revert' } else { 'install' })"
Write-Host ''

if (-not (Test-Path $targetRoot)) {
    throw "UdonSharp not found at '$targetRoot'. Is '$Project' a Unity project with the VRChat SDK installed?"
}

# --- version guard -----------------------------------------------------------
if (Test-Path $packageJson) {
    $version = (Get-Content $packageJson -Raw | ConvertFrom-Json).version
    if ($version -ne $expectedVersion) {
        $msg = "com.vrchat.worlds version is $version, this patch targets $expectedVersion."
        if ($Revert) {
            Write-Host "  ! $msg" -ForegroundColor Yellow
        }
        elseif (-not $Force) {
            throw "$msg Re-run with -Force only if you know the sources still match."
        }
        else {
            Write-Host "  ! $msg (continuing because -Force was given)" -ForegroundColor Yellow
        }
    }
}

# --- revert ------------------------------------------------------------------
if ($Revert) {
    $backupParent = Join-Path $repoRoot '.backup'
    if (-not (Test-Path $backupParent)) {
        throw "No backups found in '$backupParent'."
    }

    $backup = Get-ChildItem $backupParent -Directory | Sort-Object Name -Descending | Select-Object -First 1
    Write-Host "  restoring from: $($backup.FullName)"

    foreach ($file in $files) {
        $from = Join-Path $backup.FullName $file
        $to   = Join-Path $targetRoot $file

        if (Test-Path $from) {
            Copy-Item -LiteralPath $from -Destination $to -Force
            # Unity ignores a copied file whose timestamp is older than its last import.
            (Get-Item -LiteralPath $to).LastWriteTime = Get-Date
            Write-Host "  restored $file"
        }
        else {
            # the file was added by the patch, remove it
            if (Test-Path $to) {
                Remove-Item -LiteralPath $to -Force
                Write-Host "  removed  $file" -ForegroundColor DarkGray
            }
        }
    }

    foreach ($legacyFile in $legacyFiles) {
        $legacyPath = Join-Path $targetRoot $legacyFile
        if (Test-Path $legacyPath) {
            Remove-Item -LiteralPath $legacyPath -Force
            Write-Host "  removed  $legacyFile" -ForegroundColor DarkGray
        }
    }

    Write-Host ''
    Write-Host 'Done. Reopen Unity - the U# Optimizer settings will disappear.' -ForegroundColor Green
    return
}

# --- install -----------------------------------------------------------------
$stamp  = Get-Date -Format 'yyyyMMdd-HHmmss'
$backup = Join-Path (Join-Path $repoRoot '.backup') $stamp

foreach ($file in $files) {
    $from = Join-Path (Join-Path $source 'com.vrchat.worlds\Integrations\UdonSharp') $file
    $to   = Join-Path $targetRoot $file

    if (-not (Test-Path $from)) {
        throw "Payload file missing: $from"
    }

    if (Test-Path $to) {
        $backupFile = Join-Path $backup $file
        New-Item -ItemType Directory -Path (Split-Path -Parent $backupFile) -Force | Out-Null
        Copy-Item -LiteralPath $to -Destination $backupFile -Force
    }

    New-Item -ItemType Directory -Path (Split-Path -Parent $to) -Force | Out-Null
    Copy-Item -LiteralPath $from -Destination $to -Force
    # Unity only reimports when the patched file is newer than its last import.
    (Get-Item -LiteralPath $to).LastWriteTime = Get-Date
    Write-Host "  patched  $file"
}

foreach ($legacyFile in $legacyFiles) {
    $legacyPath = Join-Path $targetRoot $legacyFile
    if (Test-Path $legacyPath) {
        Remove-Item -LiteralPath $legacyPath -Force
        Write-Host "  removed  $legacyFile" -ForegroundColor DarkGray
    }
}

# remember where the backup is, for -Revert
New-Item -ItemType Directory -Path $backup -Force | Out-Null
Write-Host ''
Write-Host "Backup written to: $backup" -ForegroundColor DarkGray
Write-Host 'Done. Open Unity, let it recompile, then check' -ForegroundColor Green
Write-Host 'Project Settings -> Udon Sharp -> Compiler -> "Incremental compile (U# Optimizer)".' -ForegroundColor Green
