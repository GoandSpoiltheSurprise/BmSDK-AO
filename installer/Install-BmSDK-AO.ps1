[CmdletBinding()]
param(
    [string] $GameRoot,
    [string] $RobinSource,
    [switch] $CreateDesktopShortcut,
    [switch] $AllowUnknownExecutable
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$SteamAppId = '209000'
$KnownExecutableHashes = @(
    '4D9E172664355B81F2F66F1064A443AFF5D199ACE341B94DF098154ED57F6B6E'
)
$RobinPackageFiles = @(
    'Playable_Robin_SF.upk',
    'Playable_Robin_Std_SF.upk'
)

function Get-SteamLibraryRoots {
    $roots = [System.Collections.Generic.List[string]]::new()
    $defaultSteamRoot = Join-Path ${env:ProgramFiles(x86)} 'Steam'
    if (Test-Path -LiteralPath $defaultSteamRoot) {
        $roots.Add($defaultSteamRoot)
    }

    try {
        $configuredSteamRoot = (Get-ItemProperty -LiteralPath 'HKCU:\Software\Valve\Steam').SteamPath
        if ($configuredSteamRoot -and (Test-Path -LiteralPath $configuredSteamRoot)) {
            $roots.Add($configuredSteamRoot)
        }
    }
    catch {
        # Steam may be installed without this per-user registry value.
    }

    foreach ($steamRoot in @($roots)) {
        $libraryFile = Join-Path $steamRoot 'steamapps\libraryfolders.vdf'
        if (-not (Test-Path -LiteralPath $libraryFile)) {
            continue
        }

        foreach ($line in Get-Content -LiteralPath $libraryFile) {
            if ($line -match '^\s*"path"\s*"([^"]+)"') {
                $libraryRoot = $Matches[1] -replace '\\\\', '\'
                if (Test-Path -LiteralPath $libraryRoot) {
                    $roots.Add($libraryRoot)
                }
            }
        }
    }

    return $roots | Select-Object -Unique
}

function Find-OriginsGameRoot {
    foreach ($libraryRoot in Get-SteamLibraryRoots) {
        $candidate = Join-Path $libraryRoot 'steamapps\common\Batman Arkham Origins\SinglePlayer'
        $candidateExe = Join-Path $candidate 'Binaries\Win32\BatmanOrigins.exe'
        if (Test-Path -LiteralPath $candidateExe) {
            return $candidate
        }
    }

    return $null
}

function Test-RobinPackageDirectory {
    param([string] $Directory)

    if ([string]::IsNullOrWhiteSpace($Directory) -or
        -not (Test-Path -LiteralPath $Directory -PathType Container)) {
        return $false
    }

    foreach ($fileName in $RobinPackageFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $Directory $fileName) -PathType Leaf)) {
            return $false
        }
    }

    return $true
}

function Get-RobinSourceCandidates {
    param([string] $Root)

    if ([string]::IsNullOrWhiteSpace($Root)) {
        return @()
    }

    return @(
        $Root
        (Join-Path $Root 'BmGame\CookedPCConsole')
        (Join-Path $Root 'SinglePlayer\BmGame\CookedPCConsole')
        (Join-Path $Root 'Payload\BmGame\CookedPCConsole')
    )
}

function Find-RobinPackageDirectory {
    param(
        [string] $TargetGameRoot,
        [string] $ExplicitSource,
        [string] $ReleaseRoot,
        [string] $ReleasePayloadRoot
    )

    $candidates = [System.Collections.Generic.List[string]]::new()
    foreach ($candidate in Get-RobinSourceCandidates $ExplicitSource) {
        $candidates.Add($candidate)
    }

    $candidates.Add((Join-Path $TargetGameRoot 'BmGame\CookedPCConsole'))
    $candidates.Add((Join-Path $ReleasePayloadRoot 'BmGame\CookedPCConsole'))
    foreach ($candidate in Get-RobinSourceCandidates (Join-Path $ReleaseRoot 'RobinPrerequisites')) {
        $candidates.Add($candidate)
    }
    foreach ($candidate in Get-RobinSourceCandidates (Join-Path $ReleaseRoot 'CommunityPatch')) {
        $candidates.Add($candidate)
    }

    foreach ($libraryRoot in Get-SteamLibraryRoots) {
        $candidate = Join-Path $libraryRoot 'steamapps\common\Batman Arkham Origins\SinglePlayer\BmGame\CookedPCConsole'
        $candidates.Add($candidate)
    }

    foreach ($candidate in $candidates | Select-Object -Unique) {
        if (Test-RobinPackageDirectory $candidate) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }

    return $null
}

function Test-SamePath {
    param(
        [Parameter(Mandatory)] [string] $Left,
        [Parameter(Mandatory)] [string] $Right
    )

    $leftPath = [System.IO.Path]::GetFullPath($Left).TrimEnd('\')
    $rightPath = [System.IO.Path]::GetFullPath($Right).TrimEnd('\')
    return $leftPath.Equals($rightPath, [System.StringComparison]::OrdinalIgnoreCase)
}

$payloadRoot = Join-Path $PSScriptRoot 'Payload'
if (-not (Test-Path -LiteralPath $payloadRoot -PathType Container)) {
    throw "The release payload is missing: $payloadRoot"
}

if (-not $GameRoot) {
    $GameRoot = Find-OriginsGameRoot
}
if (-not $GameRoot) {
    throw 'Batman: Arkham Origins was not found. Re-run with -GameRoot pointing to the SinglePlayer folder.'
}

$GameRoot = (Resolve-Path -LiteralPath $GameRoot).Path
$gameExe = Join-Path $GameRoot 'Binaries\Win32\BatmanOrigins.exe'
if (-not (Test-Path -LiteralPath $gameExe -PathType Leaf)) {
    throw "BatmanOrigins.exe was not found below the selected SinglePlayer folder: $GameRoot"
}

$exeHash = (Get-FileHash -LiteralPath $gameExe -Algorithm SHA256).Hash.ToUpperInvariant()
if (($exeHash -notin $KnownExecutableHashes) -and -not $AllowUnknownExecutable) {
    throw "Unsupported BatmanOrigins.exe SHA-256: $exeHash. No files were changed. Use -AllowUnknownExecutable only for a build you have independently verified."
}

$robinDestinationDirectory = Join-Path $GameRoot 'BmGame\CookedPCConsole'
$robinSourceDirectory = Find-RobinPackageDirectory `
    -TargetGameRoot $GameRoot `
    -ExplicitSource $RobinSource `
    -ReleaseRoot $PSScriptRoot `
    -ReleasePayloadRoot $payloadRoot
if (-not $robinSourceDirectory) {
    throw @"
Robin's required cooked packages were not found, so no files were changed.
Required files:
  Playable_Robin_SF.upk
  Playable_Robin_Std_SF.upk

Install the Community Patch into this same Origins installation, place an approved RobinPrerequisites folder beside this installer, or re-run with:
  -RobinSource 'C:\Path\To\Extracted\CommunityPatch'
"@
}

$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backupRoot = Join-Path $GameRoot ".bmsdk-ao-backups\$timestamp"
$records = [System.Collections.Generic.List[object]]::new()

function Install-ReleaseFile {
    param(
        [Parameter(Mandatory)] [string] $SourcePath,
        [Parameter(Mandatory)] [string] $RelativePath,
        [Parameter(Mandatory)] [string] $SourceLabel
    )

    $destination = Join-Path $GameRoot $relativePath
    $destinationDirectory = Split-Path -Parent $destination

    if (Test-Path -LiteralPath $destination -PathType Leaf) {
        $backup = Join-Path $backupRoot $relativePath
        $backupDirectory = Split-Path -Parent $backup
        New-Item -ItemType Directory -Path $backupDirectory -Force | Out-Null
        Copy-Item -LiteralPath $destination -Destination $backup -Force
    }

    New-Item -ItemType Directory -Path $destinationDirectory -Force | Out-Null
    Copy-Item -LiteralPath $SourcePath -Destination $destination -Force
    $records.Add([pscustomobject]@{
        Path = $relativePath
        SHA256 = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
        ReplacedExistingFile = Test-Path -LiteralPath (Join-Path $backupRoot $relativePath)
        Source = $SourceLabel
    })
}

foreach ($source in Get-ChildItem -LiteralPath $payloadRoot -Recurse -File) {
    $relativePath = $source.FullName.Substring($payloadRoot.Length).TrimStart('\', '/')
    Install-ReleaseFile -SourcePath $source.FullName -RelativePath $relativePath -SourceLabel 'BmSDK-AO payload'
}

$payloadRobinDirectory = Join-Path $payloadRoot 'BmGame\CookedPCConsole'
$robinAlreadyInstalled = Test-SamePath -Left $robinSourceDirectory -Right $robinDestinationDirectory
$robinBundledInPayload = Test-SamePath -Left $robinSourceDirectory -Right $payloadRobinDirectory
if (-not $robinAlreadyInstalled -and -not $robinBundledInPayload) {
    foreach ($fileName in $RobinPackageFiles) {
        Install-ReleaseFile `
            -SourcePath (Join-Path $robinSourceDirectory $fileName) `
            -RelativePath (Join-Path 'BmGame\CookedPCConsole' $fileName) `
            -SourceLabel "Robin prerequisite imported from $robinSourceDirectory"
    }
}

$robinPackageRecords = foreach ($fileName in $RobinPackageFiles) {
    $installedPath = Join-Path $robinDestinationDirectory $fileName
    [pscustomobject]@{
        Path = "BmGame\CookedPCConsole\$fileName"
        SHA256 = (Get-FileHash -LiteralPath $installedPath -Algorithm SHA256).Hash
    }
}

New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
$manifest = [pscustomobject]@{
    InstalledAt = (Get-Date).ToString('o')
    GameRoot = $GameRoot
    ExecutableSHA256 = $exeHash
    SteamAppId = $SteamAppId
    RobinPackages = $robinPackageRecords
    Files = $records
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $backupRoot 'install-manifest.json') -Encoding UTF8

if ($CreateDesktopShortcut) {
    $desktop = [Environment]::GetFolderPath('Desktop')
    $shortcutPath = Join-Path $desktop 'BmSDK-AO.url'
    @(
        '[InternetShortcut]'
        "URL=steam://rungameid/$SteamAppId"
        "IconFile=$gameExe"
        'IconIndex=0'
    ) | Set-Content -LiteralPath $shortcutPath -Encoding ASCII
    Write-Host "Created Steam shortcut: $shortcutPath"
}

Write-Host ''
Write-Host 'BmSDK-AO installed into the stock Steam game.' -ForegroundColor Green
Write-Host "Executable left unchanged: $gameExe"
Write-Host "Robin packages verified from: $robinSourceDirectory"
Write-Host "Backup and install manifest: $backupRoot"
Write-Host "Edit the active co-op settings in $(Join-Path $GameRoot 'BmGame\Mods\OriginsSplitScreen\mod.toml')."
Write-Host "Launch through Steam or steam://rungameid/$SteamAppId"
