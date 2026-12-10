<#
.SYNOPSIS
    Prepares a generated WinGet artifact for ESRP submission.
.DESCRIPTION
    Stages the package's manifests in the WinGet repository layout without
    changing the source artifact. It does not validate the WinGet schema.

    Example input:
      <ArtifactRoot>/
        Microsoft.Aspire.yaml
        Microsoft.Aspire.installer.yaml
        Microsoft.Aspire.locale.en-US.yaml
        dogfood.ps1

    Example output for version 13.3.0:
      <SubmissionRoot>/manifests/m/Microsoft/Aspire/13.3.0/
        Microsoft.Aspire.yaml
        Microsoft.Aspire.installer.yaml
        Microsoft.Aspire.locale.en-US.yaml

    The dogfood helper is excluded.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$ArtifactRoot,

    [Parameter(Mandatory = $true)]
    [string]$PackageIdentifier,

    [Parameter(Mandatory = $true)]
    [string]$SubmissionRoot
)

$ErrorActionPreference = 'Stop'

if ($PackageIdentifier -notmatch '^[A-Za-z0-9][A-Za-z0-9-]*(\.[A-Za-z0-9][A-Za-z0-9-]*)+$') {
    throw "Invalid WinGet package identifier: $PackageIdentifier"
}

if (-not (Test-Path -LiteralPath $ArtifactRoot -PathType Container)) {
    throw "WinGet artifact directory not found: $ArtifactRoot"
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

if (Test-Path -LiteralPath $SubmissionRoot) {
    throw "WinGet ESRP staging directory already exists: $SubmissionRoot"
}

# WinGet's repository layout is manifests/<first letter>/<identifier>/<version>.
$destination = Join-Path $SubmissionRoot 'manifests'
$segments = @($PackageIdentifier.Substring(0, 1).ToLowerInvariant()) + $PackageIdentifier.Split('.') + @($pathVersion)
foreach ($segment in $segments) {
    $destination = Join-Path $destination $segment
}
New-Item -ItemType Directory -Path $destination -Force | Out-Null
# Stage only manifest files, leaving the source artifact and dogfood helper untouched.
foreach ($manifest in $manifests) {
    $destinationFile = Join-Path $destination $manifest.Name
    Copy-Item -LiteralPath $manifest.FullName -Destination $destinationFile
}

Write-Host "Prepared ESRP manifest directory: $destination"
Write-Host "WinGet version: $version"
Get-ChildItem -LiteralPath $destination -File | Sort-Object Name | ForEach-Object {
    Write-Host "  $($_.Name)"
}
