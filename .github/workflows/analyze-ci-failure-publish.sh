#!/usr/bin/env bash
set -euo pipefail

trap 'echo "::error::Publication interrupted. Rerun this failed job with its original artifacts to resume pending causes."; exit 1' INT TERM

# Each batch revalidates the captured inputs and persists pending work before
# issue effects. At most 30 issue/label writes occur per batch; spacing batches
# bounds our contribution below GitHub's general hourly content limit.
# https://docs.github.com/rest/using-the-rest-api/rate-limits-for-the-rest-api#about-secondary-rate-limits
for batch in {1..12}; do
  status=0
  dotnet run \
    --project tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj \
    --configuration Release \
    -- \
    publish "$@" || status=$?
  if [ "$status" -eq 0 ]; then
    exit 0
  fi
  if [ "$status" -ne 3 ]; then
    exit "$status"
  fi
  if [ "$batch" -lt 12 ]; then
    echo "::notice::Scheduled cause publication is pending; continuing the durable queue in five minutes. If this step times out, rerun the failed job with its original artifacts to resume."
    sleep 300
  fi
done
echo "::error::Scheduled cause publication reached its batch budget; pending state is durable. Rerun this failed job with its original artifacts to resume."
exit 1
