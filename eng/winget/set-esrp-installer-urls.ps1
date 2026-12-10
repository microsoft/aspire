<#
.SYNOPSIS
    Points a WinGet installer manifest at ESRP-hosted installer URLs.
.DESCRIPTION
    Reads the ESRP_RELEASE_DETAILS environment variable, which EsrpRelease
    sets after a file download link generation release, and replaces each InstallerUrl with the ESRP download URL for the
    same file name. InstallerSha256 values are kept because ESRP hosts the
    same bytes.

    Example release details (only the fields read here):
      {
        "status": "pass",
        "files": [
          { "fileDownloadDetails": [
              { "downloadUrl": "https://<host>.microsoft.com/<path>/aspire-cli-win-x64-13.3.0.zip" } ] }
        ]
      }

    Example rewrite:
      InstallerUrl: https://ci.dot.net/public/aspire/13.3.0/aspire-cli-win-x64-13.3.0.zip
      InstallerUrl: https://<host>.microsoft.com/<path>/aspire-cli-win-x64-13.3.0.zip
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$InstallerManifestPath
)

$ErrorActionPreference = 'Stop'

$releaseDetailsJson = $env:ESRP_RELEASE_DETAILS

# An undefined pipeline variable reaches the script as its literal macro text.
if ([string]::IsNullOrWhiteSpace($releaseDetailsJson) -or $releaseDetailsJson -match '^\$\(.+\)$') {
    throw 'ESRP release details are empty or the ESRP_RELEASE_DETAILS variable was not set.'
}

if (-not (Test-Path -LiteralPath $InstallerManifestPath -PathType Leaf)) {
    throw "WinGet installer manifest not found: $InstallerManifestPath"
}

$releaseDetails = $releaseDetailsJson | ConvertFrom-Json
if ($releaseDetails.status -ne 'pass') {
    throw "ESRP download link generation did not succeed. Status: '$($releaseDetails.status)'."
}

# ESRP keeps the original file name as the last segment of each download URL.
$downloadUrls = @(
    foreach ($file in @($releaseDetails.files)) {
        foreach ($detail in @($file.fileDownloadDetails)) {
            if ($detail.downloadUrl) { [Uri]$detail.downloadUrl }
        }
    }
)

$replacements = 0
$updatedLines = foreach ($line in Get-Content -LiteralPath $InstallerManifestPath) {
    if ($line -notmatch '^(\s*)InstallerUrl:\s*(\S+)\s*$') {
        $line
        continue
    }

    $indent = $Matches[1]
    $fileName = ([Uri]$Matches[2]).Segments[-1]
    $found = @($downloadUrls | Where-Object { $_.Segments[-1] -eq $fileName })
    if ($found.Count -ne 1) {
        $returnedNames = ($downloadUrls | ForEach-Object { $_.Segments[-1] }) -join ', '
        throw "Expected one ESRP download URL for '$fileName'; found $($found.Count). ESRP returned: [$returnedNames]."
    }

    $url = $found[0]
    if ($url.Scheme -ne 'https' -or -not $url.Host.EndsWith('.microsoft.com') -or
        $url.UserInfo -or $url.Query -or $url.Fragment) {
        throw "Unexpected ESRP download URL for '$fileName': $url"
    }

    Write-Host "$fileName -> $($url.AbsoluteUri)"
    $replacements++
    "${indent}InstallerUrl: $($url.AbsoluteUri)"
}

if ($replacements -eq 0) {
    throw "No InstallerUrl entries found in $InstallerManifestPath"
}

Set-Content -LiteralPath $InstallerManifestPath -Value $updatedLines
Write-Host "Updated $replacements installer URL(s) in $InstallerManifestPath"
