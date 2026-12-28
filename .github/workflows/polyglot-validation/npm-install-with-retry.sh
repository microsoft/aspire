#!/usr/bin/env bash
# Run `npm install` with bounded retries for registry connection resets.
# npm's own fetch retries do not cover a connection that resets while the
# response body is still being read, so a single feed blip fails the whole
# Docker layer. Retry only that observed diagnostic on stdout or stderr:
#   npm error code ECONNRESET
#   npm error network Invalid response body while trying to fetch https://...: read ECONNRESET
# Any other failure (404, integrity, version checks) and exhausted retries fail
# closed with npm's exit status. Match the whole line: npm can quote a nested
# error as `npm error npm error code ECONNRESET`, which is not a feed reset.
# Three attempts with 10/30s delays.
set -euo pipefail

log_dir="$(mktemp -d "${TMPDIR:-/tmp}/aspire-npm-install.XXXXXX")"
trap 'rm -f "$log_dir/output"; rmdir "$log_dir"' EXIT
delays=(10 30)

for attempt in 1 2 3; do
    if npm install "$@" >"$log_dir/output" 2>&1; then
        cat "$log_dir/output"
        exit 0
    else
        status=$?
    fi
    cat "$log_dir/output"

    if ! grep -Eq '^npm error code ECONNRESET[[:space:]]*$' "$log_dir/output"; then
        exit "$status"
    fi
    if [[ "$attempt" -eq 3 ]]; then
        echo "npm install failed after $attempt attempts; connection-reset retries exhausted." >&2
        exit "$status"
    fi

    delay="${delays[$((attempt - 1))]}"
    echo "npm install attempt $attempt failed with a connection reset (exit $status); retrying in ${delay}s." >&2
    sleep "$delay"
done
