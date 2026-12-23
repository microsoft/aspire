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
# is retried from a clean index. Only these sync symptoms are retried: a size or hash mismatch, or
# a 404 for a package that the index lists. Any other fetch error (for example "403  Forbidden"),
# even next to a sync symptom, and a mistyped or unavailable package ("E: Unable to locate
# package") fail immediately.
set -uo pipefail

# Fixed on purpose: a mirror sync normally finishes within a minute or two, and an environment
# override could turn a typo (a non-numeric attempt count) into an unbounded retry loop.
max_attempts=3
retry_delay_seconds=15
# Overridable so tests can run this script without touching the real apt state.
lists_dir="${APT_LISTS_DIR:-/var/lib/apt/lists}"

if [ "$#" -eq 0 ]; then
    echo "Usage: $0 [apt-get install options] <package>..." >&2
    exit 2
fi

if ! log_file="$(mktemp)"; then
    echo "apt-install: Could not create a temporary apt log." >&2
    exit 1
fi
trap 'rm -f "$log_file"' EXIT

# Every "E:" line of the failed attempt has to be explained by a mirror sync symptom, otherwise a
# retry cannot help (for example "E: Failed to fetch ... 403  Forbidden", or an unrelated hook
# failure printed next to a sync error):
#
#   E: Failed to fetch <url>  File has unexpected size (1915025 != 1915045). Mirror sync in progress?
#   E: Failed to fetch <url>  Hash Sum mismatch
#   E: Failed to fetch <package>.deb  404  Not Found [IP: 91.189.91.82 80]
#   E: Some index files failed to download. They have been ignored, or old ones used instead.
#   E: Unable to fetch some archives, maybe run apt-get update or try with --fix-missing?
#
# The two summary lines only restate the failed fetches above them. Only a 404 for a .deb counts (a
# missing index or repository is not a stale package list), and it is matched by status code
# because the reason phrase after it is chosen by the mirror ("Not Found", "File not found", ...).
mirror_sync_fetch_failure='^E: Failed to fetch .*(Mirror sync in progress|File has unexpected size|Hash Sum mismatch|\.deb[[:space:]]+404[[:space:]])'
fetch_failure_summary='^E: (Some index files failed to download|Unable to fetch some archives)'

is_mirror_sync_failure()
{
    local errors
    errors="$(grep '^E: ' "$log_file")" || return 1
    grep -Eq "$mirror_sync_fetch_failure" <<< "$errors" || return 1
    ! grep -Evq "$mirror_sync_fetch_failure|$fetch_failure_summary" <<< "$errors"
}

# Runs one apt-get command with its output streaming to the build log and, as the only content of
# $log_file, to the retry classifier. Because the log is rewritten for every command, a warning
# that "apt-get update" printed while still succeeding (for example "W: Failed to fetch ...") can
# never make a later, permanent "apt-get install" failure look like a mirror sync error.
# The exit status of apt itself (not tee) is read from PIPESTATUS.
run_apt()
{
    apt-get "$@" 2>&1 | tee "$log_file"
    return "${PIPESTATUS[0]}"
}

attempt=1
while true; do
    run_apt update && run_apt install -y "$@"
    status=$?

    if [ "$status" -eq 0 ]; then
        # Keep the layer small; the lists are not needed once the packages are installed.
        rm -rf "${lists_dir:?}"/* || exit 1
        exit 0
    fi

    if [ "$attempt" -ge "$max_attempts" ] || ! is_mirror_sync_failure; then
        echo "apt-install: giving up after attempt $attempt of $max_attempts (apt-get exit code $status)." >&2
        exit "$status"
    fi

    echo "apt-install: attempt $attempt of $max_attempts failed with a mirror sync error; retrying in ${retry_delay_seconds}s." >&2
    # A failed update can leave partially downloaded or inconsistent indexes behind.
    rm -rf "${lists_dir:?}"/* || exit 1
    sleep "$retry_delay_seconds"
    attempt=$((attempt + 1))
done
