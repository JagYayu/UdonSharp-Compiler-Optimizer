<#
.SYNOPSIS
Install, verify or undo the optimizer in a closed Unity project.
Use -WhatIf before installing. Keep this distribution and its .backup directory together.
#>
[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName='Install')]
param(
    [Parameter(Mandatory=$true)][string]$Project,
    [Parameter(ParameterSetName='Revert')][switch]$Revert,
    [Parameter(ParameterSetName='Verify')][switch]$Verify
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-OptimizerDigest([string]$Path) {
    if ([IO.Directory]::Exists($Path)) { throw "Expected a file: $Path" }
    if (-not [IO.File]::Exists($Path)) { return '-' }
    if (([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Linked file is not supported: $Path"
    }
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        return [BitConverter]::ToString($hash.ComputeHash([IO.File]::ReadAllBytes($Path))).Replace('-','').ToLowerInvariant()
    } finally { $hash.Dispose() }
}

function Assert-OptimizerDigest([string]$Path, [string]$Expected) {
    if ((Get-OptimizerDigest $Path) -cne $Expected) { throw "Unexpected contents or missing file: $Path" }
}

function Write-OptimizerFile([string]$Source, [string]$Destination, [string]$Before, [string]$After) {
    if ($Before -ceq $After) { return }
    # Same-directory replacement preserves the old file if staging or replacement fails.
    $tempFile = "$Destination.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        if ($After -ne '-') {
            [IO.File]::Copy($Source, $tempFile)
            [IO.File]::SetLastWriteTimeUtc($tempFile, [DateTime]::UtcNow)
            Assert-OptimizerDigest $tempFile $After
        }
        Assert-OptimizerDigest $Destination $Before
        if ($After -eq '-') {
            # Only a recorded addition with its original patched digest may be removed.
            [IO.File]::Delete($Destination)
        } elseif ($Before -eq '-') {
            [IO.File]::Move($tempFile, $Destination)
        } else {
            [IO.File]::Replace($tempFile, $Destination, [NullString]::Value)
        }
        Assert-OptimizerDigest $Destination $After
    } finally {
        if ([IO.File]::Exists($tempFile)) { [IO.File]::Delete($tempFile) }
    }
}

function Restore-OptimizerFiles($Records, [string]$Backup, [bool]$Interrupted) {
    # Validate the entire transaction before the first write, including every backup.
    foreach ($record in $Records) {
        $saved = Join-Path $Backup $record.path
        Assert-OptimizerDigest $saved $record.before
        $dest = Join-Path $target $record.path
        $actual = Get-OptimizerDigest $dest
        if ($actual -cne $record.after -and (-not $Interrupted -or $actual -cne $record.before)) {
            throw "Local edit or missing installed file. Preserve it before recovering: $dest"
        }
    }
    if (-not $PSCmdlet.ShouldProcess($projectRoot,'Restore verified pre-install files')) { return }
    $undoing = Join-Path $Backup 'restoring'
    [IO.File]::WriteAllText($undoing,'restoring')
    for ($i=$Records.Count-1; $i -ge 0; $i--) {
        $record = $Records[$i]
        $dest = Join-Path $target $record.path
        if ((Get-OptimizerDigest $dest) -cne $record.before) {
            Write-OptimizerFile (Join-Path $Backup $record.path) $dest $record.after $record.before
        }
    }
    foreach ($record in $Records) {
        Assert-OptimizerDigest (Join-Path $target $record.path) $record.before
    }
    [IO.File]::Delete($pointer)
    Write-Host "Restored the pre-install state. Retained snapshot: $Backup"
}

$repo = Split-Path -Parent $PSScriptRoot
$projectRoot = (Get-Item -LiteralPath $Project -Force).FullName.TrimEnd('\','/')
$package = Join-Path $projectRoot 'Packages/com.vrchat.worlds'
$editor = 'Integrations/UdonSharp/Editor'
$target = Join-Path $package $editor
$source = Join-Path $repo "dist/Packages/com.vrchat.worlds/$editor"
$config = Get-Content -LiteralPath (Join-Path $package 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$payload = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'payload.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($config.name -cne 'com.vrchat.worlds' -or $config.version -cne '3.10.6' -or $payload.version -cne '3.10.6') {
    throw 'Expected com.vrchat.worlds 3.10.6. Restore the matching SDK before continuing.'
}
$paths = @(
    'Compiler/Assembly/AssemblyModule.cs',
    'Compiler/CompilationContext.cs',
    'Compiler/Emit/Value.cs',
    'Compiler/Emit/ValueTable.cs',
    'Compiler/UdonSharpCompilerV1.cs',
    'Compiler/UdonSharpIncrementalCache.cs',
    'Editors/UdonSharpSettings.cs',
    'UdonSharpProgramAsset.cs'
)
$meta = 'Compiler/UdonSharpIncrementalCache.cs.meta'
if ($payload.files.Count -ne $paths.Count) { throw 'Incomplete payload manifest.' }
for ($i=0; $i -lt $paths.Count; $i++) {
    $file = $payload.files[$i]
    if ($file.path -cne $paths[$i] -or $file.patched -cnotmatch '^[a-f0-9]{64}$' -or
        $file.v11 -cnotmatch '^[a-f0-9]{64}$' -or
        ($file.path -cne 'Compiler/UdonSharpIncrementalCache.cs' -and $file.stock -cnotmatch '^[a-f0-9]{64}$') -or
        ($file.path -ceq 'Compiler/UdonSharpIncrementalCache.cs' -and $null -ne $file.stock)) { throw 'Invalid payload manifest.' }
    $parent = [IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName((Join-Path $target $file.path)))
    while ($parent -and $parent.FullName -ne $projectRoot) {
        if (-not $parent.Exists -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Missing or linked SDK directory: $parent"
        }
        $parent = $parent.Parent
    }
    if (-not $parent) { throw 'SDK files must be inside the project.' }
    if (-not $Revert) { Assert-OptimizerDigest (Join-Path $source $file.path) $file.patched }
}
foreach ($old in @('Compiler/DshIncremental.cs','Compiler/DshIncremental.cs.meta')) {
    if ((Get-OptimizerDigest (Join-Path $target $old)) -ne '-') {
        throw "Legacy optimizer files found. Preserve and migrate them separately: $old"
    }
}

$sha = [Security.Cryptography.SHA256]::Create()
try {
    $bytes = [Text.Encoding]::UTF8.GetBytes($projectRoot.ToUpperInvariant())
    $key = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','').ToLowerInvariant()
} finally { $sha.Dispose() }
$homeDir = Join-Path $repo ".backup/projects/$key"
$pointer = Join-Path $homeDir 'active.txt'

# Serialize installers across different copies of the distribution for the same project.
$mutex = [Threading.Mutex]::new($false, "USharpOptimizer_$key")
$owned = $false
try {
    try { $owned = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned = $true }
    if (-not $owned) { throw 'Another installation is using this project.' }
    if ([IO.File]::Exists($pointer)) {
        $token = [IO.File]::ReadAllText($pointer)
        if ($token -cnotmatch '^([a-f0-9]{32}) ([a-f0-9]{64})$') { throw 'Invalid transaction reference.' }
        $backup = Join-Path $homeDir $Matches[1]
        $manifest = Join-Path $backup 'manifest.json'
        Assert-OptimizerDigest $manifest $Matches[2]
        $state = Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($state.project -ne $projectRoot -or $state.package -cne $config.name -or
            $state.version -cne $config.version -or $state.schema -ne 1 -or
            $state.files.Count -ne ($paths.Count + 1) -or $state.origin -cnotin @('stock','v11')) {
            throw 'Transaction does not match this project or SDK.'
        }
        for ($i=0; $i -lt $paths.Count; $i++) {
            $record = $state.files[$i]
            $file = $payload.files[$i]
            $original = if ($state.origin -eq 'v11') { $file.v11 } elseif ($file.stock) { $file.stock } else { '-' }
            if ($record.path -cne $file.path -or $record.before -cne $original -or $record.after -cne $file.patched) {
                throw 'Snapshot belongs to a different optimizer build. Use the installer that created it.'
            }
        }
        $metaRecord = $state.files[$paths.Count]
        if ($metaRecord.path -cne $meta -or $metaRecord.after -cnotmatch '^[a-f0-9]{64}$' -or
            ($metaRecord.before -ne '-' -and $metaRecord.before -cne $metaRecord.after)) {
            throw 'Invalid metadata record.'
        }
        $interrupted = -not [IO.File]::Exists((Join-Path $backup 'installed')) -or
            [IO.File]::Exists((Join-Path $backup 'restoring'))
        if ($Revert) {
            Restore-OptimizerFiles $state.files $backup $interrupted
            return
        }
        if ($interrupted) { throw 'Interrupted transaction. Run -Revert to recover before installing.' }
        foreach ($record in $state.files) {
            Assert-OptimizerDigest (Join-Path $backup $record.path) $record.before
            Assert-OptimizerDigest (Join-Path $target $record.path) $record.after
        }
        Write-Host "Verified installation. Original snapshot: $backup"
        return
    }

    if ($Revert -or $Verify) { throw 'No managed installation for this project in this distribution.' }
    $stock = $true
    $v11 = $true
    $records = @()
    foreach ($file in $payload.files) {
        $original = Get-OptimizerDigest (Join-Path $target $file.path)
        $stockDigest = if ($file.stock) { $file.stock } else { '-' }
        if ($original -cne $stockDigest) { $stock = $false }
        if ($original -cne $file.v11) { $v11 = $false }
        $records += [pscustomobject]@{path=$file.path; before=$original; after=$file.patched}
    }
    if (-not $stock -and -not $v11) {
        throw 'Expected pristine SDK sources or a complete v1.1 installation. No local edits will be overwritten.'
    }
    $origin = if ($stock) { 'stock' } else { 'v11' }
    $metaBefore = Get-OptimizerDigest (Join-Path $target $meta)
    if (-not $PSCmdlet.ShouldProcess($projectRoot, "Install optimizer over $origin")) { return }

    $id = [guid]::NewGuid().ToString('N')
    $backup = Join-Path $homeDir $id
    [void][IO.Directory]::CreateDirectory($backup)
    $newMeta = Join-Path $backup 'generated.meta'
    $metaAfter = $metaBefore
    if ($metaBefore -eq '-') {
        $guid = [guid]::NewGuid().ToString('N')
        $contents = @(
            'fileFormatVersion: 2', "guid: $guid", 'MonoImporter:', '  externalObjects: {}',
            '  serializedVersion: 2', '  defaultReferences: []', '  executionOrder: 0',
            '  icon: {instanceID: 0}', '  userData: ', '  assetBundleName: ', '  assetBundleVariant: '
        )
        [IO.File]::WriteAllLines($newMeta, $contents, [Text.UTF8Encoding]::new($false))
        $metaAfter = Get-OptimizerDigest $newMeta
    }
    $records += [pscustomobject]@{path=$meta; before=$metaBefore; after=$metaAfter}
    foreach ($record in $records) {
        $saved = Join-Path $backup $record.path
        if ($record.before -ne '-') {
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($saved))
            [IO.File]::Copy((Join-Path $target $record.path), $saved)
        }
        Assert-OptimizerDigest $saved $record.before
    }
    $state = [ordered]@{schema=1; project=$projectRoot; package=$config.name; version=$config.version; origin=$origin; files=$records}
    $manifest = Join-Path $backup 'manifest.json'
    [IO.File]::WriteAllText($manifest, ($state | ConvertTo-Json -Depth 5))
    $next = Join-Path $backup 'ready'
    [IO.File]::WriteAllText($next, "$id $(Get-OptimizerDigest $manifest)")
    [IO.File]::Move($next, $pointer)
    try {
        foreach ($record in $records) {
            $from = if ($record.path -eq $meta) { $newMeta } else { Join-Path $source $record.path }
            Write-OptimizerFile $from (Join-Path $target $record.path) $record.before $record.after
        }
        foreach ($record in $records) {
            Assert-OptimizerDigest (Join-Path $target $record.path) $record.after
        }
        [IO.File]::WriteAllText((Join-Path $backup 'installed'),'verified')
    } catch {
        $failure = $_
        Restore-OptimizerFiles $records $backup $true
        throw $failure
    }
    Write-Host "Installed and verified. Keep this snapshot for -Revert: $backup"
} finally {
    if ($owned) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
