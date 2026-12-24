#!/usr/bin/env bash

# Install MAUI workload if -restoreMaui was passed
# Only on macOS (MAUI doesn't support Linux, Windows uses .cmd)

if [[ "${restore_maui:-false}" == true ]]; then
  # Check if we're on macOS
  if [[ "$(uname -s)" == "Darwin" ]]; then
    echo ""
    echo "Installing MAUI workload..."

    dotnet_sh="$repo_root/dotnet.sh"

    if "$dotnet_sh" workload install maui; then
      echo "MAUI workload installed successfully."
      echo ""
    else
      echo ""
      echo "WARNING: Failed to install MAUI workload. You may need to run this command manually:"
      echo "  $dotnet_sh workload install maui"
      echo ""
      echo "The MAUI playground may not work without the MAUI workload installed."
      echo ""
    fi
  else
    echo "Skipping MAUI workload installation on Linux (not supported)."
  fi

  if ! command -v python3 >/dev/null 2>&1; then
    echo "python3 is required to generate the MAUI playground solution"
    exit 1
  fi

  # Keep the generated solution out of the playground's default solution discovery.
  source_slnx="$repo_root/Aspire.slnx"
  output_path="$repo_root/playground/AspireWithMaui/.generated"
  output_slnx="$output_path/AspireWithMaui.slnx"

  if [ ! -f "$source_slnx" ]; then
    echo "WARNING: Source solution file not found: $source_slnx"
  else
    echo "Generating $output_slnx..."
    mkdir -p "$output_path"

    python3 - "$source_slnx" "$output_slnx" <<'PY'
import codecs
import os
import re
import sys

source = os.path.abspath(sys.argv[1])
target = os.path.abspath(sys.argv[2])
source_dir = os.path.dirname(source)
target_dir = os.path.dirname(target)

with open(source, 'rb') as handle:
    text = handle.read().decode('utf-8-sig')

newline = '\r\n' if '\r\n' in text else '\n'
maui_folder_marker = 'playground/AspireWithMaui/AspireWithMaui.AppHost/AspireWithMaui.AppHost.csproj'
if maui_folder_marker not in text:
    folder_block = (
        '  <Folder Name="/playground/AspireWithMaui/">\n'
        '    <Project Path="playground/AspireWithMaui/AspireWithMaui.AppHost/AspireWithMaui.AppHost.csproj" />\n'
        '    <Project Path="playground/AspireWithMaui/AspireWithMaui.MauiClient/AspireWithMaui.MauiClient.csproj" />\n'
        '    <Project Path="playground/AspireWithMaui/AspireWithMaui.MauiServiceDefaults/AspireWithMaui.MauiServiceDefaults.csproj" />\n'
        '    <Project Path="playground/AspireWithMaui/AspireWithMaui.ServiceDefaults/AspireWithMaui.ServiceDefaults.csproj" />\n'
        '    <Project Path="playground/AspireWithMaui/AspireWithMaui.WeatherApi/AspireWithMaui.WeatherApi.csproj" />\n'
        '  </Folder>\n'
    ).replace('\n', newline)
    text, inserted = re.subn(r'(?m)^[ \t]*</Solution>[ \t]*\r?$', lambda match: folder_block + match.group(), text, count=1)
    if not inserted:
        sys.exit(f'Could not find the closing </Solution> tag in {source}')

tests_folder_pattern = re.compile(r'(<Folder Name="/tests/Hosting/">\r?\n)(.*?)(  </Folder>)', re.DOTALL)
match = tests_folder_pattern.search(text)
desired_path = 'tests/Aspire.Hosting.Maui.Tests/Aspire.Hosting.Maui.Tests.csproj'
desired_line = f'    <Project Path="{desired_path}" />{newline}'
if match:
    body = match.group(2)
    if desired_path not in body:
        lines = body.splitlines(keepends=True)

        def extract_path(line: str) -> str:
            hit = re.search(r'Path="([^"]+)"', line)
            return hit.group(1) if hit else ''

        inserted = False
        for index, line in enumerate(lines):
            existing_path = extract_path(line)
            if existing_path and desired_path.lower() < existing_path.lower():
                lines.insert(index, desired_line)
                inserted = True
                break
        if not inserted:
            lines.append(desired_line)

        new_body = ''.join(lines)
        text = text[:match.start(2)] + new_body + text[match.end(2):]

def resolve_relative(value: str) -> str:
    normalized = value.replace('\\', '/').replace('/', os.sep)
    if os.path.isabs(normalized):
        absolute = os.path.normpath(normalized)
    else:
        absolute = os.path.normpath(os.path.join(source_dir, normalized))
    relative = os.path.relpath(absolute, target_dir)
    return relative.replace(os.sep, '/')

def substitute(match: re.Match) -> str:
    original = match.group(1)
    return f'Path="{resolve_relative(original)}"'

text = re.sub(r'Path="([^"]+)"', substitute, text)

with open(target, 'wb') as handle:
    handle.write(codecs.BOM_UTF8)
    handle.write(text.encode('utf-8'))
PY

    echo "Generated $output_slnx"
  fi
fi
