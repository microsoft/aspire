#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

# Records translated Aspire CLI update and help flows in a real (Hex1b) terminal. See README.md.
#
#   playground/LocalizationCaptures/capture/capture-cli.sh [--output <dir>] [--locales <list>] [--cli <path>]
#                                                       [--update-check-wait <seconds>]
#
#   --output   Where .cast recordings, PNG screenshots, and text captures go.
#              Default: artifacts/localization-captures/cli
#   --locales  POSIX-style cultures to record. Default: en-US,es-ES,pl-PL
#   --cli      The Aspire CLI to record. Default: the Debug build under artifacts/bin/Aspire.Cli
#   --update-check-wait
#              Seconds to leave `aspire init` waiting so the background update check can finish.
#              Default: 10
#
# Each locale runs in a fresh terminal with an isolated HOME, so the first-run banner and telemetry
# notice appear and no personal configuration, logs, or tokens are recorded. The working directory has a
# NuGet.config whose only source is a local folder holding a fake Aspire.Cli 99.0.0 package, so the
# update check finds a newer CLI without any network access.

set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$script_dir/../../.." && pwd)"

output="$repo_root/artifacts/localization-captures/cli"
locales="en-US,es-ES,pl-PL"
cli=""
update_check_wait=10

while [[ $# -gt 0 ]]; do
  case "$1" in
    --output) output="$2"; shift 2 ;;
    --locales) locales="$2"; shift 2 ;;
    --cli) cli="$2"; shift 2 ;;
    --update-check-wait) update_check_wait="$2"; shift 2 ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

if [[ ! "$update_check_wait" =~ ^[0-9]+$ ]]; then
  echo "--update-check-wait must be a whole number of seconds." >&2
  exit 2
fi

if [[ -z "$cli" ]]; then
  cli="$(ls -d "$repo_root"/artifacts/bin/Aspire.Cli/Debug/*/aspire 2>/dev/null | head -n 1 || true)"
fi
if [[ -z "$cli" || ! -x "$cli" ]]; then
  echo "Aspire CLI not found. Build it first: ./dotnet.sh build src/Aspire.Cli/Aspire.Cli.csproj /p:SkipNativeBuild=true" >&2
  exit 1
fi

dotnet_root="$repo_root/.dotnet"
export DOTNET_ROOT="$dotnet_root"
export PATH="$dotnet_root:$PATH"
(cd "$repo_root" && dotnet tool restore > /dev/null)
hex1b() { (cd "$repo_root" && dotnet hex1b "$@"); }

mkdir -p "$output"
output="$(cd "$output" && pwd)"
# Use /tmp rather than $TMPDIR: the CLI prints log paths under HOME, and $TMPDIR can be under the
# user's own profile.
scratch="$(mktemp -d /tmp/aspire-localization-captures.XXXXXX)"
terminal=""

cleanup() {
  local status=$?
  if [[ -n "$terminal" ]]; then
    hex1b capture recording stop "$terminal" > /dev/null 2>&1 || true
    hex1b terminal stop "$terminal" > /dev/null 2>&1 || true
  fi
  rm -rf "$scratch"
  exit "$status"
}
trap cleanup EXIT

# A nupkg is a zip with a .nuspec at its root. The update check only reads package metadata, so the
# package needs nothing else.
feed="$scratch/feed"
mkdir -p "$feed"
cat > "$scratch/Aspire.Cli.nuspec" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>Aspire.Cli</id>
    <version>99.0.0</version>
    <authors>Aspire</authors>
    <description>Test package for localization captures.</description>
    <packageTypes>
      <packageType name="DotnetTool" />
    </packageTypes>
  </metadata>
</package>
EOF
(cd "$scratch" && python3 -c "import zipfile; z = zipfile.ZipFile('feed/aspire.cli.99.0.0.nupkg', 'w'); z.write('Aspire.Cli.nuspec'); z.close()")

# Resolve symlinks so the copy below gets the real binaries, not a link back to an installation.
cli="$(python3 -c 'import os, sys; print(os.path.realpath(sys.argv[1]))' "$cli")"
cli_dir="$(dirname "$cli")"
cli_name="$(basename "$cli")"

step=0

screen_text() { hex1b capture screenshot "$terminal" --format text; }

# The prompt is "[<history number>] $ ". After the Nth command finishes, bash prints "[N+1] $ ", which
# doesn't depend on the locale being recorded.
wait_for_prompt() {
  hex1b assert "$terminal" --text-present "[$((step + 1))] \$ " --timeout "${1:-120}" > /dev/null
}

# Waits for text that's the same in every locale, such as "[y/N]" or a choice's display name.
wait_for_text() {
  hex1b assert "$terminal" --text-present "$1" --timeout 120 > /dev/null
}

run() {
  step=$((step + 1))
  hex1b keys "$terminal" --text "$1" > /dev/null
  hex1b keys "$terminal" --key Enter > /dev/null
}

capture() {
  local name="$1"
  hex1b capture screenshot "$terminal" --format png --output "$output/$name.png" > /dev/null
  hex1b capture screenshot "$terminal" --format text --scrollback 200 > "$output/$name.txt"
  echo "  $name"
}

IFS=',' read -r -a locale_list <<< "$locales"
for locale in "${locale_list[@]}"; do
  echo "Recording $locale"
  work="$scratch/$locale/work"
  home="$scratch/$locale/home"
  mkdir -p "$work" "$home"

  # Each locale runs its own copy of the CLI. The CLI resolves its own path to find an install sidecar
  # (.aspire-install.json), and a sidecar makes it use the install prefix as its Aspire home instead of
  # HOME. Without the sidecar, the copy behaves like a source build: the first-run banner and telemetry
  # notice show for every locale, and no personal paths or settings reach the screen.
  bin="$scratch/$locale/bin"
  cp -R "$cli_dir" "$bin"
  rm -f "$bin/.aspire-install.json"
  if [[ "$cli_name" != "aspire" ]]; then
    ln -s "$cli_name" "$bin/aspire"
  fi
  cat > "$work/NuGet.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="localization-captures" value="$feed" />
  </packageSources>
</configuration>
EOF

  posix_locale="${locale/-/_}.UTF-8"
  # env -i keeps the user's environment, including ASPIRE_* settings and tokens, out of the recording.
  # LANG and LC_ALL set the CLI's culture the same way a user's machine would. The proxy points at a
  # closed local port, so anything that would reach the network, such as the template prefetch for
  # other channels' feeds that `aspire init` starts, fails locally instead.
  terminal="$(hex1b terminal start --json --width 120 --height 45 --cwd "$work" --record "$output/$locale.cast" -- \
    env -i HOME="$home" PATH="$bin:$dotnet_root:/usr/bin:/bin" DOTNET_ROOT="$dotnet_root" \
    ASPIRE_CLI_TELEMETRY_OPTOUT=true HTTP_PROXY=http://127.0.0.1:9 HTTPS_PROXY=http://127.0.0.1:9 \
    http_proxy=http://127.0.0.1:9 https_proxy=http://127.0.0.1:9 TERM=xterm-256color LANG="$posix_locale" LC_ALL="$posix_locale" PS1='[\#] $ ' \
    BASH_SILENCE_DEPRECATION_WARNING=1 bash --norc --noprofile | python3 -c "import json, sys; print(json.load(sys.stdin)['id'])")"
  step=0
  wait_for_prompt 30

  # With no AppHost in the directory, `aspire update` offers to update the CLI itself. As the first
  # command, it also shows the first-run banner and telemetry notice. Decline the update.
  # The confirmation reads a single key, so no Enter follows the "n". "[y/N]" isn't localized.
  run "aspire update"
  wait_for_text "[y/N]"
  capture "$locale-01-update-no-apphost-prompt"
  hex1b keys "$terminal" --text "n" > /dev/null
  wait_for_prompt
  capture "$locale-02-update-declined"

  run "clear; aspire --help"
  wait_for_prompt
  capture "$locale-03-root-help"

  run "clear; aspire update --help"
  wait_for_prompt
  capture "$locale-04-update-help"

  # Commands print the update notice when they finish, using the result of a background update check
  # that isn't awaited. `aspire init` waits at its language prompt long enough for that check to finish;
  # cancelling it then shows the notice. The check's result is only kept in memory, so there's nothing
  # to poll and the wait is a fixed time. The choice names aren't localized.
  run "clear; aspire init"
  wait_for_text "C# (.NET)"
  sleep "$update_check_wait"
  hex1b keys "$terminal" --key C --ctrl > /dev/null
  wait_for_prompt
  capture "$locale-05-update-notice"
  # English is the control: if its notice is missing, the update check didn't finish in time and the
  # other locales' captures can't be trusted either.
  if [[ "$locale" == en-* ]] && ! grep -q "99.0.0" "$output/$locale-05-update-notice.txt"; then
    echo "The $locale update notice is missing. The background update check may not have finished; try a longer --update-check-wait." >&2
    exit 1
  fi

  hex1b capture recording stop "$terminal" > /dev/null 2>&1 || true
  hex1b terminal stop "$terminal" > /dev/null
  terminal=""
  echo "  $locale.cast"
done

echo "Wrote CLI captures to $output"
