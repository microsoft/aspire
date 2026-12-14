# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PackagesPath,
    [Parameter(Mandatory)] [string] $SubmissionPath,
    [uri] $FlatContainer = 'https://api.nuget.org/v3-flatcontainer/'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-PackageIdentity([System.IO.FileInfo] $Package) {
    $archive = [System.IO.Compression.ZipFile]::OpenRead($Package.FullName)
    try {
        $nuspec = @($archive.Entries | Where-Object { $_.FullName -match '\A[^/\\]+\.nuspec\z' })
        if ($nuspec.Count -ne 1) {
            throw "Expected one root nuspec in '$($Package.Name)', found $($nuspec.Count)."
        }

        $reader = [System.Xml.XmlReader]::Create($nuspec[0].Open(), [System.Xml.XmlReaderSettings]@{ CloseInput = $true })
        try {
            $document = [System.Xml.XmlDocument]::new()
            $document.Load($reader)
        } finally {
            $reader.Dispose()
        }

        $navigator = $document.CreateNavigator()
        $metadata = "/*[local-name()='package']/*[local-name()='metadata']"
        $id = $navigator.Evaluate("string($metadata/*[local-name()='id'])")
        $version = $navigator.Evaluate("string($metadata/*[local-name()='version'])")
        $parsedVersion = $null
        if ($id -notmatch '\A[A-Za-z0-9_]+(?:[.-][A-Za-z0-9_]+)*\z' -or
            -not [NuGet.Versioning.NuGetVersion]::TryParse($version, [ref] $parsedVersion)) {
            throw "Missing or invalid package ID/version in '$($Package.Name)'."
        }

        return [pscustomobject] @{
            Id = $id.ToLowerInvariant()
            Version = $parsedVersion.ToNormalizedString().ToLowerInvariant()
            Package = $Package
        }
    } finally {
        $archive.Dispose()
    }
}

$packages = @(Get-ChildItem -LiteralPath $PackagesPath -Filter '*.nupkg' -File -Recurse)
if ($packages.Count -eq 0) {
    throw "No .nupkg files found in '$PackagesPath'."
}
$packageRoot = (Get-Item -LiteralPath $PackagesPath).FullName
foreach ($package in $packages) {
    if ($package.DirectoryName -ne $packageRoot) {
        throw "Expected flat PackageArtifacts, but found nested package '$($package.FullName)'."
    }
    if ($package.Name -like '*.symbols.nupkg') {
        throw "PackageArtifacts contains legacy symbol package '$($package.Name)'; refusing to submit symbols."
    }
}

# The flat container indexes normalized versions (e.g. 1.2.3+build -> 1.2.3).
# Use the installed SDK's NuGet implementation rather than reimplementing normalization.
# https://learn.microsoft.com/nuget/api/package-base-address-resource#enumerate-package-versions
$sdkVersion = & dotnet --version
if ($LASTEXITCODE -ne 0) {
    throw "Unable to determine the active .NET SDK (exit $LASTEXITCODE)."
}
$installedSdks = & dotnet --list-sdks
if ($LASTEXITCODE -ne 0) {
    throw "Unable to list installed .NET SDKs (exit $LASTEXITCODE)."
}
$nugetVersioning = $null
foreach ($sdk in $installedSdks) {
    # dotnet --list-sdks emits lines like: 10.0.400 [C:\Program Files\dotnet\sdk]
    if ($sdk -match '^(\S+) \[(.+)\]$' -and $Matches[1] -eq $sdkVersion) {
        $nugetVersioning = Join-Path $Matches[2] $sdkVersion 'NuGet.Versioning.dll'
        break
    }
}
if (-not $nugetVersioning) {
    throw "Unable to locate the active .NET SDK '$sdkVersion' to load NuGet.Versioning."
}
Add-Type -Path $nugetVersioning

$identities = [System.Collections.Generic.HashSet[string]]::new()
$inventory = foreach ($package in $packages) {
    $identity = Get-PackageIdentity $package
    $packageSpec = "$($identity.Id) $($identity.Version)"
    if (-not $identities.Add($packageSpec)) {
        throw "Multiple release artifacts declare NuGet package $packageSpec."
    }
    $identity
}

$lookupGroup = {
    $ErrorActionPreference = 'Stop'
    $group = $_
    $index = [uri]::new($using:FlatContainer, "$($group.Name)/index.json")
    $httpClient = $using:client
    try {
        $response = $httpClient.GetAsync($index).GetAwaiter().GetResult()
        $versions = @()
        try {
            $statusCode = [int] $response.StatusCode
            if ($statusCode -eq 200) {
                # The response is an object like {"versions":["1.0.0","1.1.0-preview.1"]}.
                $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                $result = ConvertFrom-Json -InputObject $body -AsHashtable -NoEnumerate
                if ($result -isnot [System.Collections.IDictionary] -or $result['versions'] -isnot [array] -or
                    $result['versions'].Count -eq 0 -or @($result['versions'] | Where-Object { $_ -isnot [string] -or [string]::IsNullOrWhiteSpace($_) }).Count -gt 0) {
                    throw 'Response did not contain a valid versions array.'
                }
                $versions = $result['versions']
            } elseif ($statusCode -ne 404) {
                throw "HTTP $statusCode; publish status is unknown."
            }
        } finally {
            $response.Dispose()
        }

        foreach ($identity in $group.Group) {
            $published = $versions -contains $identity.Version
            $status = if ($published) {
                'Already published; skipping'
            } elseif ($statusCode -eq 404) {
                'Will publish (ID not found)'
            } else {
                'Will publish (version not found)'
            }
            [pscustomobject] @{
                Id = $identity.Id
                Version = $identity.Version
                Package = $identity.Package
                Published = $published
                Status = $status
                Error = $null
            }
        }
    } catch {
        [pscustomobject] @{ Error = "NuGet.org lookup at '$index' failed: $($_.Exception.Message)" }
    }
}

# Each index contains every version of one ID. Fetch it once, sharing HTTP connections across workers.
$handler = [System.Net.Http.HttpClientHandler]@{ AllowAutoRedirect = $false }
$client = [System.Net.Http.HttpClient]::new($handler)
try {
    $client.Timeout = [TimeSpan]::FromSeconds(30)
    $lookups = @($inventory | Group-Object Id | ForEach-Object -ThrottleLimit 8 -Parallel $lookupGroup)
} finally {
    $client.Dispose()
}

$failedLookups = @($lookups | Where-Object Error)
foreach ($failure in $failedLookups) {
    Write-Host $failure.Error
}
if ($failedLookups.Count -gt 0 -or $lookups.Count -ne $inventory.Count) {
    throw 'Unable to determine publication status for every NuGet package. No packages were staged.'
}

Write-Host 'Package ID | Version | NuGet.org status'
foreach ($lookup in ($lookups | Sort-Object Id, Version)) {
    Write-Host "$($lookup.Id) | $($lookup.Version) | $($lookup.Status)"
}
$pending = @($lookups | Where-Object { -not $_.Published })

# Do not stage anything until all package lookups succeed. Copy the original signed bytes.
if (Test-Path -LiteralPath $SubmissionPath) {
    throw "Expected a new NuGet submission directory, but '$SubmissionPath' already exists."
}
New-Item -ItemType Directory -Path $SubmissionPath | Out-Null
foreach ($lookup in $pending) {
    Copy-Item -LiteralPath $lookup.Package.FullName -Destination $SubmissionPath
}
if ($pending.Count -eq 0) {
    Write-Host 'All package versions are already on NuGet.org; skipping NuGet publishing.'
} else {
    Write-Host "Staged $($pending.Count) of $($packages.Count) packages for NuGet publishing."
}
Write-Host "##vso[task.setvariable variable=HasPendingPackages;isOutput=true]$($pending.Count -gt 0)"
