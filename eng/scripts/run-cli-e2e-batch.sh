#!/usr/bin/env bash
# EXPERIMENT ONLY: share CI setup, not test-process state.
set -euo pipefail

assembly="$1"
results="$2"
shift 2
result_suffix="${CLI_E2E_RESULT_SUFFIX:-}"
if [[ ! "$result_suffix" =~ ^(-AB-batch-[123])?$ ]]; then
  echo "::error::Invalid CLI E2E result suffix."
  exit 1
fi

# Rows are the original class-mode matrix entries, e.g.
# {"classname":"Aspire.Cli.EndToEnd.Tests.Helpers.AppHostVersionTests",
#  "shortname":"Cli.EndToEnd-AppHostVersionTests",
#  "extraTestArgs":"--filter-class \"Aspire.Cli.EndToEnd.Tests.Helpers.AppHostVersionTests\""}.
# Reject changed/duplicate filters before executing anything; never eval matrix text.
jq -e '
  type == "array" and length >= 2 and length <= 3 and
  (map(.classname) | unique | length) == length and
  all(.[];
    (.classname == "Aspire.Cli.EndToEnd.Tests.Helpers.AppHostVersionTests" or
     .classname == "Aspire.Cli.EndToEnd.Tests.Helpers.LocalDeploymentTestHelpersTests" or
     .classname == "Aspire.Cli.EndToEnd.Tests.ViteTestHelpersTests") and
    .shortname == ("Cli.EndToEnd-" + (.classname | split(".") | last)) and
    .extraTestArgs == ("--filter-class \"" + .classname + "\""))
' <<< "${CLI_E2E_BATCH:?CLI_E2E_BATCH is required}" > /dev/null || {
  echo "::error::Invalid short CLI E2E batch: expected unique helper classes with their exact original filters."
  exit 1
}

mkdir -p "$results"
batch_exit=0
while IFS=$'\t' read -r classname shortname; do
  echo "::group::$classname"
  class_exit=0
  # Separate processes retain static/env isolation and per-class MTP timeouts.
  # Run later members even after a failure, as fail-fast:false did for shards.
  dotnet "$assembly" "$@" \
    --filter-class "$classname" \
    --minimum-expected-tests 1 \
    --report-trx --report-trx-filename "$shortname$result_suffix.trx" \
    --results-directory "$results" || class_exit=$?
  echo "$class_exit" > "$results/$shortname$result_suffix.exit-code.txt"
  echo "::endgroup::"
  if [ ! -s "$results/$shortname$result_suffix.trx" ]; then
    echo "::error::Missing test results for $classname (runner exit $class_exit)."
    class_exit=1
  fi
  if [ "$class_exit" -ne 0 ] && [ "$batch_exit" -eq 0 ]; then
    batch_exit="$class_exit"
  fi
done < <(jq -r '.[] | [.classname, .shortname] | @tsv' <<< "$CLI_E2E_BATCH")
exit "$batch_exit"
