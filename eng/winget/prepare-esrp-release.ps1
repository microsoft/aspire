<#
.SYNOPSIS
    Prepares a generated WinGet artifact for an ESRP-hosted WinGet release.
.DESCRIPTION
    Stages everything the ESRP release job needs, without changing the source
    artifact. The release job has no repository checkout, so the installer URL
    rewrite script is staged alongside the content. It does not validate the
    WinGet schema.

    Example input:
      <ArtifactRoot>/
        Microsoft.Aspire.yaml
        Microsoft.Aspire.installer.yaml
        Microsoft.Aspire.locale.en-US.yaml
        dogfood.ps1
      <InstallerRoot>/**/aspire-cli-win-x64-13.3.0.zip
      <InstallerRoot>/**/aspire-cli-win-arm64-13.3.0.zip

    Example output for version 13.3.0:
      <ReleaseRoot>/
        installers/
          aspire-cli-win-arm64-13.3.0.zip
          aspire-cli-win-x64-13.3.0.zip
        winget/manifests/m/Microsoft/Aspire/13.3.0/
          Microsoft.Aspire.yaml
          Microsoft.Aspire.installer.yaml
          Microsoft.Aspire.locale.en-US.yaml
        tools/
          set-esrp-installer-urls.ps1

    Each staged installer is the file named by an InstallerUrl and must match
    that installer's InstallerSha256. The dogfood helper is excluded.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$ArtifactRoot,

    [Parameter(Mandatory = $true)]
    [string]$InstallerRoot,

    [Parameter(Mandatory = $true)]
    [string]$PackageIdentifier,

    [Parameter(Mandatory = $true)]
    [string]$ReleaseRoot
)

$ErrorActionPreference = 'Stop'

function Get-InstallerEntries {
    param([string]$InstallerManifestPath)

    # Installer entries are generated as:
    #   - Architecture: x64
    #     InstallerUrl: https://ci.dot.net/public/aspire/<version>/aspire-cli-win-x64-<version>.zip
    #     InstallerSha256: <64 hex characters>
    $entries = @()
    $current = $null
    foreach ($line in Get-Content -LiteralPath $InstallerManifestPath) {
        if ($line -match '^\s*-\s*Architecture:\s*(\S+)\s*$') {
            $current = [ordered]@{ Architecture = $Matches[1]; Url = $null; Sha256 = $null }
            $entries += $current
        }
        elseif ($current -and $line -match '^\s*InstallerUrl:\s*(\S+)\s*$') {
            $current.Url = $Matches[1]
        }
        elseif ($current -and $line -match '^\s*InstallerSha256:\s*([0-9A-Fa-f]{64})\s*$') {
            $current.Sha256 = $Matches[1].ToUpperInvariant()
        }
    }

    if ($entries.Count -eq 0) {
        throw "No installers found in WinGet installer manifest: $InstallerManifestPath"
    }

    foreach ($entry in $entries) {
        if (-not $entry.Url -or -not $entry.Sha256) {
            throw "Installer '$($entry.Architecture)' needs an InstallerUrl and InstallerSha256 in $InstallerManifestPath."
        }
    }

    return $entries
}

if ($PackageIdentifier -notmatch '^[A-Za-z0-9][A-Za-z0-9-]*(\.[A-Za-z0-9][A-Za-z0-9-]*)+$') {
    throw "Invalid WinGet package identifier: $PackageIdentifier"
}

if (-not (Test-Path -LiteralPath $ArtifactRoot -PathType Container)) {
    throw "WinGet artifact directory not found: $ArtifactRoot"
}

if (-not (Test-Path -LiteralPath $InstallerRoot -PathType Container)) {
    throw "WinGet installer directory not found: $InstallerRoot"
}

$expectedFiles = @(
    "$PackageIdentifier.yaml"
    "$PackageIdentifier.installer.yaml"
    "$PackageIdentifier.locale.en-US.yaml"
)
$manifests = @(Get-ChildItem -LiteralPath $ArtifactRoot -File -Filter '*.yaml' -Recurse)
$manifestNames = @($manifests | ForEach-Object { $_.Name })
if (Compare-Object -ReferenceObject $expectedFiles -DifferenceObject $manifestNames) {
    throw "Expected WinGet manifests: $($expectedFiles -join ', '); found: $($manifestNames -join ', ')."
}

$versionManifestPath = ($manifests | Where-Object { $_.Name -eq "$PackageIdentifier.yaml" }).FullName
$versionMatch = Select-String -LiteralPath $versionManifestPath -Pattern '^\s*PackageVersion:\s*(.+)\s*$' |
    Select-Object -First 1
if (-not $versionMatch) {
    throw "No PackageVersion found in required WinGet version manifest: $versionManifestPath"
}

# The manifest can contain PackageVersion: "13.3.0"; YAML quotes are not part
# of the version directory name.
$version = $versionMatch.Matches[0].Groups[1].Value.Trim()
$pathVersion = $version
if ($pathVersion -match '^"([^"]+)"$' -or $pathVersion -match "^'([^']+)'$") {
    $pathVersion = $Matches[1]
}

if ($pathVersion -notmatch '^[A-Za-z0-9][A-Za-z0-9._+-]*$' -or $pathVersion.EndsWith('.')) {
    throw "Invalid WinGet package version: $pathVersion"
}

$installerManifestPath = ($manifests | Where-Object { $_.Name -eq "$PackageIdentifier.installer.yaml" }).FullName
$installers = @(Get-InstallerEntries -InstallerManifestPath $installerManifestPath)
$stagedInstallers = @()
foreach ($installer in $installers) {
    $fileName = ([Uri]$installer.Url).Segments[-1]
    if ($fileName -notmatch '^[A-Za-z0-9][A-Za-z0-9._+-]*\.zip$') {
        throw "Unexpected installer file name '$fileName' in InstallerUrl: $($installer.Url)"
    }

    $candidates = @(Get-ChildItem -LiteralPath $InstallerRoot -File -Recurse | Where-Object { $_.Name -eq $fileName })
    if ($candidates.Count -ne 1) {
        throw "Expected exactly one '$fileName' under $InstallerRoot; found $($candidates.Count)."
    }

    $actualSha256 = (Get-FileHash -LiteralPath $candidates[0].FullName -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actualSha256 -ne $installer.Sha256) {
        throw "SHA256 mismatch for '$fileName': manifest has $($installer.Sha256), file has $actualSha256."
    }

    $stagedInstallers += $candidates[0]
}

if (Test-Path -LiteralPath $ReleaseRoot) {
    throw "WinGet ESRP release directory already exists: $ReleaseRoot"
}

# WinGet's repository layout is manifests/<first letter>/<identifier>/<version>.
# ESRP takes the parent of manifests/ as the manifest folder.
$manifestDestination = Join-Path (Join-Path $ReleaseRoot 'winget') 'manifests'
$segments = @($PackageIdentifier.Substring(0, 1).ToLowerInvariant()) + $PackageIdentifier.Split('.') + @($pathVersion)
foreach ($segment in $segments) {
    $manifestDestination = Join-Path $manifestDestination $segment
}

$installerDestination = Join-Path $ReleaseRoot 'installers'
$toolsDestination = Join-Path $ReleaseRoot 'tools'
New-Item -ItemType Directory -Path $manifestDestination, $installerDestination, $toolsDestination -Force | Out-Null

# Stage only manifest files, leaving the source artifact and dogfood helper untouched.
foreach ($manifest in $manifests) {
    Copy-Item -LiteralPath $manifest.FullName -Destination (Join-Path $manifestDestination $manifest.Name)
}

foreach ($installer in $stagedInstallers) {
    Copy-Item -LiteralPath $installer.FullName -Destination (Join-Path $installerDestination $installer.Name)
}

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'set-esrp-installer-urls.ps1') -Destination $toolsDestination

Write-Host "Prepared WinGet ESRP release directory: $ReleaseRoot"
Write-Host "WinGet version: $version"
$releaseRootPath = (Resolve-Path -LiteralPath $ReleaseRoot).Path.TrimEnd('\', '/')
Get-ChildItem -LiteralPath $releaseRootPath -File -Recurse | Sort-Object FullName | ForEach-Object {
    Write-Host "  $($_.FullName.Substring($releaseRootPath.Length + 1))"
}
