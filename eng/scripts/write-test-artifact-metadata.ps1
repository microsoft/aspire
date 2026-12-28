# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

$ErrorActionPreference = 'Stop'

# Do not create a metadata-only artifact on an early failure: it would replace
# earlier TRX in download-artifact's latest-per-name selection.
$testResultsPath = Join-Path $env:GITHUB_WORKSPACE 'testresults'
if (-not (Test-Path -LiteralPath $testResultsPath -PathType Container)) {
    return
}

# upload-artifact excludes dot-prefixed files and directories by default, e.g.
# testresults/.hidden/results.trx. Windows hidden attributes alone do not count.
# https://github.com/actions/upload-artifact/blob/cf430e030ddbb5b0abf93d22962f4752f3646cd9/src/shared/search.ts#L14-L20
$trxFile = Get-ChildItem -LiteralPath $testResultsPath -Filter '*.trx' -File -Recurse -Force |
    Where-Object { [System.IO.Path]::GetRelativePath($testResultsPath, $_.FullName) -notmatch '(^|[\\/])\.' } |
    Select-Object -First 1
if ($null -eq $trxFile) {
    return
}

$metadata = [ordered]@{
    runId = $env:RUN_ID
    runAttempt = [int] $env:RUN_ATTEMPT
    project = $env:TEST_SHORT_NAME
    os = $env:TEST_OS
    artifactName = $env:TEST_ARTIFACT_NAME
}
[System.IO.File]::WriteAllText(
    (Join-Path $env:GITHUB_WORKSPACE 'test-artifact-metadata.json'),
    ($metadata | ConvertTo-Json -Compress) + [Environment]::NewLine,
    [System.Text.UTF8Encoding]::new($false))
