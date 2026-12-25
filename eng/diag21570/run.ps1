# Runs the tests once in the background so later workflow steps can upload state while they run.
param([string]$OutDir)
$workspace = $env:GITHUB_WORKSPACE
Set-Location $workspace
$testArgs = @(python .github/workflows/parse-command-line.py DIAG_FILTER | ConvertFrom-Json)
& $env:DOTNET_SCRIPT test --project $env:TEST_PROJECT_PATH --no-restore --no-build -- --timeout 10m `
  --results-directory "$workspace/testresults" @testArgs *> "$OutDir/test-output.log"
Set-Content "$OutDir/exit-code.txt" $LASTEXITCODE
