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
stem="${name%.json}"
earlier=""

shopt -s nullglob
for copy in "$folder/$name".last-known-good* "$folder/$name".invalid-* "$folder/$name".backup* "$folder/$name".runtime-revision.json; do
  # A pattern without a wildcard is kept even when nothing matches.
  if [[ -e "$copy" ]]; then earlier="$copy"; fi
done
for other in "$folder/$stem".*.json; do
  case "$(basename "$other")" in
    "$stem".sample.json | "$stem".schema.json | "$name".*) continue ;;
  esac
  if grep -q "PaperOrderFlowEnabled" "$other"; then earlier="$other"; fi
done
parent="$folder"
while :; do
  for other in "$parent/appsettings.json" "$parent/config/appsettings.json"; do
    if [[ -e "$other" ]]; then earlier="$other"; fi
  done
  [[ "$parent" == "/" || "$parent" == "$(dirname "$parent")" ]] && break
  parent="$(dirname "$parent")"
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
