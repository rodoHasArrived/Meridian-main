#!/usr/bin/env bash
set -euo pipefail

usage() {
  cat <<'HELP'
Usage: install-git-hooks.sh [--check | --uninstall | --force]

Install Meridian's tracked hooks using shared repository-local Git config.
  --check       Report the active hooks in this checkout without making changes.
  --uninstall   Restore the previous local setting, or remove Meridian's setting.
  --force       Explicitly allow shadowing existing hooks when Git permits it.

Exit status: 0 success, 1 inactive or operational error, 2 conflict or usage error.
HELP
}

mode=${1:-install}
if [[ $# -gt 1 ]]; then
  usage >&2
  exit 2
fi
case "$mode" in
  -h|--help) usage; exit 0 ;;
  install|--check|--uninstall|--force) ;;
  *) usage >&2; exit 2 ;;
esac

if ! command -v git >/dev/null 2>&1; then
  echo "Error: git is not installed or not on PATH." >&2
  exit 1
fi
if [[ -v GIT_DIR || -v GIT_WORK_TREE || -v GIT_COMMON_DIR || -v GIT_CONFIG ]]; then
  echo "hooks: clear Git repository redirection variables (GIT_DIR, GIT_WORK_TREE, GIT_COMMON_DIR, GIT_CONFIG) before using this checkout-bound command." >&2
  exit 1
fi

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd && printf '.')" || exit 1
repo_root="${repo_root%$'\n.'}"
git_root="$(git -C "$repo_root" rev-parse --show-toplevel && printf '.')" || exit 1
git_root="${git_root%$'\n.'}"
if [[ ! "$repo_root" -ef "$git_root" ]]; then
  echo "hooks: the installer must operate on the checkout it belongs to." >&2
  exit 1
fi
hooks_dir="$repo_root/.githooks"
tracked_hooks=(pre-commit pre-push post-merge)
hooks_key=core.hooksPath
backup_key=meridian.previousHooksPath
managed=.githooks

# Only a missing key is normal. Preserve trailing newlines in configured paths
# so a forced install can restore the exact previous value.
read_config() {
  local checkout="$1" output status=0
  shift
  output="$(git -C "$checkout" config "$@" && printf '.')" || status=$?
  case "$status" in
    0) REPLY="${output%$'\n.'}" ;;
    1) REPLY="" ;;
    *) return 1 ;;
  esac
}

write_config() {
  git -C "$repo_root" config --local "$@" || return 1
}

resolve_hooks_dir() {
  local output
  output="$(git -C "$1" rev-parse --path-format=absolute --git-path hooks 2>/dev/null && printf '.')" || output=""
  REPLY="${output%$'\n.'}"
}

read_config "$repo_root" --show-scope --show-origin --get "$hooks_key"
effective="$REPLY"
scope="${effective%%$'\t'*}"
resolve_hooks_dir "$repo_root"
active_dir="$REPLY"
if [[ -z "$effective" && -z "$active_dir" ]]; then
  echo "hooks: Git could not resolve the default hooks directory." >&2
  exit 1
fi
active=0
if [[ -n "$active_dir" && "$active_dir" -ef "$hooks_dir" ]]; then
  active=1
fi

invalid_hooks=()
inactive_hooks=()
for hook in "${tracked_hooks[@]}"; do
  file="$hooks_dir/$hook"
  if [[ ! -f "$file" || -L "$file" || -L "$hooks_dir" ]]; then
    invalid_hooks+=("$hook")
  elif [[ ! -x "$file" ]]; then
    inactive_hooks+=("$hook")
  fi
done

if [[ "$mode" == --check ]]; then
  if [[ $active -eq 0 ]]; then
    if [[ -n "$scope" ]]; then
      echo "hooks: inactive; effective core.hooksPath is managed outside Meridian ($scope scope)."
    else
      echo "hooks: inactive; run scripts/dev/install-git-hooks.sh or make install-hooks."
    fi
    exit 1
  fi
  if [[ ${#invalid_hooks[@]} -gt 0 || ${#inactive_hooks[@]} -gt 0 ]]; then
    echo "hooks: configured, but tracked hooks are missing, symbolic links, or not executable: ${invalid_hooks[*]} ${inactive_hooks[*]}"
    exit 1
  fi
  echo "hooks: installed ($scope scope; ${tracked_hooks[*]})."
  exit 0
fi

# Edit only the direct shared config. An included local value or a
# worktree/command override may keep winning after a shared config edit.
read_config "$repo_root" --local --no-includes --show-origin --get-all "$hooks_key"
local_entry="$REPLY"
direct=0
if [[ "$scope" == local && "$local_entry" == "${effective#*$'\t'}" ]]; then
  direct=1
fi
local_path="${local_entry#*$'\t'}"

if [[ "$mode" == --uninstall ]]; then
  if [[ "$local_path" != "$managed" ]]; then
    echo "hooks: nothing to remove from shared repository config; leaving other settings in place."
    exit 0
  fi
  if [[ $direct -eq 0 ]]; then
    echo "hooks: resolve the effective Git config override before uninstalling." >&2
    exit 2
  fi
  read_config "$repo_root" --local --no-includes --show-origin --get-all "$backup_key"
  backup="$REPLY"
  if [[ -n "$backup" ]]; then
    read_config "$repo_root" --local --no-includes --show-origin --get "$backup_key"
    if [[ "$backup" != "$REPLY" ]]; then
      echo "hooks: multiple saved paths are present; resolve them before uninstalling." >&2
      exit 2
    fi
    previous="${backup#*$'\t'}"
    write_config --fixed-value "$hooks_key" "$previous" "$managed"
    write_config --unset "$backup_key"
    echo "hooks: removed Meridian hooks and restored the previous local core.hooksPath."
  else
    write_config --fixed-value --unset "$hooks_key" "$managed"
    echo "hooks: removed Meridian's shared core.hooksPath setting."
  fi
  exit 0
fi

if [[ ${#invalid_hooks[@]} -gt 0 ]]; then
  echo "hooks: tracked hook files are missing or symbolic links: ${invalid_hooks[*]}." >&2
  exit 1
fi

if [[ $active -eq 1 && ${#inactive_hooks[@]} -eq 0 ]]; then
  echo "hooks: already installed ($scope scope)."
  exit 0
fi

if [[ "$scope" == worktree || "$scope" == command || ( "$scope" == local && $direct -eq 0 ) ]]; then
  echo "hooks: effective $scope config cannot be safely changed by this installer. Inspect the setting with:" >&2
  echo "  git config --show-scope --show-origin --get-all core.hooksPath" >&2
  exit 2
fi

if [[ $active -eq 0 ]]; then
  conflict=0
  if [[ -n "$effective" ]]; then
    echo "hooks: installation would replace or shadow core.hooksPath ($scope scope)." >&2
    conflict=1
  else
    shopt -s nullglob
    custom_hooks=()
    if [[ -d "$active_dir" ]]; then
      for file in "$active_dir"/*; do
        [[ -f "$file" && -x "$file" && "$file" != *.sample ]] || continue
        custom_hooks+=("${file##*/}")
      done
    fi
    if [[ ${#custom_hooks[@]} -gt 0 ]]; then
      echo "hooks: custom hooks would stop running: ${custom_hooks[*]}." >&2
      conflict=1
    fi
  fi
  # Conditional includes can select different hooks in another worktree.
  # Check its effective setting before replacing the shared configuration.
  listed=0
  sibling_conflict=0
  while IFS= read -r -d '' record; do
    case "$record" in
      end-of-worktree-list) listed=1; continue ;;
      "worktree "*) checkout="${record#worktree }" ;;
      *) continue ;;
    esac
    [[ -d "$checkout" && ! "$checkout" -ef "$repo_root" && -e "$checkout/.git" ]] || continue
    read_config "$checkout" --show-scope --show-origin --get "$hooks_key"
    case "${REPLY%%$'\t'*}" in
      local|global|system)
        resolve_hooks_dir "$checkout"
        if [[ -z "$REPLY" || ! "$REPLY" -ef "$checkout/.githooks" ]]; then
          sibling_conflict=1
        fi
        ;;
    esac
  done < <(git -C "$repo_root" worktree list --porcelain -z && printf 'end-of-worktree-list\0')
  if [[ $listed -eq 0 ]]; then
    echo "hooks: Git could not inspect linked worktrees." >&2
    exit 1
  fi
  if [[ $sibling_conflict -eq 1 ]]; then
    echo "hooks: shared config could shadow a hooks path in another linked worktree." >&2
    conflict=1
  fi
  if [[ $conflict -eq 1 && "$mode" != --force ]]; then
    echo "  Keep your setup or rerun with --force to use Meridian's tracked hooks." >&2
    exit 2
  fi
fi

for hook in "${inactive_hooks[@]}"; do
  chmod +x "$hooks_dir/$hook"
done
if [[ $active -eq 1 ]]; then
  echo "hooks: restored executable permissions."
  exit 0
fi

read_config "$repo_root" --local --no-includes --show-origin --get-all "$hooks_key"
if [[ "$REPLY" != "$local_entry" ]]; then
  echo "hooks: shared configuration changed during installation. Rerun to inspect the new setting." >&2
  exit 2
fi
if [[ $direct -eq 1 ]]; then
  write_config "$backup_key" "$local_path"
  write_config --fixed-value "$hooks_key" "$managed" "$local_path"
else
  read_config "$repo_root" --local --no-includes --show-origin --get "$backup_key"
  if [[ -n "$REPLY" ]]; then
    write_config --unset "$backup_key"
  fi
  write_config "$hooks_key" "$managed"
fi
"$BASH" "${BASH_SOURCE[0]}" --check
echo "Hook configuration is shared. Run --check in each linked checkout to verify it there."
