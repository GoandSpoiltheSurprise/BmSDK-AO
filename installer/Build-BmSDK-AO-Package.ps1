[CmdletBinding()]
param(
    [string] $RepositoryRoot = (Split-Path -Parent $PSScriptRoot),
    [string] $OutputRoot,
    [string] $RobinSource,
    [switch] $CreateZip
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$RobinPackageFiles = @(
    'Playable_Robin_SF.upk',
    'Playable_Robin_Std_SF.upk'
)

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

function Resolve-RobinPackageDirectory {
    param([string] $Root)

    if ([string]::IsNullOrWhiteSpace($Root)) {
        return $null
    }

    $candidates = @(
        $Root
        (Join-Path $Root 'BmGame\CookedPCConsole')
        (Join-Path $Root 'SinglePlayer\BmGame\CookedPCConsole')
        (Join-Path $Root 'Payload\BmGame\CookedPCConsole')
    )
    foreach ($candidate in $candidates | Select-Object -Unique) {
        if (Test-RobinPackageDirectory $candidate) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }

    return $null
}

$RepositoryRoot = (Resolve-Path -LiteralPath $RepositoryRoot).Path
$resolvedRobinSource = Resolve-RobinPackageDirectory $RobinSource
if ($RobinSource -and -not $resolvedRobinSource) {
    throw "RobinSource does not contain Playable_Robin_SF.upk and Playable_Robin_Std_SF.upk: $RobinSource"
}
if (-not $OutputRoot) {
    $OutputRoot = Join-Path $RepositoryRoot 'artifacts\BmSDK-AO'
}

$repositoryPrefix = $RepositoryRoot.TrimEnd('\') + '\'
$fullOutputRoot = [System.IO.Path]::GetFullPath($OutputRoot)
if (-not $fullOutputRoot.StartsWith($repositoryPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputRoot must stay inside the repository.'
}

if (Test-Path -LiteralPath $fullOutputRoot) {
    Remove-Item -LiteralPath $fullOutputRoot -Recurse -Force
}

$payloadRoot = Join-Path $fullOutputRoot 'Payload'
New-Item -ItemType Directory -Path $payloadRoot -Force | Out-Null

function Copy-PayloadFile {
    param(
        [Parameter(Mandatory)] [string] $SourceRelativePath,
        [string] $DestinationRelativePath = $SourceRelativePath
    )

    $source = Join-Path $RepositoryRoot $SourceRelativePath
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
        throw "Required release file is missing: $source"
    }

    $destination = Join-Path $payloadRoot $DestinationRelativePath
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
    Copy-Item -LiteralPath $source -Destination $destination -Force
}

Copy-PayloadFile 'bin\Binaries\Win32\dinput8.dll' 'Binaries\Win32\dinput8.dll'
Copy-PayloadFile 'bin\Binaries\Win32\plugins\BmSDK.Host.asi' 'Binaries\Win32\plugins\BmSDK.Host.asi'
Copy-PayloadFile 'bin\BmGame\CookedPCConsole\Playable_Batman_Std_SF.upk' 'BmGame\CookedPCConsole\Playable_Batman_Std_SF.upk'
Copy-PayloadFile 'bin\BmGame\CookedPCConsole\Playable_DeathStroke_SkeletonOverlay_SF.upk' 'BmGame\CookedPCConsole\Playable_DeathStroke_SkeletonOverlay_SF.upk'

# Robin belongs to the Community Patch and is not redistributed by default.
# A maintainer with permission can explicitly supply its cooked-package folder
# to create a self-contained release. Both files then join the normal payload
# manifest and receive the installer's backup protection.
if ($resolvedRobinSource) {
    $robinPayloadDirectory = Join-Path $payloadRoot 'BmGame\CookedPCConsole'
    New-Item -ItemType Directory -Path $robinPayloadDirectory -Force | Out-Null
    foreach ($fileName in $RobinPackageFiles) {
        Copy-Item `
            -LiteralPath (Join-Path $resolvedRobinSource $fileName) `
            -Destination (Join-Path $robinPayloadDirectory $fileName) `
            -Force
    }
}

$sdkSource = Join-Path $RepositoryRoot 'bin\Binaries\Win32\sdk'
$sdkDestination = Join-Path $payloadRoot 'Binaries\Win32\sdk'
if (-not (Test-Path -LiteralPath $sdkSource -PathType Container)) {
    throw "Required SDK directory is missing: $sdkSource"
}
Copy-Item -LiteralPath $sdkSource -Destination $sdkDestination -Recurse -Force

$modSource = Join-Path $RepositoryRoot 'bin\BmGame\Mods\OriginsSplitScreen'
$modDestination = Join-Path $payloadRoot 'BmGame\Mods\OriginsSplitScreen'
New-Item -ItemType Directory -Path $modDestination -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $modSource 'mod.toml') -Destination (Join-Path $modDestination 'mod.toml') -Force
foreach ($script in Get-ChildItem -LiteralPath (Join-Path $modSource 'scripts') -Recurse -File -Filter '*.cs') {
    if ($script.Name -match '\.(pre-|staged|disabled)|\.before-') {
        continue
    }

    $relativeScriptPath = $script.FullName.Substring($modSource.Length).TrimStart('\', '/')
    $destination = Join-Path $modDestination $relativeScriptPath
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
    Copy-Item -LiteralPath $script.FullName -Destination $destination -Force
}

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-BmSDK-AO.ps1') -Destination $fullOutputRoot -Force
Copy-Item -LiteralPath (Join-Path $RepositoryRoot 'LICENSE.md') -Destination $fullOutputRoot -Force

$manifest = foreach ($file in Get-ChildItem -LiteralPath $payloadRoot -Recurse -File | Sort-Object FullName) {
    [pscustomobject]@{
        Path = $file.FullName.Substring($payloadRoot.Length).TrimStart('\', '/')
        Length = $file.Length
        SHA256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
}
$manifest | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $fullOutputRoot 'payload-manifest.json') -Encoding UTF8

if ($CreateZip) {
    $zipPath = "$fullOutputRoot.zip"
    if (Test-Path -LiteralPath $zipPath) {
        Remove-Item -LiteralPath $zipPath -Force
    }
    Compress-Archive -Path (Join-Path $fullOutputRoot '*') -DestinationPath $zipPath -CompressionLevel Optimal
    Write-Host "Created release ZIP: $zipPath"
}

Write-Host "Staged BmSDK-AO release: $fullOutputRoot"
Write-Host "Payload files: $($manifest.Count)"
