#!/bin/bash
# Selects the npm release cutoff (npm's `before` setting) for TypeScript validation and prints it
# to stdout as an ISO 8601 UTC timestamp. Progress and diagnostics go to stderr.
#
# Usage: select-npm-release-cutoff.sh <project-directory>...
#
# Shortly after an upstream publish, the registry lists a new version before its tarball is
# downloadable, so npm fails with E404. Restricting resolution to releases that are at least one
# day old avoids that. https://docs.npmjs.com/cli/v11/using-npm/config#before
#
# A cutoff can also fall between the publishes of a dependent and its dependency. For example,
# @babel/core@7.29.17 was published at 17:14:39Z and requires @babel/code-frame@^7.29.17, which was
# published at 17:26:39Z. With a cutoff of 17:19:44Z npm selects the dependent but cannot see the
# dependency and fails with:
#   npm error code ETARGET
#   npm error notarget No matching version found for @babel/code-frame@^7.29.17 with a date before ...
# Such gaps last minutes, so a slightly older cutoff resolves. Candidate cutoffs are tried from
# youngest to oldest, starting at the caller's npm_config_before (a UTC timestamp such as
# 2026-12-02T17:19:44Z; 24 hours ago when unset). Each later candidate is that base minus an offset from
# NPM_RELEASE_CUTOFF_OFFSETS_MINUTES (default "0 5 10 15 20 25 30 45 60 90 120 240 720 1440"). Resolution uses the same npm
# that will install the projects, and only an ETARGET failure moves to the next candidate. Any other
# failure (for example an unreachable registry) stops at once.
set -euo pipefail

if [ "$#" -eq 0 ]; then
    echo "Usage: $0 <project-directory>..." >&2
    exit 2
fi

format_utc() {
    # GNU date in the validation image; BSD date is accepted so the script also runs on macOS.
    date -u -d "@$1" '+%Y-%m-%dT%H:%M:%SZ' 2>/dev/null || date -u -r "$1" '+%Y-%m-%dT%H:%M:%SZ'
}

parse_utc() {
    # GNU date also accepts free-form text such as "yesterday", so check the format first.
    [[ "$1" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$ ]] || return 1
    date -u -d "$1" '+%s' 2>/dev/null || date -u -j -f '%Y-%m-%dT%H:%M:%SZ' "$1" '+%s' 2>/dev/null
}

# The first candidate is the cutoff the caller already uses (npm_config_before) so a cutoff that works is
# never made younger; without one, it is 24 hours ago so recently published versions are not resolved.
# Later candidates only move older. The first steps are small because a pinned dependency (for example the
# Nuxt version) can be only slightly older than the publish time that splits a graph, so a coarse jump
# could skip the only cutoff that works.
if [ -n "${npm_config_before:-}" ]; then
    base_epoch="$(parse_utc "$npm_config_before")" || {
        echo "npm_config_before '$npm_config_before' is not a UTC timestamp like 2026-12-02T17:19:44Z." >&2
        exit 2
    }
else
    base_epoch="$(( $(date -u '+%s') - 24 * 60 * 60 ))"
fi

CUTOFF_OFFSETS_MINUTES="${NPM_RELEASE_CUTOFF_OFFSETS_MINUTES:-0 5 10 15 20 25 30 45 60 90 120 240 720 1440}"
# Bash arithmetic reads a leading zero as octal ("010" is 8, "08" is an error) and wraps around on huge
# values, which would move a cutoff forward. Limit offsets to six digits (under two years) and force
# base 10 wherever an offset is used.
for offset in $CUTOFF_OFFSETS_MINUTES; do
    if ! [[ "$offset" =~ ^[0-9]{1,6}$ ]]; then
        echo "Invalid cutoff offset '$offset': offsets must be whole minutes, from 0 to 999999." >&2
        exit 2
    fi
done

scratch="$(mktemp -d)"
trap 'rm -rf -- "$scratch"' EXIT

# Resolve a copy so the probe never writes a lockfile into the project directory.
# This function is only called from an `if`/`!` condition, where Bash ignores `set -e`, so every setup step
# is chained with `&&`: a failed copy (for example of .npmrc) must stop the probe instead of letting npm
# resolve with the wrong registry or resolver settings. Setup errors go to the same log as npm's output.
resolves_with_cutoff() {
    local project="$1" cutoff="$2" probe="$scratch/probe"
    (
        rm -rf -- "$probe" &&
            mkdir -p "$probe" &&
            cp "$project/package.json" "$probe/" &&
            { [ ! -f "$project/.npmrc" ] || cp "$project/.npmrc" "$probe/"; } &&
            cd "$probe" &&
            npm install --package-lock-only --ignore-scripts --no-audit --no-fund --before="$cutoff"
    ) > "$scratch/npm.log" 2>&1
}

for project in "$@"; do
    if [ ! -f "$project/package.json" ]; then
        echo "package.json not found in '$project'" >&2
        exit 2
    fi
done

selected=""
for offset in $CUTOFF_OFFSETS_MINUTES; do
    cutoff="$(format_utc "$(( base_epoch - 10#$offset * 60 ))")"
    all_resolved=true
    for project in "$@"; do
        if resolves_with_cutoff "$project" "$cutoff"; then
            continue
        fi
        all_resolved=false
        if ! grep -q 'npm error code ETARGET' "$scratch/npm.log"; then
            echo "npm failed to resolve '$project' with a cutoff of $cutoff for a reason other than a missing version:" >&2
            cat "$scratch/npm.log" >&2
            exit 1
        fi
        echo "npm cannot resolve '$project' with a cutoff of $cutoff (base cutoff minus $offset minutes); the cutoff splits a dependency graph. Trying an older cutoff." >&2
        grep 'npm error notarget No matching version' "$scratch/npm.log" >&2 || true
        break
    done
    if [ "$all_resolved" = true ]; then
        selected="$cutoff"
        echo "Using npm release cutoff $cutoff (base cutoff minus $offset minutes)." >&2
        break
    fi
done

if [ -z "$selected" ]; then
    echo "No npm release cutoff among the base cutoff minus ($CUTOFF_OFFSETS_MINUTES) minutes resolves every project." >&2
    cat "$scratch/npm.log" >&2
    exit 1
fi

echo "$selected"
