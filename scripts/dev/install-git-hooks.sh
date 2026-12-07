#!/usr/bin/env bash
# Install, inspect, or remove Meridian's tracked Git hooks (core.hooksPath=.githooks).
#
# Usage:
#   scripts/dev/install-git-hooks.sh                      install (idempotent)
#   scripts/dev/install-git-hooks.sh --chain-local-hooks  install; also run existing .git/hooks
#   scripts/dev/install-git-hooks.sh --skip-local-hooks   install; leave existing .git/hooks disabled
#   scripts/dev/install-git-hooks.sh --replace-hooks-path install over another local core.hooksPath
#   scripts/dev/install-git-hooks.sh --status             report only; exit 0 when installed
#   scripts/dev/install-git-hooks.sh --uninstall          restore the previous local core.hooksPath
#
# Safety: the script only changes this repository's local Git config and the executable bit
# of the tracked hooks. It never moves, edits, or deletes files in .git/hooks and never
# touches global or system Git config. When installing would silently disable a developer's
# own hooks, or replace another local hooks path, it stops (exit 2) and names the flags that
# resolve it. Local hooks do not replace the hosted Meridian CI quality gate.

set -euo pipefail

usage() {
  sed -n '2,10p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
}

mode=install
local_hooks_choice=""
replace_hooks_path=0
for argument in "$@"; do
  case "$argument" in
    --status) mode=status ;;
    --uninstall) mode=uninstall ;;
    --chain-local-hooks) local_hooks_choice=chain ;;
    --skip-local-hooks) local_hooks_choice=skip ;;
    --replace-hooks-path) replace_hooks_path=1 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Error: unknown argument '${argument}'." >&2; usage >&2; exit 64 ;;
  esac
done

if ! command -v git >/dev/null 2>&1; then
  echo "Error: git is not installed or not on PATH." >&2
  exit 1
fi

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
hooks_dir="${repo_root}/.githooks"
tracked_hooks=(pre-commit pre-push post-merge)
managed_path=".githooks"

git_local() { git -C "$repo_root" config --local "$@"; }
current_local="$(git_local --get core.hooksPath 2>/dev/null || true)"
# Effective value from any scope other than local (global, system, or command line).
current_other="$(git -C "$repo_root" config --show-scope --get-all core.hooksPath 2>/dev/null \
  | awk -F'\t' '$1 != "local" { value = $2 } END { print value }' || true)"
chain_setting="$(git_local --bool --get meridian.hooks.chainLocal 2>/dev/null || true)"
common_dir="$(git -C "$repo_root" rev-parse --git-common-dir)"
[[ "$common_dir" = /* ]] || common_dir="${repo_root}/${common_dir}"
legacy_hooks_dir="$(cd "$common_dir" && pwd)/hooks"

# Developer hooks that Git runs today without core.hooksPath and would stop running with it.
local_hooks=()
if [[ -d "$legacy_hooks_dir" ]]; then
  while IFS= read -r -d '' candidate; do
    name="${candidate##*/}"
    [[ "$name" == *.sample ]] && continue
    local_hooks+=("$name")
  done < <(find "$legacy_hooks_dir" -maxdepth 1 \( -type f -o -type l \) -print0 2>/dev/null | sort -z)
fi

is_tracked() {
  local candidate="$1" hook
  for hook in "${tracked_hooks[@]}"; do [[ "$hook" == "$candidate" ]] && return 0; done
  return 1
}

print_status() {
  local installed=no
  [[ "$current_local" == "$managed_path" ]] && installed=yes
  echo "Meridian Git hooks (${repo_root})"
  echo "  core.hooksPath (local):   ${current_local:-<unset>}"
  echo "  core.hooksPath (other):   ${current_other:-<unset>}"
  echo "  installed:                ${installed}"
  local hook
  for hook in "${tracked_hooks[@]}"; do
    if [[ -x "${hooks_dir}/${hook}" ]]; then
      printf '  %-25s executable\n' ".githooks/${hook}:"
    elif [[ -f "${hooks_dir}/${hook}" ]]; then
      printf '  %-25s NOT executable (rerun the installer)\n' ".githooks/${hook}:"
    else
      printf '  %-25s MISSING\n' ".githooks/${hook}:"
    fi
  done
  echo "  chain local hooks:        ${chain_setting:-false}"
  if [[ ${#local_hooks[@]} -eq 0 ]]; then
    echo "  local hooks in ${legacy_hooks_dir}: none"
  else
    for hook in "${local_hooks[@]}"; do
      local state="runs (core.hooksPath unset)"
      if [[ -n "$current_local" || -n "$current_other" ]]; then
        if [[ "$chain_setting" == "true" && "$current_local" == "$managed_path" ]] && is_tracked "$hook"; then
          state="chained by .githooks/${hook}"
        else
          state="NOT run while core.hooksPath is set"
        fi
      fi
      echo "  local hook ${hook}: ${state}"
    done
  fi
  echo "Local hooks are a fast pre-check; Meridian CI / quality-gate remains the merge gate."
}

if [[ "$mode" == status ]]; then
  print_status
  [[ "$current_local" == "$managed_path" ]] && exit 0 || exit 1
fi

if [[ "$mode" == uninstall ]]; then
  if [[ "$current_local" != "$managed_path" ]]; then
    echo "Meridian hooks are not installed here (local core.hooksPath: ${current_local:-<unset>}); nothing to do."
    exit 0
  fi
  previous="$(git_local --get meridian.hooks.previousHooksPath 2>/dev/null || true)"
  if [[ -n "$previous" ]]; then
    git_local core.hooksPath "$previous"
    echo "Restored local core.hooksPath to '${previous}'."
  else
    git_local --unset core.hooksPath
    echo "Removed local core.hooksPath; Git uses ${legacy_hooks_dir} again."
  fi
  git_local --unset meridian.hooks.previousHooksPath 2>/dev/null || true
  git_local --unset meridian.hooks.chainLocal 2>/dev/null || true
  exit 0
fi

for hook in "${tracked_hooks[@]}"; do
  if [[ ! -f "${hooks_dir}/${hook}" ]]; then
    echo "Error: tracked ${hook} hook is missing from '${hooks_dir}'." >&2
    exit 1
  fi
done

first_install=1
[[ "$current_local" == "$managed_path" ]] && first_install=0

if [[ $first_install -eq 1 && -n "$current_local" && $replace_hooks_path -eq 0 ]]; then
  echo "Refusing to replace this repository's local core.hooksPath ('${current_local}')." >&2
  echo "Rerun with --replace-hooks-path to switch to Meridian's hooks; --uninstall restores '${current_local}'." >&2
  exit 2
fi

# Hooks the developer placed in .git/hooks run today; they would silently stop. Ask once.
if [[ $first_install -eq 1 && ${#local_hooks[@]} -gt 0 && -z "$local_hooks_choice" ]]; then
  echo "Found your own hooks in ${legacy_hooks_dir}: ${local_hooks[*]}" >&2
  echo "Setting core.hooksPath=.githooks would stop Git from running them. Nothing was changed." >&2
  echo "Rerun with one of:" >&2
  echo "  --chain-local-hooks  Meridian's ${tracked_hooks[*]} run your same-named hooks first" >&2
  echo "                       (other hook names stay disabled while installed)" >&2
  echo "  --skip-local-hooks   leave your hooks disabled while Meridian's hooks are installed" >&2
  echo "Your hook files are never moved or edited; --uninstall re-enables them." >&2
  exit 2
fi

if [[ -n "$current_other" && -z "$current_local" ]]; then
  echo "Note: core.hooksPath '${current_other}' from global/system config will not apply to this repository."
fi

for hook in "${tracked_hooks[@]}"; do
  chmod +x "${hooks_dir}/${hook}"
done

if [[ $first_install -eq 1 && -n "$current_local" ]]; then
  git_local meridian.hooks.previousHooksPath "$current_local"
fi
git_local core.hooksPath "$managed_path"
case "$local_hooks_choice" in
  chain) git_local meridian.hooks.chainLocal true ;;
  skip) git_local meridian.hooks.chainLocal false ;;
esac

if [[ "$(git -C "$repo_root" config --get core.hooksPath)" != "$managed_path" ]]; then
  echo "Failed to configure Git hooks path for '$repo_root'." >&2
  exit 1
fi

if [[ $first_install -eq 0 && -z "$local_hooks_choice" ]]; then
  echo "Meridian hooks already installed ('${repo_root}/.githooks'); executable bits verified."
else
  echo "Configured Git hooks path to '${repo_root}/.githooks'."
fi
if [[ "$(git_local --bool --get meridian.hooks.chainLocal 2>/dev/null || true)" == "true" ]]; then
  echo "Your same-named hooks in ${legacy_hooks_dir} run first (meridian.hooks.chainLocal=true)."
fi
echo "Pre-commit will check staged C#/VB whitespace without changing files or the index."
echo "Commits without staged C#/VB files skip .NET formatting; CI checks the full solution."
echo "Pre-push will check whitespace in C#/VB files changed by the pushed commits,"
echo "and require that buildctl.py regen ran on exactly the pushed tree when generator inputs change."
echo "Post-merge runs buildctl.py regen --fix without staging or committing files."
echo "Inspect with --status; remove with --uninstall."
