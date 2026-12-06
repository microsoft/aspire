<#
.SYNOPSIS
  Splits an all_tests matrix by dependency type for GitHub Actions.

.DESCRIPTION
  Takes a flat all_tests matrix JSON (already OS-expanded) and splits it into
  dependency-based matrices for GitHub Actions consumption:
  1. tests_matrix_no_nugets — tests with no package dependencies
  2. tests_matrix_requires_nugets_{linux,windows,macos} — tests needing built
     NuGet packages, split by OS so each group can depend on the per-OS CLI
     archive build that produces its RID-specific DCP/Dashboard NuGets
  3. tests_matrix_requires_cli_archive — tests needing CLI native archives

.PARAMETER AllTestsMatrix
  JSON string of the all_tests matrix ({"include": [...]}).

.PARAMETER AllTestsMatrixFile
  Path to a JSON file containing the all_tests matrix.
  Mutually exclusive with AllTestsMatrix.

.PARAMETER OutputToGitHubEnv
  If set, outputs to GITHUB_OUTPUT environment file.

.PARAMETER BatchShortCliE2EClasses
  EXPERIMENT ONLY: share setup for three short CLI E2E helper classes.
  Each selected class still runs in a separate test process.

.PARAMETER ShortCliE2EAbExperiment
  EXPERIMENT ONLY: retain original shards and add three independent matched
  observations (three control shards and one batch job per observation).

.NOTES
  PowerShell 7+
#>

[CmdletBinding()]
param(
  [Parameter(Mandatory=$false)]
  [string]$AllTestsMatrix = "",

  [Parameter(Mandatory=$false)]
  [string]$AllTestsMatrixFile = "",

  [Parameter(Mandatory=$false)]
  [switch]$OutputToGitHubEnv,

  [switch]$BatchShortCliE2EClasses,

  [switch]$ShortCliE2EAbExperiment
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$maxMatrixSize = 256
if ($BatchShortCliE2EClasses -and $ShortCliE2EAbExperiment) {
  throw 'Choose either replacement batching or the additive A/B experiment, not both.'
}

# Read input
if ($AllTestsMatrixFile) {
  if (-not (Test-Path $AllTestsMatrixFile)) {
    Write-Error "Matrix file not found: $AllTestsMatrixFile"
    exit 1
  }
  $AllTestsMatrix = Get-Content -Raw $AllTestsMatrixFile
}

if (-not $AllTestsMatrix) {
  Write-Error "Either -AllTestsMatrix or -AllTestsMatrixFile must be provided."
  exit 1
}

$matrix = $AllTestsMatrix | ConvertFrom-Json
$allEntries = @()
if ($matrix.include -and $matrix.include.Count -gt 0) {
  $allEntries = @($matrix.include)
}

Write-Host "Input matrix: $($allEntries.Count) total entries"

# Helper to safely read a boolean flag from the properties sub-object
function Get-PropertyFlag {
  param($Entry, [string]$Name)
  if ($Entry.PSObject.Properties.Name -contains 'properties' -and $Entry.properties -and
      $Entry.properties.PSObject.Properties.Name -contains $Name) {
    return $Entry.properties.$Name -eq $true
  }
  return $false
}

# Split into categories based on dependency requirements
$cliArchiveEntries = @($allEntries | Where-Object { Get-PropertyFlag $_ 'requiresCliArchive' })
if ($BatchShortCliE2EClasses -or $ShortCliE2EAbExperiment) {
  $shortClasses = @(
    'Aspire.Cli.EndToEnd.Tests.Helpers.AppHostVersionTests',
    'Aspire.Cli.EndToEnd.Tests.Helpers.LocalDeploymentTestHelpersTests',
    'Aspire.Cli.EndToEnd.Tests.ViteTestHelpersTests'
  )
  $members = @($cliArchiveEntries | Where-Object {
    $_.projectName -eq 'Aspire.Cli.EndToEnd.Tests' -and $_.type -eq 'class' -and
    $_.'runs-on' -eq 'ubuntu-latest' -and $_.classname -cin $shortClasses -and
    (Get-PropertyFlag $_ 'requiresNugets') -and -not (Get-PropertyFlag $_ 'nonBlockingTestFailures')
  })
  $completeAbSelection = $members.Count -eq 3 -and @($members.classname | Select-Object -Unique).Count -eq 3
  if ($members.Count -gt 1 -and (-not $ShortCliE2EAbExperiment -or $completeAbSelection)) {
    if ($ShortCliE2EAbExperiment) {
      # The comparator needs stable artifact names independent of enumeration order.
      $selectedMembers = $members
      $members = @($shortClasses | ForEach-Object {
        $class = $_
        $selectedMembers | Where-Object { $_.classname -ceq $class }
      })
    }
    # Only combine identical setup/timeout contracts. Keep original rows verbatim
    # inside the batch so expansion recovers every selected class and its filter.
    $first = $members[0]
    $compatible = @($members | Where-Object {
      $_.testProjectPath -ne $first.testProjectPath -or $_.mtpBaseArgs -ne $first.mtpBaseArgs -or
      (ConvertTo-Json $_.properties -Compress -Depth 10) -cne (ConvertTo-Json $first.properties -Compress -Depth 10)
    }).Count -eq 0
    if ($compatible) {
      $batch = $first | ConvertTo-Json -Depth 10 | ConvertFrom-Json
      # Preserve every original short name: Java/-Go prerequisite checks in
      # run-tests.yml must not be hidden by a generic batch label.
      $batch.shortname = ($members.shortname -join '-')
      $batch.name = $batch.shortname
      $batch.extraTestArgs = ''
      $batch.PSObject.Properties.Remove('classname')
      $batch | Add-Member cliE2eBatch (ConvertTo-Json -InputObject $members -Compress -Depth 10)
      if ($ShortCliE2EAbExperiment) {
        # Original jobs remain the coverage gate. Replicas use the same reusable
        # workflow and prerequisites, but unique names isolate every artifact/TRX.
        foreach ($observation in 1..3) {
          foreach ($member in $members) {
            $control = $member | ConvertTo-Json -Depth 10 | ConvertFrom-Json
            $control.shortname += "-AB-control-$observation"
            $control.name = $control.shortname
            $cliArchiveEntries += $control
          }
          $replica = $batch | ConvertTo-Json -Depth 10 | ConvertFrom-Json
          $replica.shortname += "-AB-batch-$observation"
          $replica.name = $replica.shortname
          $replica | Add-Member cliE2eResultSuffix "-AB-batch-$observation"
          $cliArchiveEntries += $replica
        }
        Write-Host 'EXPERIMENT: retained original shards; added 9 control shards and 3 independent batch jobs.'
      } else {
        $cliArchiveEntries = @($cliArchiveEntries | Where-Object { $_ -notin $members }) + @($batch)
        Write-Host "EXPERIMENT: batched $($members.Count) short CLI E2E class jobs; separate test processes."
      }
    } else {
      Write-Host "EXPERIMENT: short CLI E2E classes have different setup/timeout contracts; leaving jobs separate."
    }
  } elseif ($ShortCliE2EAbExperiment) {
    Write-Host 'EXPERIMENT: all three distinct helper classes must be selected; no A/B replicas added.'
  }
}
$nugetEntries = @($allEntries | Where-Object {
  (Get-PropertyFlag $_ 'requiresNugets') -and
  -not (Get-PropertyFlag $_ 'requiresCliArchive')
})
$noNugetEntries = @($allEntries | Where-Object {
  -not (Get-PropertyFlag $_ 'requiresNugets') -and
  -not (Get-PropertyFlag $_ 'requiresCliArchive')
})

Write-Host "  - No nugets: $($noNugetEntries.Count)"
Write-Host "  - Requires nugets: $($nugetEntries.Count)"
Write-Host "  - Requires CLI archive: $($cliArchiveEntries.Count)"

# Further split nuget entries by OS so test jobs can depend on
# the per-OS CLI archive build that produces their RID-specific NuGets.
function Get-OsCategory([string]$runsOn) {
  if ($runsOn -match 'ubuntu|linux') { return 'linux' }
  if ($runsOn -match 'windows')      { return 'windows' }
  if ($runsOn -match 'macos')        { return 'macos' }
  Write-Warning "Unknown runs-on value '$runsOn', defaulting to 'linux'"
  return 'linux'
}

$nugetEntriesLinux   = @($nugetEntries | Where-Object { (Get-OsCategory $_.'runs-on') -eq 'linux' })
$nugetEntriesWindows = @($nugetEntries | Where-Object { (Get-OsCategory $_.'runs-on') -eq 'windows' })
$nugetEntriesMacos   = @($nugetEntries | Where-Object { (Get-OsCategory $_.'runs-on') -eq 'macos' })

Write-Host "    ↳ nugets linux: $($nugetEntriesLinux.Count), windows: $($nugetEntriesWindows.Count), macos: $($nugetEntriesMacos.Count)"

# Validate no bucket exceeds the hard limit
$buckets = @{
  'tests_matrix_no_nugets' = $noNugetEntries
  'tests_matrix_requires_nugets_linux' = $nugetEntriesLinux
  'tests_matrix_requires_nugets_windows' = $nugetEntriesWindows
  'tests_matrix_requires_nugets_macos' = $nugetEntriesMacos
  'tests_matrix_requires_cli_archive' = $cliArchiveEntries
}

foreach ($name in $buckets.Keys) {
  if ($buckets[$name].Count -gt $maxMatrixSize) {
    Write-Error "$name has $($buckets[$name].Count) entries, exceeding the GitHub Actions limit of $maxMatrixSize."
    exit 1
  }
}

# Convert to JSON
$results = @{}
foreach ($name in $buckets.Keys) {
  $results[$name] = ConvertTo-Json @{ include = @($buckets[$name]) } -Compress -Depth 10
}

# Output
if ($OutputToGitHubEnv) {
  if ($env:GITHUB_OUTPUT) {
    foreach ($name in $results.Keys) {
      "$name=$($results[$name])" | Out-File -FilePath $env:GITHUB_OUTPUT -Encoding utf8 -Append
    }
    Write-Host "✓ Split matrices written to GITHUB_OUTPUT"
  } else {
    Write-Error "GITHUB_OUTPUT environment variable not set"
    exit 1
  }
} else {
  # Output to console for debugging
  foreach ($name in $results.Keys) {
    Write-Host "${name}: $($results[$name])"
  }
}

Write-Host ""
Write-Host "Matrix split complete!"
