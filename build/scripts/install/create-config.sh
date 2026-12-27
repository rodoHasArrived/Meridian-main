#!/usr/bin/env bash
# Create a Meridian configuration file from the sample, once.
#
#   create-config.sh <sample> <target>
#
# The sample accepts paper (simulated) orders. That is for new installations only, so when anything
# suggests an earlier configuration, the created file refuses them instead. Keep the signs in step
# with NewInstallationDefaults.IsNewInstallation (src/Meridian.Core/Config). Prints one line saying
# what happened, and never changes an existing file.
set -euo pipefail

sample="$1"
target="$2"

if [[ -e "$target" ]]; then
  echo "$target already exists"
  exit 0
fi

folder="$(mkdir -p "$(dirname "$target")" && cd "$(dirname "$target")" && pwd -P)"
name="$(basename "$target")"
earlier=""

# Notes $1 when it exists.
sign() { if [[ -e "$1" ]]; then earlier="$1"; fi; }

# Looks in folder $1 for the file named $2, copies and records of it, and environment files beside it.
look_for() {
  local base="${1%/}/$2" other
  for other in "$base" "$base".last-known-good* "$base".invalid-* "$base".backup* "$base".host-started* "$base".runtime-revision.json; do
    sign "$other"
  done
  for other in "${base%.json}".*.json; do
    case "${other##*/}" in
      *.sample.json | *.schema.json | *.generated.json | "$2".*) continue ;;
    esac
    # A file that cannot be read may refuse paper orders too.
    if grep -qi "PaperOrderFlowEnabled" "$other" || [[ $? -gt 1 ]]; then earlier="$other"; fi
  done
}

shopt -s nullglob
look_for "$folder" "$name"
# Meridian searches a folder, its config folder and the same in each parent.
for start in "$folder" "$(pwd -P)"; do
  while :; do
    for place in "$start" "${start%/}/config"; do
      look_for "$place" appsettings.json
      for data in "${MDC_DATA_ROOT:-data}" data; do
        [[ "$data" == /* ]] || data="${place%/}/$data"
        sign "$data/.started-with-configuration"
      done
    done
    [[ "$start" == "$(dirname "$start")" ]] && break
    start="$(dirname "$start")"
  done
done

if [[ -n "$earlier" ]]; then
  # Written beside the target first, so an interrupted run cannot leave a partial configuration.
  staged="$(mktemp "$folder/.$name.XXXXXX")"
  trap 'rm -f "$staged"' EXIT
  sed 's/\("PaperOrderFlowEnabled"[[:space:]]*:[[:space:]]*\)true/\1false/' "$sample" > "$staged"
  if grep -q '"PaperOrderFlowEnabled"[[:space:]]*:[[:space:]]*true' "$staged"; then
    echo "Could not switch paper orders off in the new configuration" >&2
    exit 1
  fi
  chmod 644 "$staged"
  mv "$staged" "$target"
  echo "Created $target with paper orders off, because of an earlier configuration: $earlier"
else
  cp "$sample" "$target"
  echo "Created $target"
fi
