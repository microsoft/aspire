#!/usr/bin/env bash
# Installs apt packages while building a polyglot validation image, retrying when the
# Ubuntu/Debian mirrors are in the middle of a sync.
#
# Usage: apt-install.sh [apt-get install options] <package>...
#
# Mirrors publish package indexes and packages as separate files, so a build that lands in the
# middle of a sync can see a stale or half-updated state and fail through no fault of the image:
#
#   E: Failed to fetch http://archive.ubuntu.com/ubuntu/dists/noble-updates/main/binary-amd64/Packages.gz  File has unexpected size (1915025 != 1915045). Mirror sync in progress?
#   E: Failed to fetch http://security.ubuntu.com/ubuntu/pool/main/libh/libheif/libheif1_1.17.6-1ubuntu4.11_amd64.deb  404  Not Found
#   E: Failed to fetch <index url>  Hash Sum mismatch
#
# The state is consistent again after the sync finishes, so the whole update-and-install sequence
# is retried from a clean index. Only failures to fetch from a mirror are retried: a mistyped or
# unavailable package ("E: Unable to locate package") fails immediately.
set -uo pipefail

max_attempts="${APT_INSTALL_MAX_ATTEMPTS:-3}"
retry_delay_seconds="${APT_INSTALL_RETRY_DELAY_SECONDS:-15}"
# Overridable so tests can run this script without touching the real apt state.
lists_dir="${APT_LISTS_DIR:-/var/lib/apt/lists}"

if [ "$#" -eq 0 ]; then
    echo "Usage: $0 [apt-get install options] <package>..." >&2
    exit 2
fi

log_file="$(mktemp)"
trap 'rm -f "$log_file"' EXIT

mirror_fetch_failure='Failed to fetch|Mirror sync in progress|Hash Sum mismatch|Some index files failed to download'

attempt=1
while true; do
    # Both commands run inside the pipeline, so apt's own output still streams to the build log
    # and the exit status of apt itself (not tee) is read from PIPESTATUS.
    { apt-get update && apt-get install -y "$@"; } 2>&1 | tee "$log_file"
    status="${PIPESTATUS[0]}"

    if [ "$status" -eq 0 ]; then
        # Keep the layer small; the lists are not needed once the packages are installed.
        rm -rf "${lists_dir:?}"/* || exit 1
        exit 0
    fi

    if [ "$attempt" -ge "$max_attempts" ] || ! grep -Eq "$mirror_fetch_failure" "$log_file"; then
        echo "apt-install: giving up after attempt $attempt of $max_attempts (apt-get exit code $status)." >&2
        exit "$status"
    fi

    echo "apt-install: attempt $attempt of $max_attempts failed to fetch from the package mirror; retrying in ${retry_delay_seconds}s." >&2
    # A failed update can leave partially downloaded or inconsistent indexes behind.
    rm -rf "${lists_dir:?}"/* || exit 1
    sleep "$retry_delay_seconds"
    attempt=$((attempt + 1))
done
