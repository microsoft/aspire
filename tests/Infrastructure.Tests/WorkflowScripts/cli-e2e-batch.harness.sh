#!/usr/bin/env bash
set -euo pipefail

repo="$1"
workspace="$2"
mkdir -p "$workspace/bin" "$workspace/results"
export PATH="$workspace/bin:$PATH"
export BATCH_CALLS="$workspace/calls"

# Replace only the external runner; the production batch script still handles
# argument forwarding, class validation, continuation and exit-code aggregation.
cat > "$workspace/bin/dotnet" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$BATCH_CALLS"
class=""
trx=""
results=""
while [ "$#" -gt 0 ]; do
  case "$1" in
    --filter-class) class="$2"; shift 2 ;;
    --report-trx-filename) trx="$2"; shift 2 ;;
    --results-directory) results="$2"; shift 2 ;;
    *) shift ;;
  esac
done
mkdir -p "$results"
printf '%s\n' "$class" > "$results/$trx"
if [[ "$class" == *AppHostVersionTests ]]; then exit 2; fi
exit 0
EOF
chmod +x "$workspace/bin/dotnet"

batch='[
  {"classname":"Aspire.Cli.EndToEnd.Tests.Helpers.AppHostVersionTests","shortname":"Cli.EndToEnd-AppHostVersionTests","extraTestArgs":"--filter-class \"Aspire.Cli.EndToEnd.Tests.Helpers.AppHostVersionTests\""},
  {"classname":"Aspire.Cli.EndToEnd.Tests.Helpers.LocalDeploymentTestHelpersTests","shortname":"Cli.EndToEnd-LocalDeploymentTestHelpersTests","extraTestArgs":"--filter-class \"Aspire.Cli.EndToEnd.Tests.Helpers.LocalDeploymentTestHelpersTests\""},
  {"classname":"Aspire.Cli.EndToEnd.Tests.ViteTestHelpersTests","shortname":"Cli.EndToEnd-ViteTestHelpersTests","extraTestArgs":"--filter-class \"Aspire.Cli.EndToEnd.Tests.ViteTestHelpersTests\""}
]'
export CLI_E2E_BATCH="$batch"
code=0
bash "$repo/eng/scripts/run-cli-e2e-batch.sh" Aspire.Cli.EndToEnd.Tests.dll "$workspace/results" \
  --timeout 30m --filter-not-trait "quarantined=true" --filter-not-trait "outerloop=true" || code=$?
test "$code" -eq 2
test "$(wc -l < "$BATCH_CALLS" | tr -d ' ')" -eq 3
for class in Helpers.AppHostVersionTests Helpers.LocalDeploymentTestHelpersTests ViteTestHelpersTests; do
  short="${class##*.}"
  test "$(cat "$workspace/results/Cli.EndToEnd-$short.trx")" = "Aspire.Cli.EndToEnd.Tests.$class"
  test "$(grep -Fc -- "--filter-class Aspire.Cli.EndToEnd.Tests.$class" "$BATCH_CALLS")" -eq 1
done
test "$(grep -Fc -- '--timeout 30m --filter-not-trait quarantined=true --filter-not-trait outerloop=true' "$BATCH_CALLS")" -eq 3
test "$(grep -Fc -- '--minimum-expected-tests 1' "$BATCH_CALLS")" -eq 3

export CLI_E2E_RESULT_SUFFIX="-AB-batch-3"
code=0
bash "$repo/eng/scripts/run-cli-e2e-batch.sh" Aspire.Cli.EndToEnd.Tests.dll "$workspace/results" || code=$?
test "$code" -eq 2
for short in AppHostVersionTests LocalDeploymentTestHelpersTests ViteTestHelpersTests; do
  test -s "$workspace/results/Cli.EndToEnd-$short-AB-batch-3.trx"
done
unset CLI_E2E_RESULT_SUFFIX

# A duplicate, wrong filter, or empty selection must fail before launching tests.
for invalid in "$(echo "$batch" | jq '. + [.[0]]')" \
  "$(echo "$batch" | jq '.[1].extraTestArgs = "--filter-class \"WrongClass\""')" '[]'; do
  export CLI_E2E_BATCH="$invalid"
  code=0
  bash "$repo/eng/scripts/run-cli-e2e-batch.sh" Aspire.Cli.EndToEnd.Tests.dll "$workspace/results" || code=$?
  test "$code" -ne 0
  test "$(wc -l < "$BATCH_CALLS" | tr -d ' ')" -eq 6
done
echo "Batch execution: all three classes once, exact filters, separate TRX, failure retained; invalid batches rejected."
