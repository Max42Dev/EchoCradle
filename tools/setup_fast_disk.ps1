<#
.SYNOPSIS
    Run once after each start of the rented PC: puts the AI models on its empty local SSD.

.DESCRIPTION
    Finds the spare disk, formats it if it is blank, copies the model files and the visual
    workers from %LOCALAPPDATA%\EchoCradle to it, and then writes
    %LOCALAPPDATA%\EchoCradle\fast-disk.json, which makes the orchestrator use the copy
    (orchestrator/orchestrator/paths.py). C: stays the master copy: the local SSD is wiped
    whenever the PC is stopped, and the orchestrator then falls back to C: by itself.

    Only a disk that Windows sees as blank is ever formatted. A second disk that already has
    an NTFS volume is used as it is. Running it again only copies what changed.

        powershell -ExecutionPolicy Bypass -File tools\setup_fast_disk.ps1

.PARAMETER DiskNumber
    The disk to use (see Get-Disk) when there is more than one spare disk.

.PARAMETER DryRun
    Only show what would be done.
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [int]$DiskNumber = -1,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$source = if ($env:ECHOCRADLE_HOME) { $env:ECHOCRADLE_HOME } else { Join-Path $env:LOCALAPPDATA 'EchoCradle' }
$source = [IO.Path]::GetFullPath($source).TrimEnd('\')
$pointer = Join-Path $source 'fast-disk.json'
$clock = [Diagnostics.Stopwatch]::StartNew()

function Write-Step([string]$Text) { Write-Host ("[{0,4:N0} s] {1}" -f $clock.Elapsed.TotalSeconds, $Text) }

function Test-Blank([int]$Number) {
    # A file system without a partition table also shows up as RAW, so look at the first MiB.
    # New disks read as zeros; erased cloud SSDs (their encryption key was thrown away) read as
    # 16 KB of zeros and then random bytes. Real data has headers and half-empty blocks.
    $stream = New-Object IO.FileStream("\\.\PhysicalDrive$Number", 'Open', 'Read', 'ReadWrite')
    try {
        $buffer = New-Object byte[] 1MB
        if ($stream.Read($buffer, 0, $buffer.Length) -ne $buffer.Length) { return $false }
    } finally { $stream.Dispose() }
    for ($block = 0; $block -lt $buffer.Length; $block += 4096) {
        $zeros = 0
        for ($i = $block; $i -lt $block + 4096; $i++) { if ($buffer[$i] -eq 0) { $zeros++ } }
        $noise = $block -ge 16KB -and $zeros -lt 64  # Random bytes: 16 zeros on average.
        if ($zeros -ne 4096 -and -not $noise) { return $false }
    }
    return $true
}

function Get-DiskVolume([int]$Number) {
    # The largest NTFS volume with a drive letter on this disk, if any.
    Get-Partition -DiskNumber $Number -ErrorAction SilentlyContinue |
        Where-Object { [int]$_.DriveLetter -ne 0 } | Get-Volume |
        Where-Object { $_.FileSystem -eq 'NTFS' } | Sort-Object Size -Descending | Select-Object -First 1
}

function Copy-Folder([string]$From, [string]$To, [string[]]$Extra = @()) {
    # /XO keeps newer files of an earlier run; /XJD because junctions are made again below.
    $output = robocopy $From $To /E /XO /SL /XJD /COPY:DAT /DCOPY:DAT /MT:16 /R:1 /W:1 /NP /NFL /NDL /NJH @Extra
    if ($LASTEXITCODE -ge 8) {
        $output | Where-Object { $_ } | Select-Object -Last 15 | Write-Host
        throw "Copying $From failed (robocopy $LASTEXITCODE). Is the game or the orchestrator running?"
    }
}

if (-not (Test-Path "$source\models")) { throw "No model files in $source\models" }

# --- 1. Choose the disk ----------------------------------------------------------------
$sourceDisk = (Get-Partition -DriveLetter $source[0]).DiskNumber
$spare = @(Get-Disk | Where-Object {
    -not $_.IsBoot -and -not $_.IsSystem -and $_.Number -ne $sourceDisk -and $_.BusType -ne 'USB' })
if ($DiskNumber -ge 0) { $spare = @($spare | Where-Object Number -eq $DiskNumber) }
if ($spare.Count -eq 0) { throw 'No spare disk found. The orchestrator keeps using C:.' }
if ($spare.Count -gt 1) {
    $spare | Format-Table Number, FriendlyName, PartitionStyle, Size | Out-String | Write-Host
    throw 'More than one spare disk: choose one with -DiskNumber.'
}
$disk = $spare[0]
$name = "disk $($disk.Number) ($($disk.FriendlyName.Trim()), $([int]($disk.Size / 1GB)) GB)"

$folders = @('models', 'visual-workers') | Where-Object { Test-Path "$source\$_" }
$bytes = 0
foreach ($folder in $folders) {
    # robocopy /L only lists: much faster than Get-ChildItem for 50,000 files.
    $listed = robocopy "$source\$folder" "$env:TEMP\echocradle-none" /E /L /XJD /BYTES /NFL /NDL /NJH /R:0
    $total = $listed | Select-String '^\s*Bytes\s*:\s*(\d+)'
    if (-not $total) { throw "Could not measure $source\$folder" }
    $bytes += [long]$total.Matches[0].Groups[1].Value
}
$needed = $bytes + 5GB

# --- 2. Format it if it is blank -------------------------------------------------------
if ($disk.PartitionStyle -eq 'RAW') {
    if (-not (Test-Blank $disk.Number)) { throw "$name has no partitions but is not blank. Not formatting it." }
    if ($disk.Size -lt $needed) { throw "$name is too small for $([int]($bytes / 1GB)) GB." }
    Write-Step "Formatting blank $name"
    if ($DryRun) { Write-Step "Dry run: would copy $([int]($bytes / 1GB)) GB"; return }
    if ($disk.IsOffline) { Set-Disk -Number $disk.Number -IsOffline $false }
    if ($disk.IsReadOnly) { Set-Disk -Number $disk.Number -IsReadOnly $false }
    Initialize-Disk -Number $disk.Number -PartitionStyle GPT
    $volume = New-Partition -DiskNumber $disk.Number -UseMaximumSize -AssignDriveLetter |
        Format-Volume -FileSystem NTFS -NewFileSystemLabel 'EchoCradle' -Confirm:$false
} else {
    $volume = Get-DiskVolume $disk.Number
    if (-not $volume) { throw "$name holds partitions but no NTFS volume with a letter. Not touching it." }
    Write-Step "Using existing volume $($volume.DriveLetter): on $name"
    if ($DryRun) { Write-Step "Dry run: would copy up to $([int]($bytes / 1GB)) GB"; return }
}
$target = "$($volume.DriveLetter):\EchoCradle"
if (-not (Test-Path "$target\models") -and (Get-Volume -DriveLetter $volume.DriveLetter).SizeRemaining -lt $needed) {
    throw "Not enough free space on $($volume.DriveLetter):"
}

# --- 3. Copy ---------------------------------------------------------------------------
# Without the pointer the orchestrator uses C:, so an interrupted copy is never used.
Remove-Item $pointer -Force -ErrorAction SilentlyContinue
foreach ($folder in $folders) {
    Write-Step "Copying $folder to $target ($([int]($bytes / 1GB)) GB in all)"
    Copy-Folder "$source\$folder" "$target\$folder"
}
# The store's records (what is installed and verified), without its lock files.
if (Test-Path "$source\.models.storage") {
    Copy-Folder "$source\.models.storage" "$target\.models.storage" @('/XF', 'owner-*', 'coordination.lock', '*.tmp')
}
# Folder junctions point into the store: make them again, pointing into the copy.
if (Test-Path "$source\visual-workers\src") {
    Get-ChildItem "$source\visual-workers\src" -Directory | Get-ChildItem -Directory -Attributes ReparsePoint |
        ForEach-Object {
            $link = $target + $_.FullName.Substring($source.Length)
            $goal = [string]@($_.Target)[0]
            if ($goal.StartsWith("$source\", 'OrdinalIgnoreCase')) { $goal = $target + $goal.Substring($source.Length) }
            if (-not (Test-Path $link)) { New-Item -ItemType Junction -Path $link -Target $goal | Out-Null }
        }
}
# The worker deployment names absolute paths: the copy gets its own.
$utf8 = New-Object Text.UTF8Encoding($false)
if (Test-Path "$source\visual.json") {
    $text = [IO.File]::ReadAllText("$source\visual.json")
    $text = [regex]::Replace($text, [regex]::Escape($source.Replace('\', '/')) + '(?=/)', $target.Replace('\', '/'), 'IgnoreCase')
    [IO.File]::WriteAllText("$target\visual.json", $text, $utf8)
}

# --- 4. Check, then switch the orchestrator over ---------------------------------------
foreach ($folder in $folders) {
    $missing = robocopy "$source\$folder" "$target\$folder" /E /L /XO /XJD /SL /NJH /NJS /NDL /NC /NS /NP /R:0 | Where-Object { $_.Trim() }
    if ($missing) { throw "Not copied completely: $($missing | Select-Object -First 5)" }
}
[IO.File]::WriteAllText($pointer, (@{ home = $target } | ConvertTo-Json), $utf8)
Write-Step "Done. The orchestrator now loads its models from $target (restart it if it is running)."
