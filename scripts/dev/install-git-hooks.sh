#!/usr/bin/env bash
# Install, inspect, or remove Meridian's tracked Git hooks for this checkout.
#
#   install-git-hooks.sh             install (idempotent)
#   install-git-hooks.sh --check     report status only; never changes anything
#   install-git-hooks.sh --uninstall remove Meridian's core.hooksPath setting only
#   install-git-hooks.sh --force     install even if it replaces another hooks path
#                                    or shadows custom hooks in the default hooks dir
#
# Installation sets the repository-local core.hooksPath to .githooks. That makes Git
# ignore every hook in the default hooks directory and any global core.hooksPath, so
# the installer refuses (exit 2) when that would silently disable hooks you already
# use, unless --force is given. A replaced local hooks path is remembered in
# meridian.previousHooksPath and restored by --uninstall. Hook files are never
# deleted, moved, or rewritten. Local hooks are a convenience: Meridian CI's
# quality-gate remains the authoritative merge check.
#
# Exit codes: 0 ok/installed, 1 --check found hooks not installed or an error,
# 2 refused (conflict needs --force) or invalid arguments.

set -euo pipefail

mode="install"
force=0
for arg in "$@"; do
  case "$arg" in
    --check) mode="check" ;;
    --uninstall) mode="uninstall" ;;
    --force) force=1 ;;
    -h|--help) sed -n '2,20p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "Error: unknown argument '$arg'. Use --check, --uninstall, or --force." >&2; exit 2 ;;
  esac
done
if [[ "$mode" != "install" && $force -eq 1 ]]; then
  echo "Error: --force applies only to installation." >&2
  exit 2
fi

if ! command -v git >/dev/null 2>&1; then
  echo "Error: git is not installed or not on PATH." >&2
  exit 1
fi

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
hooks_dir="${repo_root}/.githooks"
tracked_hooks=(pre-commit pre-push post-merge)
managed=".githooks"

local_path="$(git -C "$repo_root" config --local --get core.hooksPath || true)"
global_path="$(git -C "$repo_root" config --global --get core.hooksPath 2>/dev/null || true)"
previous_path="$(git -C "$repo_root" config --local --get meridian.previousHooksPath || true)"

# Hooks in the default hooks directory (.git/hooks, or the common dir for linked
# worktrees) that Git would run without core.hooksPath. Samples never run.
default_hooks_dir="$(git -C "$repo_root" rev-parse --path-format=absolute --git-common-dir)/hooks"
custom_hooks=()
if [[ -d "$default_hooks_dir" ]]; then
  while IFS= read -r -d '' file; do
    name="${file##*/}"
    [[ "$name" == *.sample ]] && continue
    custom_hooks+=("$name")
  done < <(find "$default_hooks_dir" -maxdepth 1 -type f -perm -u+x -print0 | sort -z)
fi

missing_tracked=()
for hook in "${tracked_hooks[@]}"; do
  [[ -f "${hooks_dir}/${hook}" ]] || missing_tracked+=("$hook")
done

print_shadowed() {
  local tense="$1"
  if [[ ${#custom_hooks[@]} -gt 0 ]]; then
    echo "  Custom hooks in ${default_hooks_dir} ${tense} not run while core.hooksPath is set: ${custom_hooks[*]}"
  fi
  if [[ -n "$global_path" ]]; then
    echo "  Global core.hooksPath '${global_path}' ${tense} be overridden in this repository."
  fi
}

case "$mode" in
  check)
    if [[ "$local_path" == "$managed" ]]; then
      not_executable=()
      for hook in "${tracked_hooks[@]}"; do
        [[ -x "${hooks_dir}/${hook}" ]] || not_executable+=("$hook")
      done
      if [[ ${#missing_tracked[@]} -gt 0 || ${#not_executable[@]} -gt 0 ]]; then
        echo "hooks: configured, but tracked hooks are missing or not executable: ${missing_tracked[*]} ${not_executable[*]}"
        echo "  Rerun scripts/dev/install-git-hooks.sh to restore executable bits."
        exit 1
      fi
      echo "hooks: installed (core.hooksPath=${managed}; ${tracked_hooks[*]})."
      print_shadowed "will"
      exit 0
    fi
    if [[ -z "$local_path" ]]; then
      echo "hooks: not installed. Run scripts/dev/install-git-hooks.sh (or make install-hooks)."
    else
      echo "hooks: not installed; core.hooksPath is '${local_path}' (managed outside Meridian)."
      echo "  Installing would replace it; rerun with --force if that is intended."
    fi
    exit 1
    ;;

  uninstall)
    if [[ "$local_path" != "$managed" ]]; then
      if [[ -z "$local_path" ]]; then
        echo "hooks: not installed; nothing to remove."
      else
        echo "hooks: core.hooksPath is '${local_path}', not Meridian's; leaving it unchanged."
      fi
      exit 0
    fi
    if [[ -n "$previous_path" ]]; then
      git -C "$repo_root" config --local core.hooksPath "$previous_path"
      git -C "$repo_root" config --local --unset meridian.previousHooksPath
      echo "hooks: removed Meridian hooks; restored core.hooksPath='${previous_path}'."
    else
      git -C "$repo_root" config --local --unset core.hooksPath
      echo "hooks: removed Meridian hooks; core.hooksPath is unset."
    fi
    echo "  No hook files were changed. Meridian CI still runs the full checks."
    exit 0
    ;;
esac

if [[ ${#missing_tracked[@]} -gt 0 ]]; then
  echo "Error: tracked hooks are missing from '${hooks_dir}': ${missing_tracked[*]}" >&2
  exit 1
fi

if [[ "$local_path" != "$managed" ]]; then
  conflict=0
  if [[ -n "$local_path" ]]; then
    echo "hooks: core.hooksPath is already '${local_path}'." >&2
    conflict=1
  fi
  if [[ -z "$local_path" && ${#custom_hooks[@]} -gt 0 ]]; then
    echo "hooks: custom hooks would stop running: ${custom_hooks[*]} (in ${default_hooks_dir})." >&2
    conflict=1
  fi
  if [[ $conflict -eq 1 && $force -eq 0 ]]; then
    echo "  Nothing was changed. Options:" >&2
    echo "    - keep your setup and call .githooks/pre-commit and .githooks/pre-push from your own hooks, or" >&2
    echo "    - rerun with --force; --uninstall later restores the previous core.hooksPath." >&2
    exit 2
  fi
  if [[ -n "$local_path" ]]; then
    git -C "$repo_root" config --local meridian.previousHooksPath "$local_path"
  fi
fi

for hook in "${tracked_hooks[@]}"; do
  chmod +x "${hooks_dir}/${hook}"
done
if [[ "$local_path" == "$managed" ]]; then
  echo "hooks: already installed; core.hooksPath=${managed} (no change)."
else
  git -C "$repo_root" config --local core.hooksPath "$managed"
fi

if [[ "$(git -C "$repo_root" config --get core.hooksPath)" != "$managed" ]]; then
  echo "Failed to configure Git hooks path for '$repo_root'." >&2
  exit 1
fi

print_shadowed "will"
echo "Configured Git hooks path to '${repo_root}/.githooks'."
echo "Pre-commit will check staged C#/VB whitespace without changing files or the index."
echo "Commits without staged C#/VB files skip .NET formatting; CI checks the full solution."
echo "Pre-push will check whitespace in C#/VB files changed by the pushed commits,"
echo "and require that buildctl.py regen ran on exactly the pushed tree when generator inputs change."
echo "Post-merge runs buildctl.py regen --fix without staging or committing files."
echo "Check status any time with: scripts/dev/install-git-hooks.sh --check"
