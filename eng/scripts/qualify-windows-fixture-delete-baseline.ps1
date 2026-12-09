# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

param(
    [Parameter(Mandatory)][string] $ResultsDirectory,
    [Parameter(Mandatory)][string] $ExitPath,
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [Parameter(Mandatory)][string] $ConsolePath
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$expected = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
Get-Content -LiteralPath (Join-Path $PSScriptRoot 'windows-fixture-delete-baseline-cases.txt') |
    ForEach-Object { [void] $expected.Add($_) }
$normalTotal = 11133
$normalPassed = 11026
$normalSkipped = 107
$unixOnlyCase = 'Aspire.Shared.Tests.ChildProcessTests.OwnedTree_ForwardsGracefulSignalAndReapsWorkersAfterRuntimeExit'

function Get-FixtureTrx {
    $cases = [System.Collections.Generic.List[object]]::new()
    $total = 0
    $errorType = $null
    try {
        foreach ($file in Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -File) {
            if ($file.Length -eq 0) {
                continue
            }
            [xml] $trx = Get-Content -LiteralPath $file.FullName -Raw
            $total += [int] $trx.TestRun.ResultSummary.Counters.total
            $classes = @{}
            foreach ($definition in $trx.TestRun.TestDefinitions.UnitTest) {
                $classes[$definition.id] = $definition.TestMethod.className
            }
            foreach ($test in $trx.TestRun.Results.UnitTestResult) {
                $name = $test.testName
                if (-not $expected.Contains($name) -and $classes[$test.testId]) {
                    $name = "$($classes[$test.testId]).$name"
                }
                if ($expected.Contains($name) -and $test.outcome -cin 'Passed', 'NotExecuted', 'Failed') {
                    $cases.Add(@{ name = $name; outcome = $test.outcome })
                }
            }
        }
    }
    catch {
        $errorType = $_.Exception.GetType().Name
    }
    return @{ total = $total; cases = $cases; error = $errorType }
}

function Get-FixtureConsole {
    $counts = @{}
    $cleanupCases = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $record = $null
    $isFixtureTeardown = $false
    $inSummary = $false
    $emptyTrx = $false
    $signatureCount = 0
    if (Test-Path -LiteralPath $ConsolePath -PathType Leaf) {
        foreach ($rawLine in [System.IO.File]::ReadLines($ConsolePath)) {
            $line = $rawLine -replace '\x1b\[[0-?]*[ -/]*[@-~]', '' -replace '^\d{4}-\d{2}-\d{2}T[\d:.]+Z ', ''
            # xUnit reports e.g. failed [Test Collection Cleanup Failure (Namespace.Class.Method(arg: True))]
            if ($line -match '^failed \[Test Collection Cleanup Failure \((.+)\)\]$') {
                $record = $Matches[1]
                $isFixtureTeardown = $false
            } elseif ($line -match '^(failed|skipped|passed) ') {
                $record = $null
            } elseif ($record -and $line -match "Collection fixture type 'Aspire\.Shared\.Tests\.ProcessTestFixture' threw in DisposeAsync$") {
                $isFixtureTeardown = $true
            } elseif ($line -match "System\.UnauthorizedAccessException\s*:\s*Access to the path 'ProcessTestHost\.dll' is denied\.$") {
                $signatureCount++
                if ($record -and $isFixtureTeardown -and $expected.Contains($record)) {
                    [void] $cleanupCases.Add($record)
                }
                $record = $null
            } elseif ($line -eq 'Test host crashed and no test results could be recovered from the TRX streaming sidecar; the TRX is empty.') {
                $emptyTrx = $true
            } elseif ($line -match '^Test run summary: (Passed|Failed)!$') {
                $inSummary = $true
                $counts = @{}
            } elseif ($inSummary -and $line -match '^\s+(total|failed|succeeded|skipped): (\d+)$') {
                $counts[$Matches[1]] = [int] $Matches[2]
            }
        }
    }
    return @{ counts = $counts; cases = $cleanupCases; signatureCount = $signatureCount; emptyTrx = $emptyTrx }
}

$trx = Get-FixtureTrx
$console = Get-FixtureConsole

$testExit = $null
if (Test-Path -LiteralPath $ExitPath -PathType Leaf) {
    $testExit = [int] (Get-Content -LiteralPath $ExitPath -Raw)
}
New-Item -ItemType Directory -Path $EvidenceDirectory -Force | Out-Null
$probePath = Join-Path $EvidenceDirectory 'fixture-delete.txt'
$probe = if (Test-Path -LiteralPath $probePath -PathType Leaf) { Get-Content -LiteralPath $probePath }
$observedDenial = [bool] ($probe -match '^fixture-delete-denied ')
$observedClean = [bool] ($probe -match '^fixture-delete-completed ')
$windowsX64 = $env:RUNNER_OS -eq 'Windows' -and $env:RUNNER_ARCH -eq 'X64'
$counts = $console.counts

# The SDK counts the duplicate cleanup reports as extra results. The TRX writer
# can then reject the duplicated IDs and emit an empty report, as in job 144743791353.
$reproduced = $windowsX64 -and $observedDenial -and -not $observedClean `
    -and $null -ne $testExit -and $testExit -ne 0 `
    -and $expected.Count -eq 39 -and $console.cases.Count -eq 39 -and $console.signatureCount -eq 39 `
    -and $counts.total -eq ($normalTotal + 39) -and $counts.failed -eq 39 `
    -and $counts.succeeded -eq $normalPassed -and $counts.skipped -eq $normalSkipped `
    -and ($console.emptyTrx -or $trx.total -gt 0)

$trxNames = @($trx.cases | ForEach-Object { $_.name } | Sort-Object -Unique)
$unexpectedOutcomes = @($trx.cases | Where-Object {
    if ($_.name -ceq $unixOnlyCase) { $_.outcome -cne 'NotExecuted' } else { $_.outcome -cne 'Passed' }
})
$clean = $windowsX64 -and $observedClean -and -not $observedDenial `
    -and $null -ne $testExit -and $testExit -eq 0 -and $console.signatureCount -eq 0 `
    -and $null -eq $trx.error -and $trx.total -eq $normalTotal `
    -and $expected.Count -eq 39 -and $trx.cases.Count -eq 39 -and $trxNames.Count -eq 39 `
    -and $unexpectedOutcomes.Count -eq 0

$classification = if ($reproduced) {
    'reproduced'
} elseif ($clean) {
    'qualified-not-reproduced'
} elseif ($observedDenial -or $console.signatureCount -gt 0) {
    'signature-observed-in-unqualified-run'
} else {
    'unqualified'
}

[ordered] @{
    classification = $classification
    runnerOs = $env:RUNNER_OS
    runnerImageOs = $env:ImageOS
    runnerImageVersion = $env:ImageVersion
    runnerArch = $env:RUNNER_ARCH
    consoleCounts = $counts
    consoleFixtureCleanupCases = @($console.cases | Sort-Object)
    consoleReportsEmptyTrx = $console.emptyTrx
    trxTotal = $trx.total
    trxFixtureCases = @($trx.cases | Sort-Object { $_.name })
    trxReadError = $trx.error
    originalSignatureCount = $console.signatureCount
    fixtureDeleteDenied = $observedDenial
    fixtureDeleteCompleted = $observedClean
    exitCode = $testExit
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'receipt.json')
Write-Host "Windows fixture baseline: $classification; TRX total=$($trx.total); cleanup cases=$($console.cases.Count); exact messages=$($console.signatureCount)."
if ($classification -in 'unqualified', 'signature-observed-in-unqualified-run') {
    throw 'This runner did not qualify as an incident-equivalent baseline; see the scoped receipt.'
}
