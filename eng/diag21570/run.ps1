# Runs the tests once in the background so later workflow steps can upload state while they run.
param([string]$OutDir)
$workspace = $env:GITHUB_WORKSPACE
Set-Location $workspace
$testArgs = @(python .github/workflows/parse-command-line.py DIAG_FILTER | ConvertFrom-Json)
& $env:DOTNET_SCRIPT test --project $env:TEST_PROJECT_PATH --no-restore --no-build -- --timeout 20m `
  --results-directory "$workspace/testresults" @testArgs *> "$OutDir/test-output.log"
$code = $LASTEXITCODE
# A WSL VM can take the machine down after the test that started it has finished.
if ($env:DIAG_GROUP -eq 'T') { Start-Sleep -Seconds 90 }
Set-Content "$OutDir/exit-code.txt" $code
