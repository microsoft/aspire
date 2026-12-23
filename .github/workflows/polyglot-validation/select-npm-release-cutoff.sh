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
# youngest to oldest, starting by default at the caller's npm_config_before (a UTC timestamp such as
# 2026-12-02T17:19:44Z; 24 hours ago when unset). If npm identifies the blocking parent release,
# also try just before it and its ancestor releases were published so a working window narrower
# than the fixed offsets is not skipped. Only ETARGET moves to an older candidate.
set -euo pipefail

if [ "$#" -eq 0 ]; then
    echo "Usage: $0 <project-directory>..." >&2
    exit 2
fi

format_utc() {
    local milliseconds="$1" fraction seconds stamp
    fraction="$(( (milliseconds % 1000 + 1000) % 1000 ))"
    seconds="$(( (milliseconds - fraction) / 1000 ))"
    # GNU date in the validation image; BSD date is accepted so the script also runs on macOS.
    stamp="$(date -u -d "@$seconds" '+%Y-%m-%dT%H:%M:%SZ' 2>/dev/null || date -u -r "$seconds" '+%Y-%m-%dT%H:%M:%SZ')" || return 1
    if [ "$fraction" -eq 0 ]; then
        printf '%s\n' "$stamp"
    else
        printf '%s.%03dZ\n' "${stamp%Z}" "$fraction"
    fi
}

parse_utc() {
    local stamp="$1" seconds fraction=000
    # GNU date also accepts free-form text such as "yesterday", so check the format first.
    [[ "$stamp" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}([.][0-9]{3})?Z$ ]] || return 1
    if [[ "$stamp" == *.* ]]; then
        fraction="${stamp##*.}"
        fraction="${fraction%Z}"
        stamp="${stamp%%.*}Z"
    fi
    seconds="$(date -u -d "$stamp" '+%s' 2>/dev/null || date -u -j -f '%Y-%m-%dT%H:%M:%SZ' "$stamp" '+%s' 2>/dev/null)" || return 1
    echo "$(( seconds * 1000 + 10#$fraction ))"
}

if [ -n "${npm_config_before:-}" ]; then
    base_ms="$(parse_utc "$npm_config_before")" || {
        echo "npm_config_before '$npm_config_before' is not a UTC timestamp like 2026-12-02T17:19:44Z." >&2
        exit 2
    }
else
    base_ms="$(( ($(date -u '+%s') - 24 * 60 * 60) * 1000 ))"
fi

CUTOFF_OFFSETS_MINUTES="${NPM_RELEASE_CUTOFF_OFFSETS_MINUTES:-0 5 10 15 20 25 30 45 60 90 120 240 720 1440}"
# Bash arithmetic reads a leading zero as octal ("010" is 8, "08" is an error) and wraps around on huge
# values, which would move a cutoff forward. Limit offsets to six digits (under two years) and force
# base 10 wherever an offset is used.
offset_candidates=()
for offset in $CUTOFF_OFFSETS_MINUTES; do
    if ! [[ "$offset" =~ ^[0-9]{1,6}$ ]]; then
        echo "Invalid cutoff offset '$offset': offsets must be whole minutes, from 0 to 999999." >&2
        exit 2
    fi
    offset_candidates+=("$(( base_ms - 10#$offset * 60000 ))")
done
candidates="$(printf '%s\n' "${offset_candidates[@]}" | sort -nru)"
oldest="${candidates##*$'\n'}"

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
            npm install --package-lock-only --ignore-scripts --no-audit --no-fund --color=false --loglevel=silly --before="$cutoff"
    ) > "$scratch/npm.log" 2>&1
}

# npm logs unresolvable placements with an empty version after the last @, for example:
#   npm silly placeDep node_modules/@babel/core @babel/code-frame@ OK for: @babel/core@7.29.17 want: ^7.29.17
# For an alias the same placement has `shim@` and `want: npm:@babel/code-frame@^7.29.17`.
# ETARGET names the registry package. `for:` usually names it too, but resolve an alias
# identifier such as `shim@7.29.17` to the releases that were placed under that alias.
# Match the ETARGET request and walk the recorded parent links: a newly selected ancestor can
# introduce a broken dependency that was published much earlier.
blocking_releases() {
    awk '
        function placement_key(child, wanted, target, version) {
            if (wanted !~ /^npm:/) return child ~ /@$/ ? child wanted : child
            target = substr(wanted, 5)
            if (child ~ /@$/) return substr(target, 2) ~ /@/ ? target : target "@*"
            if (substr(target, 2) ~ /@/) sub(/@[^@]*$/, "", target)
            version = child
            sub(/^.*@/, "", version)
            return target "@" version
        }
        function walk(child, links, nextParents, count, i, parent) {
            if (child in parents) links = parents[child]
            if (child in aliases) links = links " " aliases[child]
            count = split(links, nextParents, " ")
            for (i = 1; i <= count; i++) {
                parent = nextParents[i]
                if (!seen[parent]++) {
                    if (!(parent in aliases) || parent in parents) print parent
                    walk(parent)
                }
            }
        }
        /^npm silly placeDep / && $7 == "for:" && ($8 == "want:" || $9 == "want:") {
            child = placement_key($5, substr($0, index($0, " want: ") + 7))
            if ($5 !~ /@$/ && child != $5) aliases[$5] = aliases[$5] " " child
            if ($9 == "want:") parents[child] = parents[child] " " $8
            else if (!(child in parents)) parents[child] = ""
        }
        /^npm error notarget No matching version found for / {
            request = substr($0, length("npm error notarget No matching version found for ") + 1)
            sub(/ with a date before .*/, "", request)
        }
        END { walk(request) }
    ' "$scratch/npm.log"
}

before_parent_release() (
    local parent="$1"
    cd "$scratch/probe" &&
        npm view "$parent" time --json --offline | node -e '
            const times = JSON.parse(require("node:fs").readFileSync(0, "utf8"));
            const version = process.argv[1];
            const published = Date.parse(times[version]);
            if (!Number.isFinite(published)) {
                throw new Error(`npm view did not report the publication time of ${version}`);
            }
            // npm includes a version published exactly at the cutoff.
            console.log(published - 1);
        ' "${parent##*@}"
)

for project in "$@"; do
    if [ ! -f "$project/package.json" ]; then
        echo "package.json not found in '$project'" >&2
        exit 2
    fi
done

while [ -n "$candidates" ]; do
    candidate="${candidates%%$'\n'*}"
    candidates="${candidates#"$candidate"}"
    candidates="${candidates#$'\n'}"
    cutoff="$(format_utc "$candidate")"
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
        echo "npm cannot resolve '$project' with a cutoff of $cutoff:" >&2
        grep 'npm error notarget No matching version' "$scratch/npm.log" >&2 || true
        if (( candidate > oldest )); then
            parents="$(blocking_releases)"
            while IFS= read -r parent; do
                if ! [[ "$parent" =~ ^(@[a-zA-Z0-9._-]+/)?[a-zA-Z0-9._-]+@[0-9][a-zA-Z0-9.+-]*$ ]]; then
                    continue
                fi
                # npm already fetched release metadata while resolving the graph. Don't make a
                # fresh registry request to find boundaries or depend on the cached data existing.
                if ! boundary="$(before_parent_release "$parent" 2>"$scratch/metadata.log")"; then
                    echo "Could not determine the cached publication time of '$parent' while resolving '$project'; trying the other candidates." >&2
                    cat "$scratch/metadata.log" >&2
                elif (( boundary < candidate && boundary >= oldest )); then
                    candidates="$(printf '%s\n' "$boundary" ${candidates:+"$candidates"} | sort -nru)"
                fi
            done <<< "$parents"
        fi
        break
    done
    if [ "$all_resolved" = true ]; then
        echo "Using npm release cutoff $cutoff." >&2
        echo "$cutoff"
        exit 0
    fi
done

echo "No npm release cutoff at the configured offsets or discovered release boundaries resolves every project." >&2
cat "$scratch/npm.log" >&2
exit 1
